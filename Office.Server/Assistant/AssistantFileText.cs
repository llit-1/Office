using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using Office.Server.KnowledgeLibrary.ContentExtraction;
using UglyToad.PdfPig;

namespace Office.Server.Assistant;

/// <summary>Файл не читается. Message показывается пользователю.</summary>
public sealed class AssistantFileException(string message) : Exception(message);

public sealed record AssistantFileContent(string Text, bool Truncated);

/// <summary>
/// Текст файла для модели. В отличие от индексатора библиотеки знаний здесь важна структура:
/// Excel идёт построчно с числами и датами, Word сохраняет абзацы и строки таблиц.
/// </summary>
public static class AssistantFileText
{
    public static readonly string[] SupportedExtensions =
        [".xlsx", ".xlsm", ".xls", ".docx", ".docm", ".doc", ".pdf", ".txt", ".csv", ".md", ".json", ".xml"];

    public static bool IsSupported(string fileName) =>
        SupportedExtensions.Contains(Path.GetExtension(fileName), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Текст файла не длиннее maxChars. Excel читается потоково и бросается на лимите:
    /// файл на десятки мегабайт иначе разворачивается в сотни мегабайт XML в памяти.
    /// </summary>
    public static AssistantFileContent Extract(byte[] bytes, string fileName, int maxChars)
    {
        var extension = Path.GetExtension(fileName).ToLowerInvariant();
        string? text;
        var truncated = false;
        try
        {
            switch (extension)
            {
                case ".xlsx" or ".xlsm":
                    (text, truncated) = XlsxTable.Extract(bytes, maxChars);
                    break;
                case ".docx" or ".docm":
                    text = DocxText.Extract(bytes, maxChars);
                    break;
                case ".pdf":
                    text = ExtractPdf(bytes);
                    break;
                case ".xls":
                    text = LegacyXlsTextExtractor.Extract(bytes);
                    break;
                case ".doc":
                    text = LegacyDocTextExtractor.Extract(bytes);
                    break;
                case ".txt" or ".csv" or ".md" or ".json" or ".xml":
                    text = PlainTextExtractor.Decode(bytes);
                    break;
                default:
                    throw new AssistantFileException("Этот тип файла не поддерживается. Подойдут Excel, Word, PDF и текстовые файлы.");
            }
        }
        catch (AssistantFileException)
        {
            throw;
        }
        catch (ZipContentTooLargeException)
        {
            throw new AssistantFileException("Файл слишком большой после распаковки. Разделите его на части.");
        }
        catch (Exception)
        {
            throw new AssistantFileException("Не удалось прочитать файл. Возможно, он повреждён или защищён паролем.");
        }

        text = text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            throw new AssistantFileException(extension == ".pdf"
                ? "В PDF нет текстового слоя: скорее всего это скан. Сканы пока не поддерживаются."
                : "В файле не нашлось текста.");
        }

        if (text.Length > maxChars)
        {
            text = text[..maxChars];
            truncated = true;
        }

        return new AssistantFileContent(text, truncated);
    }

    private static string ExtractPdf(byte[] bytes)
    {
        const int maxPages = 300;
        using var document = PdfDocument.Open(bytes);
        var output = new StringBuilder();
        var pageNumber = 0;
        foreach (var page in document.GetPages())
        {
            if (++pageNumber > maxPages) break;
            var text = PageLines(page);
            if (string.IsNullOrWhiteSpace(text)) continue;
            output.Append("--- Страница ").Append(pageNumber).Append(" ---\n").Append(text.Trim()).Append("\n\n");
        }

        return output.ToString();
    }

    /// <summary>Слова страницы, собранные в строки по высоте: page.Text склеивает всё в одну строку.</summary>
    private static string PageLines(UglyToad.PdfPig.Content.Page page)
    {
        var words = page.GetWords()
            .OrderByDescending(w => w.BoundingBox.Bottom)
            .ThenBy(w => w.BoundingBox.Left)
            .ToList();
        var lines = new List<List<UglyToad.PdfPig.Content.Word>>();
        foreach (var word in words)
        {
            var line = lines.Count > 0 ? lines[^1] : null;
            var tolerance = Math.Max(1, word.BoundingBox.Height / 2);
            if (line is not null && Math.Abs(line[0].BoundingBox.Bottom - word.BoundingBox.Bottom) <= tolerance)
                line.Add(word);
            else
                lines.Add([word]);
        }

        return string.Join('\n', lines.Select(line => string.Join(' ', line.OrderBy(w => w.BoundingBox.Left).Select(w => w.Text))));
    }
}

/// <summary>Абзацы и таблицы из word/document.xml: абзац на строку, ячейки через табуляцию.</summary>
internal static class DocxText
{
    /// <summary>Текст обрывается сразу за maxChars: точно обрезает и помечает его вызывающий код.</summary>
    public static string? Extract(byte[] bytes, int maxChars)
    {
        using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        var body = ZipXmlHelper.ReadEntryAsXml(archive, "word/document.xml")?.Root?
            .Elements().FirstOrDefault(e => e.Name.LocalName == "body");
        if (body is null) return null;

        var output = new StringBuilder();
        foreach (var block in body.Elements())
        {
            if (output.Length > maxChars) break;
            if (block.Name.LocalName == "p")
            {
                var text = ParagraphText(block);
                // Пустые абзацы подряд не должны съесть лимит раньше текста.
                if (text.Length == 0 && EndsWithBlankLine(output)) continue;
                output.Append(text).Append('\n');
            }
            else if (block.Name.LocalName == "tbl")
            {
                foreach (var row in block.Descendants().Where(e => e.Name.LocalName == "tr"))
                {
                    var cells = row.Elements().Where(e => e.Name.LocalName == "tc").Select(cell => CellText(cell, maxChars));
                    output.Append(string.Join('\t', cells)).Append('\n');
                    if (output.Length > maxChars) break;
                }
                output.Append('\n');
            }
        }

        return CollapseBlankLines(output.ToString());
    }

    private static bool EndsWithBlankLine(StringBuilder output) =>
        output.Length == 0 || (output.Length > 1 && output[^1] == '\n' && output[^2] == '\n');

    private static string CellText(XElement cell, int maxChars)
    {
        var text = new StringBuilder();
        var first = true;
        foreach (var paragraph in cell.Descendants().Where(e => e.Name.LocalName == "p"))
        {
            if (text.Length > maxChars) break;
            if (!first) text.Append(' ');
            first = false;
            text.Append(ParagraphText(paragraph));
        }
        return text.ToString().Trim();
    }

    private static string ParagraphText(XElement paragraph)
    {
        var text = new StringBuilder();
        foreach (var node in paragraph.Descendants())
        {
            switch (node.Name.LocalName)
            {
                case "t": text.Append(node.Value); break;
                case "tab": text.Append('\t'); break;
                case "br" or "cr": text.Append('\n'); break;
            }
        }
        return text.ToString();
    }

    internal static string CollapseBlankLines(string text) =>
        System.Text.RegularExpressions.Regex.Replace(text, @"\n{3,}", "\n\n");
}

/// <summary>
/// Листы .xlsx построчно: «Лист: имя (диапазон)», затем строки с номером и ячейками через табуляцию.
/// Числа берутся как есть, даты по формату ячейки превращаются в дд.мм.гггг. Листы читаются
/// по одной строке и бросаются, как только набран лимит текста.
/// </summary>
internal static class XlsxTable
{
    // Встроенные форматы Excel с датой или временем.
    private static readonly HashSet<int> BuiltInDateFormats = [14, 15, 16, 17, 18, 19, 20, 21, 22, 45, 46, 47];

    // Последний столбец Excel: XFD. Ссылка дальше него бывает только в подделанном файле.
    private const int MaxColumns = 16_384;

    public static (string Text, bool Truncated) Extract(byte[] bytes, int maxChars)
    {
        using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        var sharedStrings = ReadSharedStrings(archive);
        var dateStyles = ReadDateStyles(archive);
        var output = new StringBuilder();

        foreach (var (name, path) in ReadSheets(archive))
        {
            var entry = archive.Entries.FirstOrDefault(e => string.Equals(e.FullName, path, StringComparison.OrdinalIgnoreCase));
            if (entry is null) continue;

            string? dimension = null;
            var headerWritten = false;
            foreach (var row in ZipXmlHelper.StreamElements(entry, ZipXmlHelper.MaxSheetBytes, "dimension", "row"))
            {
                if (row.Name.LocalName == "dimension")
                {
                    dimension = (string?)row.Attribute("ref");
                    continue;
                }

                var line = RowLine(row, sharedStrings, dateStyles, maxChars);
                if (line is null) continue;

                if (!headerWritten)
                {
                    output.Append("Лист: ").Append(name);
                    if (!string.IsNullOrEmpty(dimension)) output.Append(" (диапазон ").Append(dimension).Append(')');
                    output.Append('\n');
                    headerWritten = true;
                }

                output.Append(line).Append('\n');
                if (output.Length >= maxChars)
                    return (output.ToString(0, maxChars), true);
            }

            if (headerWritten) output.Append('\n');
        }

        return (output.ToString(), false);
    }

    private static string? RowLine(XElement row, IReadOnlyList<string> sharedStrings, HashSet<int> dateStyles, int maxChars)
    {
        var cells = new List<string>();
        var length = 0L;
        foreach (var cell in row.Elements().Where(e => e.Name.LocalName == "c"))
        {
            var column = ColumnIndex((string?)cell.Attribute("r"));
            var index = column ?? cells.Count;
            while (cells.Count < index) cells.Add(string.Empty);
            var value = CellValue(cell, sharedStrings, dateStyles).Replace('\t', ' ').Replace("\r", "").Replace('\n', ' ');
            if (cells.Count == index) cells.Add(value); else cells[index] = value;
            // Много ячеек могут ссылаться на одну длинную строку: маленький XML развернулся бы в гигабайты.
            length += value.Length;
            if (length > maxChars) break;
        }

        while (cells.Count > 0 && cells[^1].Length == 0) cells.RemoveAt(cells.Count - 1);
        return cells.Count == 0 ? null : ((string?)row.Attribute("r") ?? "") + "\t" + string.Join('\t', cells);
    }

    private static string CellValue(XElement cell, IReadOnlyList<string> sharedStrings, HashSet<int> dateStyles)
    {
        var type = (string?)cell.Attribute("t");
        if (type == "inlineStr")
            return string.Concat(cell.Descendants().Where(e => e.Name.LocalName == "t").Select(e => e.Value));

        var raw = cell.Elements().FirstOrDefault(e => e.Name.LocalName == "v")?.Value;
        if (raw is null) return string.Empty;

        switch (type)
        {
            case "s":
                return int.TryParse(raw, out var index) && index >= 0 && index < sharedStrings.Count ? sharedStrings[index] : string.Empty;
            case "b":
                return raw == "1" ? "ИСТИНА" : "ЛОЖЬ";
            case "str" or "e":
                return raw;
        }

        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
            return raw;

        if (int.TryParse((string?)cell.Attribute("s"), out var style) && dateStyles.Contains(style) && number is > 0 and < 2958466)
        {
            var date = DateTime.FromOADate(number);
            return date.TimeOfDay == TimeSpan.Zero ? date.ToString("dd.MM.yyyy") : date.ToString("dd.MM.yyyy HH:mm");
        }

        return number.ToString("0.##########", CultureInfo.InvariantCulture);
    }

    private static List<string> ReadSharedStrings(ZipArchive archive)
    {
        var result = new List<string>();
        var entry = archive.Entries.FirstOrDefault(e => string.Equals(e.FullName, "xl/sharedStrings.xml", StringComparison.OrdinalIgnoreCase));
        if (entry is null) return result;

        foreach (var item in ZipXmlHelper.StreamElements(entry, ZipXmlHelper.MaxSharedStringsBytes, "si"))
        {
            result.Add(string.Concat(item.Descendants()
                .Where(e => e.Name.LocalName == "t" && e.Parent?.Name.LocalName != "rPh")
                .Select(e => e.Value)));
        }
        return result;
    }

    /// <summary>Номера стилей ячеек (cellXfs), у которых формат числа это дата.</summary>
    private static HashSet<int> ReadDateStyles(ZipArchive archive)
    {
        var result = new HashSet<int>();
        var root = ZipXmlHelper.ReadEntryAsXml(archive, "xl/styles.xml")?.Root;
        if (root is null) return result;

        var customDateFormats = root.Elements().FirstOrDefault(e => e.Name.LocalName == "numFmts")?
            .Elements().Where(e => IsDateFormat((string?)e.Attribute("formatCode")))
            .Select(e => (int?)e.Attribute("numFmtId") ?? -1)
            .ToHashSet() ?? [];

        var xfs = root.Elements().FirstOrDefault(e => e.Name.LocalName == "cellXfs")?.Elements().ToList() ?? [];
        for (var i = 0; i < xfs.Count; i++)
        {
            var formatId = (int?)xfs[i].Attribute("numFmtId") ?? 0;
            if (BuiltInDateFormats.Contains(formatId) || customDateFormats.Contains(formatId))
                result.Add(i);
        }
        return result;
    }

    internal static bool IsDateFormat(string? code)
    {
        if (string.IsNullOrEmpty(code)) return false;
        // Текст в кавычках и в квадратных скобках (цвета, локали) не про дату.
        var cleaned = System.Text.RegularExpressions.Regex.Replace(code, "\"[^\"]*\"|\\[[^\\]]*\\]|\\\\.", "");
        return cleaned.IndexOfAny(['d', 'D', 'y', 'Y']) >= 0
            || (cleaned.Contains('m', StringComparison.OrdinalIgnoreCase) && cleaned.Contains('h', StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Листы в порядке книги с путями к их XML.</summary>
    private static List<(string Name, string Path)> ReadSheets(ZipArchive archive)
    {
        var workbook = ZipXmlHelper.ReadEntryAsXml(archive, "xl/workbook.xml")?.Root;
        var rels = ZipXmlHelper.ReadEntryAsXml(archive, "xl/_rels/workbook.xml.rels")?.Root;
        var targets = rels?.Elements()
            .Where(e => e.Name.LocalName == "Relationship")
            .ToDictionary(e => (string?)e.Attribute("Id") ?? "", e => (string?)e.Attribute("Target") ?? "") ?? [];

        var result = new List<(string, string)>();
        foreach (var sheet in workbook?.Descendants().Where(e => e.Name.LocalName == "sheet") ?? [])
        {
            if ((string?)sheet.Attribute("state") is "hidden" or "veryHidden") continue;
            var relationId = sheet.Attributes().FirstOrDefault(a => a.Name.LocalName == "id")?.Value;
            if (relationId is null || !targets.TryGetValue(relationId, out var target)) continue;
            var path = target.StartsWith('/') ? target.TrimStart('/') : "xl/" + target;
            result.Add(((string?)sheet.Attribute("name") ?? "", path));
        }
        return result;
    }

    internal static int? ColumnIndex(string? reference)
    {
        if (string.IsNullOrEmpty(reference)) return null;
        var index = 0;
        var letters = 0;
        foreach (var ch in reference)
        {
            if (ch is >= 'A' and <= 'Z') { index = index * 26 + (ch - 'A' + 1); letters++; }
            else break;
            if (index > MaxColumns) return null;
        }
        return letters == 0 ? null : index - 1;
    }
}
