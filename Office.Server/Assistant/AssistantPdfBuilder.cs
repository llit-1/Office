using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
using MigraDoc.Rendering;
using PdfSharp.Fonts;

namespace Office.Server.Assistant;

/// <summary>
/// PDF из того же Markdown, что и Word: MigraDoc раскладывает текст и таблицы по страницам A4.
/// Шрифт Arial берётся из Windows: сервер портала работает на Windows, кириллица в нём есть.
/// </summary>
public static class AssistantPdfBuilder
{
    public const string PdfType = "application/pdf";
    private const string FontName = "Arial";

    /// <summary>Таблица шире этого числа колонок не помещается в книжный лист: документ становится альбомным.</summary>
    private const int PortraitMaxColumns = 6;

    private static readonly object FontSetup = new();
    private static bool fontsReady;

    public static byte[] Pdf(string markdown)
    {
        EnsureFonts();
        var blocks = AssistantMarkdown.Parse(markdown);

        var document = new Document();
        var normal = document.Styles[StyleNames.Normal]!;
        normal.Font.Name = FontName;
        normal.Font.Size = 10;
        normal.ParagraphFormat.SpaceAfter = Unit.FromPoint(4);
        SetHeading(document, StyleNames.Heading1, 16);
        SetHeading(document, StyleNames.Heading2, 13);
        SetHeading(document, StyleNames.Heading3, 11);

        var widest = blocks.OfType<MarkdownTable>().Select(x => x.Rows.Max(row => row.Count)).DefaultIfEmpty(0).Max();
        var section = document.AddSection();
        section.PageSetup = document.DefaultPageSetup.Clone();
        // Размеры задаются явно: одна Orientation.Landscape у склонированной разметки страницу не поворачивает.
        var landscape = widest > PortraitMaxColumns;
        section.PageSetup.PageWidth = Unit.FromCentimeter(landscape ? 29.7 : 21.0);
        section.PageSetup.PageHeight = Unit.FromCentimeter(landscape ? 21.0 : 29.7);
        section.PageSetup.LeftMargin = section.PageSetup.RightMargin = Unit.FromCentimeter(2);
        section.PageSetup.TopMargin = section.PageSetup.BottomMargin = Unit.FromCentimeter(1.8);
        var usableWidth = Unit.FromCentimeter((widest > PortraitMaxColumns ? 29.7 : 21.0) - 4);

        foreach (var block in blocks)
        {
            switch (block)
            {
                case MarkdownHeading heading:
                    AddSpans(section.AddParagraph(), heading.Text).Style = heading.Level switch
                    {
                        1 => StyleNames.Heading1,
                        2 => StyleNames.Heading2,
                        _ => StyleNames.Heading3,
                    };
                    break;
                case MarkdownParagraph { Marker: { } marker } item:
                    var listItem = AddSpans(section.AddParagraph(), $"{marker} {item.Text}");
                    listItem.Format.LeftIndent = Unit.FromCentimeter(0.6);
                    listItem.Format.FirstLineIndent = Unit.FromCentimeter(-0.4);
                    break;
                case MarkdownParagraph paragraph:
                    AddSpans(section.AddParagraph(), paragraph.Text);
                    break;
                case MarkdownTable table:
                    AddTable(section, table, usableWidth);
                    section.AddParagraph();
                    break;
            }
        }

        var renderer = new PdfDocumentRenderer { Document = document };
        renderer.RenderDocument();
        using var stream = new MemoryStream();
        renderer.PdfDocument.Save(stream, false);
        return stream.ToArray();
    }

    private static void SetHeading(Document document, string name, double size)
    {
        var style = document.Styles[name]!;
        style.Font.Size = size;
        style.Font.Bold = true;
        style.ParagraphFormat.SpaceBefore = Unit.FromPoint(10);
        style.ParagraphFormat.SpaceAfter = Unit.FromPoint(4);
        style.ParagraphFormat.KeepWithNext = true;
    }

    private static Paragraph AddSpans(Paragraph paragraph, string text)
    {
        foreach (var span in AssistantMarkdown.Spans(text))
        {
            if (span.Bold) paragraph.AddFormattedText(span.Text, TextFormat.Bold);
            else paragraph.AddText(span.Text);
        }
        return paragraph;
    }

    private static void AddTable(Section section, MarkdownTable source, Unit usableWidth)
    {
        var columns = source.Rows.Max(row => row.Count);
        var table = section.AddTable();
        table.Borders.Width = 0.5;
        table.Borders.Color = Colors.Gray;
        table.LeftPadding = table.RightPadding = Unit.FromPoint(3);
        table.TopPadding = table.BottomPadding = Unit.FromPoint(2);
        for (var column = 0; column < columns; column++)
            table.AddColumn(Unit.FromPoint(usableWidth.Point / columns));

        for (var index = 0; index < source.Rows.Count; index++)
        {
            var row = table.AddRow();
            if (index == 0)
            {
                row.HeadingFormat = true;
                row.Format.Font.Bold = true;
                row.Shading.Color = Color.FromRgb(0xF2, 0xF2, 0xF2);
            }
            for (var column = 0; column < source.Rows[index].Count; column++)
                AddSpans(row.Cells[column].AddParagraph(), source.Rows[index][column]);
        }
    }

    /// <summary>PDFsharp 6 без своего резолвера шрифтов берёт системные шрифты только на Windows и только если разрешить.</summary>
    private static void EnsureFonts()
    {
        if (fontsReady) return;
        lock (FontSetup)
        {
            if (fontsReady) return;
            if (!OperatingSystem.IsWindows())
                throw new InvalidOperationException("PDF собирается только на сервере Windows: нужны системные шрифты.");
            if (GlobalFontSettings.FontResolver is null)
                GlobalFontSettings.UseWindowsFontsUnderWindows = true;
            fontsReady = true;
        }
    }
}
