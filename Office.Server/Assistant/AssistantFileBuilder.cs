using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;

namespace Office.Server.Assistant;

/// <summary>Лист Excel, как его описала модель: заголовки и строки значений.</summary>
public sealed record AssistantSheet(string Name, IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<JsonNode?>> Rows);

/// <summary>Собирает файлы ответа: xlsx через ClosedXML, docx через Open XML SDK, csv для Excel с русской локалью.</summary>
public static partial class AssistantFileBuilder
{
    public const string XlsxType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    public const string DocxType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
    public const string CsvType = "text/csv";

    public static byte[] Xlsx(IReadOnlyList<AssistantSheet> sheets)
    {
        using var workbook = new XLWorkbook();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sheet in sheets)
        {
            var worksheet = workbook.Worksheets.Add(UniqueSheetName(sheet.Name, used));
            for (var column = 0; column < sheet.Columns.Count; column++)
                worksheet.Cell(1, column + 1).Value = sheet.Columns[column];

            for (var row = 0; row < sheet.Rows.Count; row++)
            {
                var values = sheet.Rows[row];
                for (var column = 0; column < values.Count; column++)
                    SetCell(worksheet.Cell(row + 2, column + 1), values[column]);
            }

            var width = Math.Max(sheet.Columns.Count, sheet.Rows.Select(x => x.Count).DefaultIfEmpty(0).Max());
            if (width == 0) continue;
            var header = worksheet.Range(1, 1, 1, width);
            header.Style.Font.Bold = true;
            header.Style.Fill.BackgroundColor = XLColor.FromHtml("#F2F2F2");
            worksheet.SheetView.FreezeRows(1);
            if (sheet.Rows.Count > 0)
                worksheet.Range(1, 1, sheet.Rows.Count + 1, width).SetAutoFilter();
            // Ширина по первым строкам: по всему листу на десятках тысяч строк это долго.
            worksheet.Columns(1, width).AdjustToContents(1, Math.Min(sheet.Rows.Count + 1, 200), 8, 60);
        }

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    private static void SetCell(IXLCell cell, JsonNode? value)
    {
        if (value is not JsonValue scalar)
        {
            cell.Value = value?.ToJsonString() ?? "";
            return;
        }
        if (scalar.TryGetValue<decimal>(out var number))
        {
            cell.Value = number;
            return;
        }
        if (scalar.TryGetValue<bool>(out var flag))
        {
            cell.Value = flag ? "да" : "нет";
            return;
        }

        var text = scalar.ToString();
        if (DateTime.TryParseExact(text, ["yyyy-MM-dd", "yyyy-MM-ddTHH:mm", "yyyy-MM-ddTHH:mm:ss", "dd.MM.yyyy"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            cell.Value = date;
            cell.Style.DateFormat.Format = date.TimeOfDay == TimeSpan.Zero ? "dd.mm.yyyy" : "dd.mm.yyyy hh:mm";
            return;
        }
        cell.Value = text;
    }

    private static string UniqueSheetName(string name, HashSet<string> used)
    {
        var clean = SheetForbidden().Replace(name.Trim(), " ").Trim('\'', ' ');
        if (clean.Length == 0) clean = "Лист";
        if (clean.Length > 31) clean = clean[..31];
        var candidate = clean;
        for (var index = 2; !used.Add(candidate); index++)
        {
            var suffix = $" ({index})";
            candidate = clean[..Math.Min(clean.Length, 31 - suffix.Length)] + suffix;
        }
        return candidate;
    }

    [GeneratedRegex(@"[\[\]:*?/\\]")]
    private static partial Regex SheetForbidden();

    /// <summary>Точка с запятой и BOM: так Excel с русской локалью открывает файл двойным щелчком.</summary>
    public static byte[] Csv(IReadOnlyList<string> columns, IReadOnlyList<IReadOnlyList<JsonNode?>> rows)
    {
        var builder = new StringBuilder();
        builder.AppendLine(string.Join(';', columns.Select(Quote)));
        foreach (var row in rows)
            builder.AppendLine(string.Join(';', row.Select(value => Quote(CsvValue(value)))));
        return [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(builder.ToString())];
    }

    private static string CsvValue(JsonNode? value) => value switch
    {
        null => "",
        JsonValue scalar when scalar.TryGetValue<decimal>(out var number) => number.ToString(CultureInfo.GetCultureInfo("ru-RU")),
        JsonValue scalar => scalar.ToString(),
        _ => value.ToJsonString(),
    };

    private static string Quote(string value) =>
        value.IndexOfAny([';', '"', '\n', '\r']) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;

    /// <summary>Word из упрощённого Markdown (см. AssistantMarkdown).</summary>
    public static byte[] Docx(string markdown)
    {
        using var stream = new MemoryStream();
        using (var document = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document))
        {
            var main = document.AddMainDocumentPart();
            main.Document = new Document(new Body());
            AddStyles(main);
            var body = main.Document.Body!;

            foreach (var block in AssistantMarkdown.Parse(markdown))
            {
                switch (block)
                {
                    case MarkdownHeading heading:
                        body.Append(Paragraph(heading.Text, $"Heading{heading.Level}"));
                        break;
                    case MarkdownParagraph { Marker: { } marker } item:
                        body.Append(Paragraph($"{marker} {item.Text}", "ListParagraph"));
                        break;
                    case MarkdownParagraph paragraph:
                        body.Append(Paragraph(paragraph.Text, null));
                        break;
                    case MarkdownTable table:
                        body.Append(Table(table.Rows));
                        break;
                }
            }

            main.Document.Save();
        }
        return stream.ToArray();
    }

    private static Paragraph Paragraph(string text, string? style)
    {
        var paragraph = new Paragraph();
        if (style is not null)
            paragraph.Append(new ParagraphProperties(new ParagraphStyleId { Val = style }));
        foreach (var run in Runs(text))
            paragraph.Append(run);
        return paragraph;
    }

    private static IEnumerable<Run> Runs(string text) =>
        AssistantMarkdown.Spans(text).Select(span =>
        {
            var run = new Run(new Text(span.Text) { Space = SpaceProcessingModeValues.Preserve });
            if (span.Bold)
                run.PrependChild(new RunProperties(new Bold()));
            return run;
        });

    private static Table Table(IReadOnlyList<IReadOnlyList<string>> rows)
    {
        var border = new EnumValue<BorderValues>(BorderValues.Single);
        var table = new Table(new TableProperties(
            new TableWidth { Type = TableWidthUnitValues.Pct, Width = "5000" },
            new TableBorders(
                new TopBorder { Val = border, Size = 4 },
                new BottomBorder { Val = border, Size = 4 },
                new LeftBorder { Val = border, Size = 4 },
                new RightBorder { Val = border, Size = 4 },
                new InsideHorizontalBorder { Val = border, Size = 4 },
                new InsideVerticalBorder { Val = border, Size = 4 })));

        for (var index = 0; index < rows.Count; index++)
        {
            var row = new TableRow();
            foreach (var cell in rows[index])
            {
                var paragraph = Paragraph(index == 0 ? $"**{cell.Replace("**", "")}**" : cell, null);
                row.Append(new TableCell(paragraph));
            }
            table.Append(row);
        }
        return table;
    }

    private static void AddStyles(MainDocumentPart main)
    {
        var styles = main.AddNewPart<StyleDefinitionsPart>();
        styles.Styles = new Styles(
            new DocDefaults(new RunPropertiesDefault(new RunPropertiesBaseStyle(
                new RunFonts { Ascii = "Calibri", HighAnsi = "Calibri", ComplexScript = "Calibri" },
                new FontSize { Val = "22" }))),
            HeadingStyle("Heading1", "Заголовок 1", "32"),
            HeadingStyle("Heading2", "Заголовок 2", "28"),
            HeadingStyle("Heading3", "Заголовок 3", "24"),
            new Style(new StyleName { Val = "List Paragraph" }, new StyleParagraphProperties(new Indentation { Left = "360" }))
            {
                Type = StyleValues.Paragraph,
                StyleId = "ListParagraph",
            });
    }

    private static Style HeadingStyle(string id, string name, string size) =>
        new(new StyleName { Val = name },
            new StyleParagraphProperties(new SpacingBetweenLines { Before = "240", After = "120" }, new KeepNext()),
            new StyleRunProperties(new Bold(), new FontSize { Val = size }))
        {
            Type = StyleValues.Paragraph,
            StyleId = id,
        };
}
