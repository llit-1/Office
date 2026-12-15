using System.Text.RegularExpressions;

namespace Office.Server.Assistant;

/// <summary>Блок документа из упрощённого Markdown модели.</summary>
public abstract record MarkdownBlock;

public sealed record MarkdownHeading(int Level, string Text) : MarkdownBlock;

/// <summary>Абзац; Marker «•» или «1.» у пунктов списка.</summary>
public sealed record MarkdownParagraph(string Text, string? Marker = null) : MarkdownBlock;

/// <summary>Таблица: первая строка шапка.</summary>
public sealed record MarkdownTable(IReadOnlyList<IReadOnlyList<string>> Rows) : MarkdownBlock;

/// <summary>Кусок текста: жирный или обычный.</summary>
public sealed record MarkdownSpan(string Text, bool Bold);

/// <summary>
/// Разбор того Markdown, который модель пишет для документов: заголовки #–###, списки «-», «*», «1.»,
/// таблицы «| a | b |», **жирный**. Остальное идёт обычными абзацами.
/// </summary>
public static partial class AssistantMarkdown
{
    public static IReadOnlyList<MarkdownBlock> Parse(string markdown)
    {
        var blocks = new List<MarkdownBlock>();
        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index].TrimEnd();
            if (line.TrimStart().StartsWith('|'))
            {
                var rows = new List<IReadOnlyList<string>>();
                for (; index < lines.Length && lines[index].TrimStart().StartsWith('|'); index++)
                {
                    var row = lines[index].Trim();
                    if (!SeparatorLine().IsMatch(row))
                        rows.Add(row.Trim('|').Split('|').Select(cell => cell.Trim()).ToList());
                }
                index--;
                if (rows.Count > 0) blocks.Add(new MarkdownTable(rows));
                continue;
            }

            var heading = HeadingLine().Match(line);
            if (heading.Success)
            {
                blocks.Add(new MarkdownHeading(heading.Groups[1].Value.Length, heading.Groups[2].Value.Trim()));
                continue;
            }

            var bullet = BulletLine().Match(line);
            if (bullet.Success)
            {
                blocks.Add(new MarkdownParagraph(bullet.Groups[1].Value, "•"));
                continue;
            }

            var numbered = NumberedLine().Match(line);
            if (numbered.Success)
            {
                blocks.Add(new MarkdownParagraph(numbered.Groups[2].Value, numbered.Groups[1].Value + "."));
                continue;
            }

            if (line.Trim().Length > 0)
                blocks.Add(new MarkdownParagraph(line.Trim()));
        }
        return blocks;
    }

    /// <summary>Текст с **жирными** кусками.</summary>
    public static IEnumerable<MarkdownSpan> Spans(string text)
    {
        var parts = text.Split("**");
        for (var index = 0; index < parts.Length; index++)
        {
            if (parts[index].Length > 0)
                yield return new MarkdownSpan(parts[index], index % 2 == 1);
        }
    }

    [GeneratedRegex(@"^(#{1,3})\s+(.*)$")]
    private static partial Regex HeadingLine();

    [GeneratedRegex(@"^\s*[-*]\s+(.*)$")]
    private static partial Regex BulletLine();

    [GeneratedRegex(@"^\s*(\d+)[.)]\s+(.*)$")]
    private static partial Regex NumberedLine();

    [GeneratedRegex(@"^\|?\s*:?-{2,}")]
    private static partial Regex SeparatorLine();
}
