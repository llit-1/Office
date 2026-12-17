using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Office.Server.Assistant;
using Office.Server.ExcelAddin;

namespace Office.Server.Controllers;

/// <summary>
/// Надстройка Excel: панель в Excel ведёт переписку и выполняет инструменты над книгой сама,
/// а за ответом модели ходит сюда. Ключ провайдера, режимы и месячный лимит те же, что у ИИ-ассистента,
/// поэтому доступ по ролям ассистента. Переписка на сервере не хранится.
/// </summary>
[ApiController]
[Route("api/excel-addin")]
[Authorize(Roles = AssistantRoles.Any)]
public partial class ExcelAddinController(
    IAssistantModelClient model,
    AssistantQuota quota,
    IOptions<AssistantOptions> options,
    ILogger<ExcelAddinController> logger) : ControllerBase
{
    public const int MaxMessages = 400;
    public const int MaxTools = 32;
    public const int MaxToolSchemaChars = 16_000;
    public const int MaxCallsPerMessage = 64;
    public const int MaxCallIdLength = 128;
    /// <summary>Тело запроса: переписка в пределах MaxContextChars с запасом на JSON-экранирование.</summary>
    public const long MaxRequestBytes = 4 * 1024 * 1024;

    /// <summary>Пользователи, у которых сейчас идёт ответ: один запрос за раз, чтобы параллельно не обойти лимит.</summary>
    private static readonly ConcurrentDictionary<int, byte> Active = new();
    private static readonly JsonSerializerOptions StreamJson = new(JsonSerializerDefaults.Web);

    public sealed record ExcelAddinToolCallDto(string Id, string Name, string Arguments);

    public sealed record ExcelAddinMessageDto(
        string Role,
        string? Content,
        string? Reasoning = null,
        IReadOnlyList<ExcelAddinToolCallDto?>? ToolCalls = null,
        string? ToolCallId = null);

    /// <summary>Инструмент панели. Parameters это JSON Schema аргументов.</summary>
    public sealed record ExcelAddinToolDto(string Name, string Description, JsonElement Parameters);

    public sealed record ExcelAddinCompletionRequest(
        IReadOnlyList<ExcelAddinMessageDto?>? Messages,
        IReadOnlyList<ExcelAddinToolDto?>? Tools,
        string? Mode = null);

    /// <summary>Расход за месяц: панель показывает его и по этому запросу проверяет вход.</summary>
    [HttpGet("usage")]
    public async Task<ActionResult<AssistantUsageDto>> GetUsage(CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        return Ok(await quota.GetAsync(userId, cancellationToken));
    }

    /// <summary>
    /// Один ответ модели потоком NDJSON: reasoning и text по мере генерации, затем tool_calls, если модель
    /// вызвала инструменты, и done с расходом. При сбое вместо done приходит error с текстом для пользователя.
    /// </summary>
    [HttpPost("completions")]
    [RequestSizeLimit(MaxRequestBytes)]
    public async Task<IActionResult> Complete([FromBody] ExcelAddinCompletionRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        var settings = options.Value;

        var (messages, messageChars, messageError) = ToModelMessages(request.Messages);
        if (messageError is not null) return BadRequest(new { message = messageError });
        var (tools, toolChars, toolError) = ToModelTools(request.Tools);
        if (toolError is not null) return BadRequest(new { message = toolError });
        // Всё, что уходит модели, в одном бюджете: переписка, описания инструментов и системная инструкция.
        var inputChars = messageChars + toolChars + ExcelAddinPrompt.System.Length;
        if (inputChars > settings.MaxContextChars)
            return BadRequest(new { message = "Переписка слишком длинная для одного запроса. Начните новый чат кнопкой «＋»." });

        var allowedModels = await quota.GetAllowedModelsAsync(userId, cancellationToken);
        var allowedModes = settings.AllowedModeKeys(User, allowedModels);
        if (allowedModes.Count == 0)
            return BadRequest(new { message = "Вам не открыта ни одна модель. Обратитесь к администратору ИИ-ассистента." });
        // Без режима в запросе берётся быстрый, а если он закрыт, первый доступный.
        var modeKey = string.IsNullOrWhiteSpace(request.Mode)
            ? allowedModes.FirstOrDefault(x => string.Equals(x, AssistantModeOptions.Fast, StringComparison.OrdinalIgnoreCase)) ?? allowedModes[0]
            : request.Mode.Trim();
        var modeSettings = settings.FindMode(modeKey);
        if (modeSettings is null) return BadRequest(new { message = "Такого режима нет." });
        if (!settings.IsModeAllowed(modeSettings, User, allowedModels)) return BadRequest(new { message = "Этот режим вам недоступен." });

        if (!settings.IsConfigured)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "ИИ-ассистент ещё не настроен: администратору нужно указать ключ API." });
        var usage = await quota.GetAsync(userId, cancellationToken);
        if (usage.Used >= usage.Limit)
            return StatusCode(StatusCodes.Status429TooManyRequests, new { message = "Лимит на этот месяц исчерпан. Он обновится первого числа, а увеличить его может администратор ИИ-ассистента." });

        if (!Active.TryAdd(userId, 0))
            return StatusCode(StatusCodes.Status429TooManyRequests, new { message = "Предыдущий ответ ещё не закончен. Дождитесь его или нажмите «Стоп»." });
        try
        {
            return await StreamAsync(userId, messages, tools, inputChars, modeSettings, settings, cancellationToken);
        }
        finally
        {
            Active.TryRemove(userId, out _);
        }
    }

    private async Task<IActionResult> StreamAsync(
        int userId,
        List<AssistantChatMessage> messages,
        List<AssistantToolDefinition>? tools,
        int inputChars,
        AssistantModeOptions modeSettings,
        AssistantOptions settings,
        CancellationToken cancellationToken)
    {
        var mode = new AssistantModelMode(
            settings.ModelOf(modeSettings),
            modeSettings.Effort,
            modeSettings.MaxOutputTokens);
        var context = messages.Prepend(new AssistantChatMessage("system", ExcelAddinPrompt.System)).ToList();

        Response.ContentType = "application/x-ndjson; charset=utf-8";
        Response.Headers.CacheControl = "no-store";
        Response.Headers["X-Accel-Buffering"] = "no";

        // Ответ модели дочитывается, даже если панель ушла: иначе расход можно было бы не списать.
        var clientGone = false;
        async Task WriteAsync(object payload)
        {
            if (clientGone) return;
            try
            {
                await Response.WriteAsync(JsonSerializer.Serialize(payload, StreamJson) + "\n", cancellationToken);
                await Response.Body.FlushAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException)
            {
                clientGone = true;
            }
        }

        AssistantTokenUsage? reported = null;
        var outputChars = 0;
        var received = false;
        string? failure = null;
        // Не отмена запроса панели, а свой срок: зависший поток провайдера не должен держать запрос вечно.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(settings.TimeoutSeconds, 1)));
        try
        {
            await foreach (var chunk in model.StreamAsync(context, tools, mode, deadline.Token))
            {
                received = true;
                if (chunk.Usage is not null) reported = chunk.Usage;
                if (!string.IsNullOrEmpty(chunk.Reasoning))
                {
                    outputChars += chunk.Reasoning.Length;
                    await WriteAsync(new { type = "reasoning", text = chunk.Reasoning });
                }
                if (!string.IsNullOrEmpty(chunk.Text))
                {
                    outputChars += chunk.Text.Length;
                    await WriteAsync(new { type = "text", text = chunk.Text });
                }
                if (chunk.ToolCalls is { Count: > 0 } calls)
                {
                    outputChars += calls.Sum(call => call.Name.Length + call.Arguments.Length);
                    await WriteAsync(new
                    {
                        type = "tool_calls",
                        calls = calls.Select(call => new { id = call.Id, name = call.Name, arguments = call.Arguments }),
                    });
                }
            }
        }
        catch (AssistantProviderException ex)
        {
            // Тексты AssistantProviderException пишутся для пользователя, как в ИИ-ассистенте.
            failure = ex.Message;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            logger.LogWarning("Excel add-in completion timed out for user {UserId}.", userId);
            failure = "Сервис ИИ не ответил вовремя. Попробуйте ещё раз.";
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Excel add-in completion failed for user {UserId}.", userId);
            failure = "Не удалось получить ответ. Попробуйте ещё раз.";
        }

        // Без отчёта провайдера расход оценивается по объёму, как в ассистенте: ~3 символа на токен.
        // Отказ до первого куска ответа ничего не стоит: провайдер запрос не принял.
        var tokens = reported?.Total ?? (received ? (inputChars + outputChars) / 3 : 0);
        tokens = (int)Math.Ceiling(tokens * Math.Max(modeSettings.TokenWeight, 0));
        await quota.AddAsync(userId, tokens, CancellationToken.None);

        if (failure is not null)
        {
            await WriteAsync(new { type = "error", message = failure });
        }
        else
        {
            var after = await quota.GetAsync(userId, CancellationToken.None);
            await WriteAsync(new { type = "done", tokensUsed = tokens, usage = after });
        }
        return new EmptyResult();
    }

    /// <summary>
    /// Переписка из панели в сообщения модели. Системное сообщение задаёт только сервер.
    /// Каждый вызов инструмента должен получить свой результат до следующей реплики.
    /// </summary>
    internal static (List<AssistantChatMessage> Messages, int Chars, string? Error) ToModelMessages(
        IReadOnlyList<ExcelAddinMessageDto?>? messages)
    {
        if (messages is not { Count: > 0 })
            return ([], 0, "Пустой запрос.");
        if (messages.Count > MaxMessages)
            return ([], 0, "Переписка слишком длинная. Начните новый чат кнопкой «＋».");

        const string broken = "Переписка повреждена. Начните новый чат кнопкой «＋».";
        var result = new List<AssistantChatMessage>(messages.Count);
        var chars = 0;
        var pending = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            if (message is null) return ([], 0, broken);
            var role = message.Role?.Trim().ToLowerInvariant();
            var content = message.Content ?? string.Empty;
            if (role != "tool" && pending.Count > 0) return ([], 0, broken);
            switch (role)
            {
                case "user":
                    result.Add(new AssistantChatMessage("user", content));
                    break;
                case "assistant":
                    var calls = new List<AssistantToolCall>();
                    if (message.ToolCalls is { Count: > 0 } dtoCalls)
                    {
                        if (dtoCalls.Count > MaxCallsPerMessage) return ([], 0, broken);
                        foreach (var call in dtoCalls)
                        {
                            if (call is null || string.IsNullOrEmpty(call.Id) || call.Id.Length > MaxCallIdLength
                                || call.Name is null || !ToolName().IsMatch(call.Name) || !pending.Add(call.Id))
                                return ([], 0, broken);
                            var arguments = call.Arguments ?? string.Empty;
                            chars += call.Id.Length + call.Name.Length + arguments.Length;
                            calls.Add(new AssistantToolCall(call.Id, call.Name, arguments));
                        }
                    }
                    chars += message.Reasoning?.Length ?? 0;
                    result.Add(new AssistantChatMessage("assistant", content, calls.Count > 0 ? calls : null, null, message.Reasoning));
                    break;
                case "tool":
                    if (message.ToolCallId is null || !pending.Remove(message.ToolCallId))
                        return ([], 0, broken);
                    chars += message.ToolCallId.Length;
                    result.Add(new AssistantChatMessage("tool", content, null, message.ToolCallId));
                    break;
                default:
                    return ([], 0, "Недопустимая роль сообщения.");
            }
            chars += content.Length;
        }

        if (pending.Count > 0 || result[^1].Role == "assistant")
            return ([], 0, "Последнее сообщение должно быть от пользователя или результатом инструмента.");
        return (result, chars, null);
    }

    internal static (List<AssistantToolDefinition>? Tools, int Chars, string? Error) ToModelTools(IReadOnlyList<ExcelAddinToolDto?>? tools)
    {
        if (tools is not { Count: > 0 }) return (null, 0, null);
        if (tools.Count > MaxTools) return (null, 0, "Слишком много инструментов.");

        var result = new List<AssistantToolDefinition>(tools.Count);
        var chars = 0;
        foreach (var tool in tools)
        {
            if (tool?.Name is null || !ToolName().IsMatch(tool.Name))
                return (null, 0, "Некорректное имя инструмента.");
            if (tool.Parameters.ValueKind != JsonValueKind.Object)
                return (null, 0, "Параметры инструмента должны быть JSON-объектом.");
            var raw = tool.Parameters.GetRawText();
            var size = tool.Name.Length + raw.Length + (tool.Description?.Length ?? 0);
            if (size > MaxToolSchemaChars)
                return (null, 0, "Описание инструмента слишком большое.");
            chars += size;
            result.Add(new AssistantToolDefinition(tool.Name, tool.Description ?? string.Empty, JsonNode.Parse(raw)!.AsObject()));
        }
        return (result, chars, null);
    }

    [GeneratedRegex("^[A-Za-z0-9_]{1,64}$")]
    private static partial Regex ToolName();

    private bool TryGetUserId(out int userId) =>
        int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out userId);
}
