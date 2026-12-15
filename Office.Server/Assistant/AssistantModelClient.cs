using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace Office.Server.Assistant;

/// <summary>Вызов функции, который запросила модель. Arguments это JSON-строка как есть.</summary>
public sealed record AssistantToolCall(string Id, string Name, string Arguments);

/// <summary>
/// Сообщение для модели. Ответ ассистента может нести ToolCalls, а результат функции
/// идёт с ролью tool и ToolCallId того вызова, на который отвечает.
/// </summary>
public sealed record AssistantChatMessage(
    string Role,
    string Content,
    IReadOnlyList<AssistantToolCall>? ToolCalls = null,
    string? ToolCallId = null,
    string? Reasoning = null);

/// <summary>Чем отвечать: модель, глубина рассуждений (none, low, high, max) и предел ответа.</summary>
public sealed record AssistantModelMode(string Model, string Effort, int MaxOutputTokens)
{
    public bool Thinking => !string.Equals(Effort, "none", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Функция, которую модель может вызвать. Parameters это JSON Schema аргументов.</summary>
public sealed record AssistantToolDefinition(string Name, string Description, JsonObject Parameters);

public sealed record AssistantTokenUsage(int PromptTokens, int CompletionTokens)
{
    public int Total => PromptTokens + CompletionTokens;
}

/// <summary>Кусок ответа: очередной текст, рассуждения, итоговый расход токенов или собранные вызовы функций.</summary>
public sealed record AssistantStreamChunk(
    string? Text,
    AssistantTokenUsage? Usage,
    IReadOnlyList<AssistantToolCall>? ToolCalls = null,
    string? Reasoning = null);

/// <summary>Отказ провайдера. Message показывается пользователю как есть.</summary>
public sealed class AssistantProviderException(string message) : Exception(message);

public interface IAssistantModelClient
{
    /// <summary>
    /// Поток ответа. Если модель решила вызвать функции, последним куском приходят ToolCalls:
    /// их надо выполнить и спросить модель ещё раз, добавив результаты.
    /// </summary>
    IAsyncEnumerable<AssistantStreamChunk> StreamAsync(
        IReadOnlyList<AssistantChatMessage> messages,
        IReadOnlyList<AssistantToolDefinition>? tools,
        AssistantModelMode mode,
        CancellationToken cancellationToken);
}

/// <summary>
/// Потоковый chat/completions в формате OpenAI. Этот формат держат DeepSeek, DashScope (Qwen)
/// и большинство других, поэтому смена провайдера сводится к BaseUrl, Model и ключу.
/// </summary>
public sealed class OpenAiCompatibleAssistantClient(
    IHttpClientFactory httpClientFactory,
    IOptions<AssistantOptions> options,
    ILogger<OpenAiCompatibleAssistantClient> logger) : IAssistantModelClient
{
    public const string HttpClientName = "AssistantModel";

    public async IAsyncEnumerable<AssistantStreamChunk> StreamAsync(
        IReadOnlyList<AssistantChatMessage> messages,
        IReadOnlyList<AssistantToolDefinition>? tools,
        AssistantModelMode mode,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var settings = options.Value;
        if (!settings.IsConfigured)
            throw new AssistantProviderException("ИИ-ассистент ещё не настроен: администратору нужно указать ключ API.");

        var body = BuildBody(messages, tools, mode);
        using var request = new HttpRequestMessage(HttpMethod.Post, settings.BaseUrl.TrimEnd('/') + "/chat/completions")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        var client = httpClientFactory.CreateClient(HttpClientName);
        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "Assistant provider is unreachable.");
            throw new AssistantProviderException("Не удалось связаться с сервисом ИИ. Попробуйте позже.");
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Assistant provider timed out.");
            throw new AssistantProviderException("Сервис ИИ не ответил вовремя. Попробуйте позже.");
        }

        // Вызов функции приходит по частям: имя в первом куске, аргументы строкой в нескольких следующих.
        var toolCalls = new ToolCallAccumulator();
        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var error = await response.Content.ReadAsStringAsync(cancellationToken);
                logger.LogWarning("Assistant provider returned {Status}: {Body}", (int)response.StatusCode, Shorten(error));
                throw new AssistantProviderException(DescribeFailure(response.StatusCode));
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (true)
            {
                string? line;
                try
                {
                    line = await reader.ReadLineAsync(cancellationToken);
                }
                catch (IOException ex)
                {
                    logger.LogWarning(ex, "Assistant provider stream broke.");
                    throw new AssistantProviderException("Связь с сервисом ИИ оборвалась. Ответ может быть неполным.");
                }

                if (line is null)
                    break;
                if (!line.StartsWith("data:", StringComparison.Ordinal))
                    continue;

                var data = line[5..].Trim();
                if (data == "[DONE]")
                    break;
                toolCalls.Add(data);
                var chunk = ParseChunk(data);
                if (chunk is not null)
                    yield return chunk;
            }
        }

        var calls = toolCalls.Build();
        if (calls.Count > 0)
            yield return new AssistantStreamChunk(null, null, calls);
    }

    /// <summary>
    /// Тело запроса. Режим передаётся всегда явно: у новых моделей DeepSeek рассуждения включены по умолчанию.
    /// В режиме рассуждений с функциями DeepSeek требует вернуть reasoning_content всех прошлых ответов ассистента,
    /// иначе 400, поэтому у ответов без сохранённых рассуждений уходит пустая строка.
    /// </summary>
    internal static JsonObject BuildBody(
        IReadOnlyList<AssistantChatMessage> messages,
        IReadOnlyList<AssistantToolDefinition>? tools,
        AssistantModelMode mode)
    {
        var body = new JsonObject
        {
            ["model"] = mode.Model,
            ["stream"] = true,
            ["stream_options"] = new JsonObject { ["include_usage"] = true },
            ["max_tokens"] = mode.MaxOutputTokens,
            ["thinking"] = new JsonObject { ["type"] = mode.Thinking ? "enabled" : "disabled" },
            ["messages"] = new JsonArray(messages.Select(message => ToJson(message, mode.Thinking)).ToArray()),
        };
        if (mode.Thinking)
            body["reasoning_effort"] = mode.Effort.ToLowerInvariant();
        if (tools is { Count: > 0 })
        {
            body["tools"] = new JsonArray(tools.Select(tool => (JsonNode)new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description,
                    ["parameters"] = tool.Parameters.DeepClone(),
                },
            }).ToArray());
        }
        return body;
    }

    private static JsonNode ToJson(AssistantChatMessage message, bool thinking)
    {
        var node = new JsonObject { ["role"] = message.Role, ["content"] = message.Content };
        if (thinking && message.Role == "assistant")
            node["reasoning_content"] = message.Reasoning ?? "";
        if (message.ToolCallId is not null)
            node["tool_call_id"] = message.ToolCallId;
        if (message.ToolCalls is { Count: > 0 })
        {
            node["tool_calls"] = new JsonArray(message.ToolCalls.Select(call => (JsonNode)new JsonObject
            {
                ["id"] = call.Id,
                ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = call.Name, ["arguments"] = call.Arguments },
            }).ToArray());
        }
        return node;
    }

    internal static AssistantStreamChunk? ParseChunk(string data)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(data);
        }
        catch (JsonException)
        {
            return null;
        }

        // Итоговый чанк с расходом приходит с пустым choices.
        var delta = node?["choices"] is JsonArray { Count: > 0 } choices ? choices[0]?["delta"] : null;
        var text = delta?["content"] is JsonValue content ? content.GetValue<string>() : null;
        var reasoning = delta?["reasoning_content"] is JsonValue thought ? thought.GetValue<string>() : null;
        AssistantTokenUsage? usage = null;
        if (node?["usage"] is JsonObject usageNode)
        {
            usage = new AssistantTokenUsage(
                usageNode["prompt_tokens"]?.GetValue<int>() ?? 0,
                usageNode["completion_tokens"]?.GetValue<int>() ?? 0);
        }

        return string.IsNullOrEmpty(text) && string.IsNullOrEmpty(reasoning) && usage is null
            ? null
            : new AssistantStreamChunk(text, usage, Reasoning: string.IsNullOrEmpty(reasoning) ? null : reasoning);
    }

    private static string DescribeFailure(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "Сервис ИИ отклонил ключ API. Обратитесь к администратору.",
        HttpStatusCode.PaymentRequired => "На счёте сервиса ИИ закончились средства. Обратитесь к администратору.",
        HttpStatusCode.TooManyRequests => "Сервис ИИ перегружен. Попробуйте через минуту.",
        HttpStatusCode.BadRequest => "Сервис ИИ не принял запрос. Возможно, диалог или файлы слишком большие: начните новый чат.",
        _ => "Сервис ИИ временно недоступен. Попробуйте позже.",
    };

    private static string Shorten(string text) => text.Length > 500 ? text[..500] : text;

    /// <summary>Склеивает delta.tool_calls из потока по index в целые вызовы.</summary>
    internal sealed class ToolCallAccumulator
    {
        private readonly SortedDictionary<int, (string Id, string Name, StringBuilder Arguments)> calls = [];

        public void Add(string data)
        {
            JsonNode? node;
            try
            {
                node = JsonNode.Parse(data);
            }
            catch (JsonException)
            {
                return;
            }

            if (node?["choices"] is not JsonArray { Count: > 0 } choices
                || choices[0]?["delta"]?["tool_calls"] is not JsonArray deltas)
                return;

            foreach (var delta in deltas)
            {
                var index = delta?["index"]?.GetValue<int>() ?? 0;
                var current = calls.TryGetValue(index, out var existing) ? existing : (Id: "", Name: "", Arguments: new StringBuilder());
                var id = delta?["id"]?.GetValue<string>();
                var name = delta?["function"]?["name"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(id)) current.Id = id;
                if (!string.IsNullOrEmpty(name)) current.Name = name;
                current.Arguments.Append(delta?["function"]?["arguments"]?.GetValue<string>());
                calls[index] = current;
            }
        }

        public IReadOnlyList<AssistantToolCall> Build() => calls.Values
            .Where(call => call.Name.Length > 0)
            .Select((call, position) => new AssistantToolCall(
                call.Id.Length > 0 ? call.Id : $"call_{position}",
                call.Name,
                call.Arguments.Length > 0 ? call.Arguments.ToString() : "{}"))
            .ToList();
    }
}
