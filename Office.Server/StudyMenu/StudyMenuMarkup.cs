using System.Net;
using System.Text.RegularExpressions;

namespace Office.Server.StudyMenu;

/// <summary>
/// Состав хранится текстом с разметкой **жирный** и ==выделение==, а не HTML:
/// страница открывается без входа, и HTML из базы на ней был бы готовой дырой.
/// </summary>
public static partial class StudyMenuMarkup
{
    /// <summary>Переводит HTML карточки Tilda в разметку: strong в **…**, цветной текст в ==…==, br в перенос.</summary>
    public static string FromTildaHtml(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return string.Empty;

        var text = LineBreak().Replace(html, "\n");
        text = AccentTag().Replace(text, match => Wrap(match.Groups["body"].Value, "=="));
        text = BoldTag().Replace(text, match => Wrap(match.Groups["body"].Value, "**"));
        text = AnyTag().Replace(text, string.Empty);
        text = WebUtility.HtmlDecode(text).Replace(' ', ' ');
        text = SpacesBeforeBreak().Replace(text, "\n");
        text = ExtraBreaks().Replace(text, "\n\n");
        return text.Trim();
    }

    private static string Wrap(string body, string marker)
    {
        var inner = AnyTag().Replace(body, string.Empty);
        if (string.IsNullOrWhiteSpace(inner))
            return inner;

        // Пробелы внутри маркеров ломают разметку: «** Основа:**» не распознаётся.
        var leading = inner[..(inner.Length - inner.TrimStart().Length)];
        var trailing = inner[inner.TrimEnd().Length..];
        return $"{leading}{marker}{inner.Trim()}{marker}{trailing}";
    }

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex LineBreak();

    [GeneratedRegex(@"<(?<tag>strong|b|span)\b[^>]*style\s*=\s*""[^""]*color[^""]*""[^>]*>(?<body>.*?)</\k<tag>>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex AccentTag();

    [GeneratedRegex(@"<(?<tag>strong|b)\b[^>]*>(?<body>.*?)</\k<tag>>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex BoldTag();

    [GeneratedRegex(@"<[^>]*>")]
    private static partial Regex AnyTag();

    [GeneratedRegex(@"[ \t]+\n")]
    private static partial Regex SpacesBeforeBreak();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex ExtraBreaks();
}
