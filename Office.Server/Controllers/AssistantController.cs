using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Office.Server.Assistant;
using Office.Server.DbContexts.RKNETDB;
using Office.Server.DbContexts.RKNETDB.Models;

namespace Office.Server.Controllers;

/// <summary>
/// ИИ-ассистент: чаты пользователя, файлы к сообщениям и месячный лимит токенов.
/// Ключ провайдера знает только сервер, браузер ходит сюда.
/// </summary>
[ApiController]
[Route("api/[controller]")]
[Authorize(Roles = AssistantRoles.Any)]
public class AssistantController(
    RKNETDBContext db,
    IAssistantModelClient model,
    AssistantQuota quota,
    AssistantConnectors connectors,
    IOptions<AssistantOptions> options,
    TimeProvider clock,
    ILogger<AssistantController> logger) : ControllerBase
{
    private const int TitleLength = 60;
    private static readonly TimeSpan UnsentAttachmentLifetime = TimeSpan.FromDays(1);
    private static readonly JsonSerializerOptions StreamJson = new(JsonSerializerDefaults.Web);

    public sealed record AssistantChatListItemDto(int Id, string Title, DateTime UpdatedAtUtc);

    public sealed record AssistantAttachmentDto(int Id, string FileName, int CharCount, bool Truncated);

    public sealed record AssistantMessageDto(int Id, string Role, string Content, DateTime CreatedAtUtc, IReadOnlyList<AssistantAttachmentDto> Attachments)
    {
        /// <summary>Файлы, которые ассистент собрал в этом ответе.</summary>
        public IReadOnlyList<AssistantFileDto> Files { get; init; } = [];
    }

    public sealed record AssistantChatDto(int Id, string Title, IReadOnlyList<AssistantMessageDto> Messages)
    {
        public string Mode { get; init; } = AssistantModeOptions.Fast;
    }

    /// <summary>Режим ответа, доступный пользователю.</summary>
    public sealed record AssistantModeDto(string Id, string Title, string Description);

    public sealed record AssistantSendRequest(int? ChatId, string? Text, int[]? AttachmentIds, string? Mode = null);

    /// <summary>AllowedModels null: личного списка нет, режимы по ролям.</summary>
    public sealed record AssistantQuotaRowDto(int UserId, string Login, string FullName, long Used, long Limit, bool IsPersonal)
    {
        public IReadOnlyList<string>? AllowedModels { get; init; }
    }

    /// <summary>Модель из настроек и режимы, которые на ней работают.</summary>
    public sealed record AssistantModelOptionDto(string Id, string Modes);

    public sealed record AssistantQuotasDto(long DefaultLimit, DateTime Month, IReadOnlyList<AssistantQuotaRowDto> Users)
    {
        public IReadOnlyList<AssistantModelOptionDto> Models { get; init; } = [];
    }

    public sealed record AssistantSetQuotaRequest(long? MonthlyTokenLimit);

    /// <summary>Пустой или null список возвращает пользователя к режимам по ролям.</summary>
    public sealed record AssistantSetModelsRequest(string[]? Models);

    [HttpGet("usage")]
    public async Task<ActionResult<AssistantUsageDto>> GetUsage(CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        return Ok(await quota.GetAsync(userId, cancellationToken));
    }

    [HttpGet("chats")]
    public async Task<ActionResult<List<AssistantChatListItemDto>>> GetChats(CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        var chats = await db.OfficeAssistantChats.AsNoTracking()
            .Where(x => x.UserId == userId)
            .OrderByDescending(x => x.UpdatedAtUtc)
            .Select(x => new AssistantChatListItemDto(x.Id, x.Title, x.UpdatedAtUtc))
            .ToListAsync(cancellationToken);
        return Ok(chats);
    }

    [HttpGet("chats/{chatId:int}")]
    public async Task<ActionResult<AssistantChatDto>> GetChat(int chatId, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        var chat = await db.OfficeAssistantChats.AsNoTracking()
            .Where(x => x.Id == chatId && x.UserId == userId)
            .Select(x => new { x.Id, x.Title, x.Mode })
            .FirstOrDefaultAsync(cancellationToken);
        if (chat is null) return NotFound(new { message = "Чат не найден." });

        var messages = await db.OfficeAssistantMessages.AsNoTracking()
            .Where(x => x.ChatId == chatId)
            .OrderBy(x => x.Id)
            .Select(x => new AssistantMessageDto(
                x.Id,
                x.Role,
                x.Content,
                x.CreatedAtUtc,
                x.Attachments.OrderBy(a => a.Id)
                    .Select(a => new AssistantAttachmentDto(a.Id, a.FileName, a.Text.Length, a.Truncated))
                    .ToList()))
            .ToListAsync(cancellationToken);

        var files = (await db.OfficeAssistantFiles.AsNoTracking()
                .Where(x => x.ChatId == chatId && x.UserId == userId && x.MessageId != null)
                .OrderBy(x => x.Id)
                .Select(x => new { x.MessageId, File = new AssistantFileDto(x.Id, x.FileName, x.SizeBytes) })
                .ToListAsync(cancellationToken))
            .ToLookup(x => x.MessageId!.Value, x => x.File);
        messages = messages.Select(x => files.Contains(x.Id) ? x with { Files = files[x.Id].ToList() } : x).ToList();
        return Ok(new AssistantChatDto(chat.Id, chat.Title, messages) { Mode = chat.Mode });
    }

    /// <summary>Файл ответа. Только владельцу; клиент скачивает его запросом с токеном в заголовке.</summary>
    [HttpGet("files/{fileId:int}")]
    public async Task<IActionResult> DownloadFile(int fileId, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        var file = await db.OfficeAssistantFiles.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == fileId && x.UserId == userId, cancellationToken);
        if (file is null) return NotFound(new { message = "Файл не найден: файлы ответов хранятся 30 дней." });
        return File(file.Content, file.ContentType, file.FileName);
    }

    /// <summary>Режимы, которые этот пользователь может выбрать, в порядке из настроек.</summary>
    [HttpGet("modes")]
    public async Task<ActionResult<List<AssistantModeDto>>> GetModes(CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        var settings = options.Value;
        var allowedModels = await quota.GetAllowedModelsAsync(userId, cancellationToken);
        return settings.Modes
            .Where(x => settings.IsModeAllowed(x.Value, User, allowedModels))
            .Select(x => new AssistantModeDto(x.Key, x.Value.Title, x.Value.Description))
            .ToList();
    }

    [HttpDelete("chats/{chatId:int}")]
    public async Task<IActionResult> DeleteChat(int chatId, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        var chat = await db.OfficeAssistantChats
            .Include(x => x.Messages).ThenInclude(x => x.Attachments)
            .FirstOrDefaultAsync(x => x.Id == chatId && x.UserId == userId, cancellationToken);
        if (chat is null) return NotFound(new { message = "Чат не найден." });

        db.OfficeAssistantChats.Remove(chat);
        await db.SaveChangesAsync(cancellationToken);
        return NoContent();
    }

    /// <summary>Файл читается сразу: ошибку пользователь видит до отправки сообщения.</summary>
    [HttpPost("attachments")]
    [RequestSizeLimit(AssistantOptions.MaxUploadRequestBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = AssistantOptions.MaxUploadRequestBytes)]
    public async Task<ActionResult<AssistantAttachmentDto>> UploadAttachment(IFormFile? file, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        var settings = options.Value;
        if (file is null || file.Length == 0)
            return BadRequest(new { message = "Файл пустой." });
        if (file.Length > settings.MaxAttachmentBytes)
            return BadRequest(new { message = $"Файл больше {settings.MaxAttachmentBytes / 1024 / 1024} МБ." });

        var fileName = Path.GetFileName(file.FileName);
        if (fileName.Length > 260) fileName = fileName[^260..];
        if (!AssistantFileText.IsSupported(fileName))
            return BadRequest(new { message = "Этот тип файла не поддерживается. Подойдут Excel, Word, PDF и текстовые файлы." });

        byte[] bytes;
        using (var buffer = new MemoryStream())
        {
            await file.CopyToAsync(buffer, cancellationToken);
            bytes = buffer.ToArray();
        }

        AssistantFileContent content;
        try
        {
            content = await Task.Run(() => AssistantFileText.Extract(bytes, fileName, settings.MaxAttachmentChars), cancellationToken);
        }
        catch (AssistantFileException ex)
        {
            return BadRequest(new { message = ex.Message });
        }

        var (text, truncated) = (content.Text, content.Truncated);

        var now = clock.GetUtcNow().UtcDateTime;
        var staleBefore = now - UnsentAttachmentLifetime;
        var stale = await db.OfficeAssistantAttachments
            .Where(x => x.UserId == userId && x.MessageId == null && x.CreatedAtUtc < staleBefore)
            .ToListAsync(cancellationToken);
        db.OfficeAssistantAttachments.RemoveRange(stale);

        var attachment = new OfficeAssistantAttachment
        {
            UserId = userId,
            FileName = fileName,
            Text = text,
            Truncated = truncated,
            CreatedAtUtc = now,
        };
        db.OfficeAssistantAttachments.Add(attachment);
        await db.SaveChangesAsync(cancellationToken);
        return Ok(new AssistantAttachmentDto(attachment.Id, attachment.FileName, text.Length, truncated));
    }

    /// <summary>
    /// Отправляет сообщение и отдаёт ответ потоком NDJSON: start, delta с кусками текста,
    /// затем done или error. Ответ сохраняется, даже если пользователь закрыл страницу.
    /// </summary>
    [HttpPost("messages")]
    public async Task<IActionResult> Send([FromBody] AssistantSendRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        var settings = options.Value;
        var text = request.Text?.Trim() ?? string.Empty;
        var attachmentIds = (request.AttachmentIds ?? []).Distinct().ToArray();

        if (text.Length == 0 && attachmentIds.Length == 0)
            return BadRequest(new { message = "Напишите сообщение или прикрепите файл." });
        if (text.Length > settings.MaxMessageChars)
            return BadRequest(new { message = $"Сообщение длиннее {settings.MaxMessageChars} символов. Длинный текст лучше прикрепить файлом." });
        if (attachmentIds.Length > settings.MaxAttachmentsPerMessage)
            return BadRequest(new { message = $"К одному сообщению можно прикрепить не больше {settings.MaxAttachmentsPerMessage} файлов." });
        if (!settings.IsConfigured)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "ИИ-ассистент ещё не настроен: администратору нужно указать ключ API." });

        var allowedModels = await quota.GetAllowedModelsAsync(userId, cancellationToken);
        var allowedModes = settings.AllowedModeKeys(User, allowedModels);
        if (allowedModes.Count == 0)
            return BadRequest(new { message = "Вам не открыта ни одна модель. Обратитесь к администратору ИИ-ассистента." });

        var requestedMode = request.Mode?.Trim();
        if (requestedMode is { Length: > 0 })
        {
            var requested = settings.FindMode(requestedMode);
            if (requested is null)
                return BadRequest(new { message = "Такого режима нет." });
            if (!settings.IsModeAllowed(requested, User, allowedModels))
                return BadRequest(new { message = "Этот режим вам недоступен." });
        }

        var usage = await quota.GetAsync(userId, cancellationToken);
        if (usage.Used >= usage.Limit)
            return StatusCode(StatusCodes.Status429TooManyRequests, new { message = "Лимит на этот месяц исчерпан. Он обновится первого числа, а увеличить его может администратор раздела." });

        var now = clock.GetUtcNow().UtcDateTime;
        OfficeAssistantChat? chat;
        if (request.ChatId is { } chatId)
        {
            chat = await db.OfficeAssistantChats.FirstOrDefaultAsync(x => x.Id == chatId && x.UserId == userId, cancellationToken);
            if (chat is null) return NotFound(new { message = "Чат не найден." });
        }
        else
        {
            chat = new OfficeAssistantChat { UserId = userId, CreatedAtUtc = now };
            db.OfficeAssistantChats.Add(chat);
        }

        var attachments = attachmentIds.Length == 0
            ? []
            : await db.OfficeAssistantAttachments
                .Where(x => attachmentIds.Contains(x.Id) && x.UserId == userId && x.MessageId == null)
                .ToListAsync(cancellationToken);
        if (attachments.Count != attachmentIds.Length)
            return BadRequest(new { message = "Прикреплённый файл не найден. Прикрепите его ещё раз." });

        if (chat.Title.Length == 0)
            chat.Title = MakeTitle(text, attachments.Select(x => x.FileName).FirstOrDefault());

        // Режим из запроса запоминается у чата. Сохранённый режим, который потом убрали или закрыли,
        // становится быстрым, а если закрыт и он, то первым доступным.
        if (requestedMode is { Length: > 0 })
            chat.Mode = requestedMode.ToLowerInvariant();
        if (settings.FindMode(chat.Mode) is not { } chatMode || !settings.IsModeAllowed(chatMode, User, allowedModels))
        {
            var fallback = allowedModes.FirstOrDefault(x => string.Equals(x, AssistantModeOptions.Fast, StringComparison.OrdinalIgnoreCase)) ?? allowedModes[0];
            chat.Mode = fallback.ToLowerInvariant();
        }
        var modeSettings = settings.FindMode(chat.Mode) ?? new AssistantModeOptions();
        var mode = new AssistantModelMode(
            settings.ModelOf(modeSettings),
            modeSettings.Effort,
            modeSettings.MaxOutputTokens);
        chat.UpdatedAtUtc = now;

        var userMessage = new OfficeAssistantMessage { Chat = chat, Role = "user", Content = text, CreatedAtUtc = now };
        db.OfficeAssistantMessages.Add(userMessage);
        foreach (var attachment in attachments)
            attachment.Message = userMessage;
        await db.SaveChangesAsync(cancellationToken);

        var history = await LoadHistoryAsync(chat.Id, cancellationToken);
        var toolContext = new AssistantToolContext(User, userId, settings.MaxToolCharsPerAnswer) { ChatId = chat.Id };
        var available = await connectors.AvailableAsync(toolContext, cancellationToken);
        var availableTools = available.SelectMany(x => x.Tools).ToList();
        var systemPrompt = available.Count > 0
            ? settings.SystemPrompt + "\n\n" + AssistantConnectors.Instructions(available)
            : settings.SystemPrompt;
        var context = AssistantContextBuilder.Build(systemPrompt, history, settings.MaxContextChars).ToList();

        Response.ContentType = "application/x-ndjson; charset=utf-8";
        Response.Headers.CacheControl = "no-store";
        // IIS и прокси не должны копить ответ целиком: смысл потока в том, что текст идёт сразу.
        Response.Headers["X-Accel-Buffering"] = "no";

        // Запись в поток прекращается, когда пользователь ушёл, но ответ модели дочитывается и сохраняется.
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

        await WriteAsync(new { type = "start", chatId = chat.Id, title = chat.Title, userMessageId = userMessage.Id });

        var answer = new StringBuilder();
        string? reasoning = null;
        var tokens = 0;
        var filesAnnounced = 0;
        string? error = null;
        try
        {
            // Модель может несколько раз запросить данные разделов, прежде чем ответить.
            // На последнем круге функции не предлагаются, и она обязана ответить по прочитанному.
            for (var round = 1; ; round++)
            {
                var tools = availableTools.Count > 0 && round <= settings.MaxToolRounds ? availableTools : null;
                var roundText = new StringBuilder();
                var roundReasoning = new StringBuilder();
                AssistantTokenUsage? reported = null;
                IReadOnlyList<AssistantToolCall>? calls = null;

                // Без токена запроса: закрытая вкладка не должна обрывать ответ, за который уже заплачено.
                await foreach (var chunk in model.StreamAsync(context, tools, mode, CancellationToken.None))
                {
                    if (chunk.Usage is not null) reported = chunk.Usage;
                    if (chunk.ToolCalls is { Count: > 0 }) calls = chunk.ToolCalls;
                    if (!string.IsNullOrEmpty(chunk.Reasoning))
                    {
                        // Сами рассуждения пользователю не показываются: только то, что модель думает.
                        if (roundReasoning.Length == 0)
                            await WriteAsync(new { type = "status", text = "Думаю…" });
                        roundReasoning.Append(chunk.Reasoning);
                    }
                    if (string.IsNullOrEmpty(chunk.Text)) continue;
                    roundText.Append(chunk.Text);
                    answer.Append(chunk.Text);
                    await WriteAsync(new { type = "delta", text = chunk.Text });
                }

                // Провайдер не прислал расход, значит считаем грубо: около трёх символов на токен.
                tokens += reported?.Total ?? (AssistantContextBuilder.CharCount(context) + roundText.Length + roundReasoning.Length) / 3;
                reasoning = roundReasoning.Length > 0 ? roundReasoning.ToString() : null;

                if (calls is null || tools is null)
                    break;

                context.Add(new AssistantChatMessage("assistant", roundText.ToString(), calls, Reasoning: reasoning));
                foreach (var call in calls)
                {
                    await WriteAsync(new { type = "status", text = AssistantConnectors.Describe(available, call) });
                    string result;
                    try
                    {
                        result = await connectors.ExecuteAsync(available, call, toolContext, CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        // Сбой одного раздела не обрывает ответ: модель узнает, что данных нет, и скажет об этом.
                        logger.LogError(ex, "Assistant tool {Tool} failed.", call.Name);
                        result = AssistantConnectors.Error("Не удалось получить данные: ошибка на сервере.");
                    }
                    context.Add(new AssistantChatMessage("tool", result, ToolCallId: call.Id));
                    // Плитка файла появляется сразу, не дожидаясь конца ответа.
                    foreach (var file in toolContext.Files.Skip(filesAnnounced))
                        await WriteAsync(new { type = "file", file });
                    filesAnnounced = toolContext.Files.Count;
                }
            }

            if (answer.Length > 0 && toolContext.Sources.Count > 0)
            {
                var sources = FormatSources(toolContext.Sources);
                answer.Append(sources);
                await WriteAsync(new { type = "delta", text = sources });
            }
        }
        catch (AssistantProviderException ex)
        {
            error = ex.Message;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Assistant answer failed for chat {ChatId}.", chat.Id);
            error = "Ответ прервался из-за ошибки на сервере.";
        }

        // Модель собрала файл, но промолчала: без сообщения файл не к чему привязать.
        if (answer.Length == 0 && toolContext.Files.Count > 0)
        {
            const string fileOnly = "Файл готов.";
            answer.Append(fileOnly);
            await WriteAsync(new { type = "delta", text = fileOnly });
        }

        // Дорогой режим списывает лимит с весом: так лимит отражает деньги, а не сырые токены.
        tokens = (int)Math.Ceiling(tokens * Math.Max(modeSettings.TokenWeight, 0));

        int? assistantMessageId = null;
        if (answer.Length > 0)
        {
            var assistantMessage = new OfficeAssistantMessage
            {
                ChatId = chat.Id,
                Role = "assistant",
                Content = answer.ToString(),
                CreatedAtUtc = clock.GetUtcNow().UtcDateTime,
                TokensUsed = tokens,
                Reasoning = reasoning,
            };
            db.OfficeAssistantMessages.Add(assistantMessage);
            chat.UpdatedAtUtc = assistantMessage.CreatedAtUtc;
            await db.SaveChangesAsync(CancellationToken.None);
            assistantMessageId = assistantMessage.Id;

            if (toolContext.Files.Count > 0)
            {
                var fileIds = toolContext.Files.Select(x => x.Id).ToList();
                foreach (var file in await db.OfficeAssistantFiles.Where(x => fileIds.Contains(x.Id)).ToListAsync(CancellationToken.None))
                    file.MessageId = assistantMessage.Id;
                await db.SaveChangesAsync(CancellationToken.None);
            }
        }
        await quota.AddAsync(userId, tokens, CancellationToken.None);

        if (error is not null)
        {
            await WriteAsync(new { type = "error", message = error, messageId = assistantMessageId });
        }
        else
        {
            var after = await quota.GetAsync(userId, CancellationToken.None);
            await WriteAsync(new { type = "done", messageId = assistantMessageId, tokensUsed = tokens, usage = after });
        }

        return new EmptyResult();
    }

    /// <summary>
    /// Источники дописывает сервер, а не модель: так ссылки всегда настоящие и ведут в раздел портала,
    /// откуда взяты данные.
    /// </summary>
    internal static string FormatSources(IEnumerable<AssistantSource> sources)
    {
        var lines = sources.Select(source => $"- [{source.Title.Replace("[", "(").Replace("]", ")")}]({source.Url})");
        return "\n\n**Источники на портале:**\n" + string.Join("\n", lines);
    }

    [HttpGet("quotas")]
    [Authorize(Roles = AssistantRoles.Admin)]
    public async Task<ActionResult<AssistantQuotasDto>> GetQuotas(CancellationToken cancellationToken)
    {
        var month = quota.CurrentMonth;
        var defaultLimit = options.Value.DefaultMonthlyTokenLimit;
        string[] roles = [AssistantRoles.User, AssistantRoles.Admin];

        var users = await db.OfficeUser.AsNoTracking()
            .Where(u => u.Actual == 1 && u.OfficeGroup.Any(g => g.OfficeRole.Any(r => roles.Contains(r.Role))))
            .Select(u => new { u.Id, u.Login, u.Surname, u.Name, u.Patronymic })
            .ToListAsync(cancellationToken);
        var userIds = users.Select(u => u.Id).ToList();
        var limits = await db.OfficeAssistantQuotas.AsNoTracking()
            .Where(x => userIds.Contains(x.UserId))
            .ToDictionaryAsync(x => x.UserId, x => x.MonthlyTokenLimit, cancellationToken);
        var used = await db.OfficeAssistantUsage.AsNoTracking()
            .Where(x => x.Month == month && userIds.Contains(x.UserId))
            .ToDictionaryAsync(x => x.UserId, x => x.TokensUsed, cancellationToken);
        var settings = options.Value;
        var storedModels = await db.OfficeAssistantModelAccess.AsNoTracking()
            .Where(x => userIds.Contains(x.UserId))
            .ToDictionaryAsync(x => x.UserId, x => x.Models, cancellationToken);

        var rows = users
            .Select(u => new AssistantQuotaRowDto(
                u.Id,
                u.Login,
                string.Join(" ", new[] { u.Surname, u.Name, u.Patronymic }.Where(p => !string.IsNullOrWhiteSpace(p))),
                used.GetValueOrDefault(u.Id),
                limits.TryGetValue(u.Id, out var limit) ? limit : defaultLimit,
                limits.ContainsKey(u.Id))
            {
                AllowedModels = AssistantQuota.ParseModels(storedModels.GetValueOrDefault(u.Id), settings),
            })
            .OrderBy(x => string.IsNullOrEmpty(x.FullName) ? x.Login : x.FullName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        var models = settings.ModelNames()
            .Select(name => new AssistantModelOptionDto(
                name,
                string.Join(", ", settings.Modes.Values
                    .Where(m => string.Equals(settings.ModelOf(m), name, StringComparison.OrdinalIgnoreCase))
                    .Select(m => m.Title))))
            .ToList();
        return Ok(new AssistantQuotasDto(defaultLimit, month, rows) { Models = models });
    }

    /// <summary>Модели, на которых пользователю разрешено работать. Пустой список возвращает режимы по ролям.</summary>
    [HttpPut("quotas/{userId:int}/models")]
    [Authorize(Roles = AssistantRoles.Admin)]
    public async Task<IActionResult> SetModels(int userId, [FromBody] AssistantSetModelsRequest request, CancellationToken cancellationToken)
    {
        var known = options.Value.ModelNames();
        var requested = (request.Models ?? []).Select(x => x?.Trim() ?? string.Empty).Where(x => x.Length > 0).ToList();
        var models = new List<string>();
        foreach (var name in requested)
        {
            var match = known.FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));
            if (match is null) return BadRequest(new { message = $"Модели «{name}» нет в настройках ассистента." });
            if (!models.Contains(match, StringComparer.OrdinalIgnoreCase)) models.Add(match);
        }
        if (!await db.OfficeUser.AnyAsync(x => x.Id == userId, cancellationToken))
            return NotFound(new { message = "Пользователь не найден." });

        var row = await db.OfficeAssistantModelAccess.FirstOrDefaultAsync(x => x.UserId == userId, cancellationToken);
        if (models.Count == 0)
        {
            if (row is not null) db.OfficeAssistantModelAccess.Remove(row);
        }
        else if (row is null)
        {
            db.OfficeAssistantModelAccess.Add(new OfficeAssistantModelAccess { UserId = userId, Models = string.Join(",", models) });
        }
        else
        {
            row.Models = string.Join(",", models);
        }

        await db.SaveChangesAsync(cancellationToken);
        return NoContent();
    }

    /// <summary>Пустой лимит возвращает пользователя к общему значению по умолчанию.</summary>
    [HttpPut("quotas/{userId:int}")]
    [Authorize(Roles = AssistantRoles.Admin)]
    public async Task<IActionResult> SetQuota(int userId, [FromBody] AssistantSetQuotaRequest request, CancellationToken cancellationToken)
    {
        if (request.MonthlyTokenLimit is < 0)
            return BadRequest(new { message = "Лимит не может быть отрицательным." });
        if (!await db.OfficeUser.AnyAsync(x => x.Id == userId, cancellationToken))
            return NotFound(new { message = "Пользователь не найден." });

        var row = await db.OfficeAssistantQuotas.FirstOrDefaultAsync(x => x.UserId == userId, cancellationToken);
        if (request.MonthlyTokenLimit is not { } limit)
        {
            if (row is not null) db.OfficeAssistantQuotas.Remove(row);
        }
        else if (row is null)
        {
            db.OfficeAssistantQuotas.Add(new OfficeAssistantQuota { UserId = userId, MonthlyTokenLimit = limit });
        }
        else
        {
            row.MonthlyTokenLimit = limit;
        }

        await db.SaveChangesAsync(cancellationToken);
        return NoContent();
    }

    private async Task<List<AssistantHistoryMessage>> LoadHistoryAsync(int chatId, CancellationToken cancellationToken)
    {
        var messages = await db.OfficeAssistantMessages.AsNoTracking()
            .Where(x => x.ChatId == chatId)
            .OrderBy(x => x.Id)
            .Select(x => new
            {
                x.Role,
                x.Content,
                x.Reasoning,
                Files = x.Attachments.OrderBy(a => a.Id).Select(a => new { a.FileName, a.Text, a.Truncated }).ToList(),
            })
            .ToListAsync(cancellationToken);
        return messages
            .Select(m => new AssistantHistoryMessage(
                m.Role,
                m.Content,
                m.Files.Select(f => new AssistantHistoryFile(f.FileName, f.Text, f.Truncated)).ToList(),
                m.Reasoning))
            .ToList();
    }

    internal static string MakeTitle(string text, string? firstFileName)
    {
        var source = text.Length > 0 ? text : firstFileName ?? "Новый чат";
        var line = source.ReplaceLineEndings(" ").Trim();
        return line.Length <= TitleLength ? line : line[..TitleLength].TrimEnd() + "…";
    }

    private bool TryGetUserId(out int userId) =>
        int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out userId);
}
