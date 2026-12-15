using System.Text;

namespace Office.Server.Assistant;

public sealed record AssistantHistoryFile(string FileName, string Text, bool Truncated);

public sealed record AssistantHistoryMessage(string Role, string Content, IReadOnlyList<AssistantHistoryFile> Files, string? Reasoning = null);

/// <summary>
/// Собирает запрос к модели из истории чата. Не влезает в окно, значит выпадают самые старые
/// сообщения; последнее сообщение пользователя уходит всегда.
/// </summary>
public static class AssistantContextBuilder
{
    public static List<AssistantChatMessage> Build(string systemPrompt, IReadOnlyList<AssistantHistoryMessage> history, int maxChars)
    {
        var rendered = history.Select(m => new AssistantChatMessage(m.Role, Render(m), Reasoning: m.Reasoning)).ToList();

        var budget = maxChars - systemPrompt.Length;
        var start = rendered.Count;
        while (start > 0)
        {
            var next = Length(rendered[start - 1]);
            if (start < rendered.Count && next > budget) break;
            budget -= next;
            start--;
        }

        // Ответ без вопроса в начале контекста модели только мешает.
        while (start < rendered.Count - 1 && rendered[start].Role != "user")
            start++;

        var result = new List<AssistantChatMessage>(rendered.Count - start + 1) { new("system", systemPrompt) };
        result.AddRange(rendered.Skip(start));
        return result;
    }

    /// <summary>Рассуждения тоже уходят модели, поэтому считаются в окне.</summary>
    public static int CharCount(IEnumerable<AssistantChatMessage> messages) => messages.Sum(Length);

    private static int Length(AssistantChatMessage message) => message.Content.Length + (message.Reasoning?.Length ?? 0);

    internal static string Render(AssistantHistoryMessage message)
    {
        if (message.Files.Count == 0) return message.Content;

        var text = new StringBuilder();
        foreach (var file in message.Files)
        {
            text.Append("Файл: ").Append(file.FileName).Append('\n');
            if (file.Truncated) text.Append("(файл большой, ниже только его начало)\n");
            text.Append("```\n").Append(file.Text).Append("\n```\n\n");
        }
        text.Append(message.Content);
        return text.ToString();
    }
}
