using System.IO.Compression;
using System.Text;
using Office.Server.Assistant;
using Office.Server.KnowledgeLibrary.ContentExtraction;
using Xunit;

namespace Office.Server.Tests;

/// <summary>Маленький архив с огромным содержимым не должен занять память сервера.</summary>
public class ZipContentLimitsTests
{
    private const int Megabyte = 1024 * 1024;

    private static readonly (string Name, string Content)[] Workbook =
    [
        ("xl/workbook.xml", """<workbook xmlns:r="r"><sheets><sheet name="Л" r:id="rId1"/></sheets></workbook>"""),
        ("xl/_rels/workbook.xml.rels", """<Relationships><Relationship Id="rId1" Target="worksheets/sheet1.xml"/></Relationships>"""),
    ];

    /// <summary>Архив, где запись состоит из начала, фрагмента, повторённого на столько мегабайт, и конца.</summary>
    private static byte[] Archive(
        string entryName, string head, string unit, int megabytes, string tail, params (string Name, string Content)[] others)
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in others)
            {
                using var other = archive.CreateEntry(name).Open();
                other.Write(Encoding.UTF8.GetBytes(content));
            }

            using var stream = archive.CreateEntry(entryName, CompressionLevel.Fastest).Open();
            stream.Write(Encoding.UTF8.GetBytes(head));
            var block = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(unit, Megabyte / Encoding.UTF8.GetByteCount(unit))));
            for (var i = 0; i < megabytes; i++)
                stream.Write(block);
            stream.Write(Encoding.UTF8.GetBytes(tail));
        }
        return buffer.ToArray();
    }

    private static void AssertTooLarge(byte[] bytes, string fileName)
    {
        Assert.InRange(bytes.Length, 1, 5 * Megabyte);
        var error = Assert.Throws<AssistantFileException>(() => AssistantFileText.Extract(bytes, fileName, 1000));
        Assert.Contains("слишком большой", error.Message);
    }

    [Fact]
    public void WordBombIsRejected() =>
        AssertTooLarge(Archive("word/document.xml", "<document><body><p><r><t>", "a", 40, "</t></r></p></body></document>"), "a.docx");

    [Fact]
    public void SharedStringsBombIsRejected() =>
        AssertTooLarge(Archive("xl/sharedStrings.xml", "<sst>", $"<si><t>{new string('a', 1000)}</t></si>", 110, "</sst>", Workbook), "a.xlsx");

    [Fact]
    public void SingleGiantRowIsRejected() =>
        AssertTooLarge(Archive("xl/worksheets/sheet1.xml", "<worksheet><sheetData><row>", "<c><v>1</v></c>", 20, "</row></sheetData></worksheet>", Workbook), "a.xlsx");

    [Fact]
    public void DeepNestingIsRejected()
    {
        var open = string.Concat(Enumerable.Repeat("<tbl><tr><tc>", 200));
        var close = string.Concat(Enumerable.Repeat("</tc></tr></tbl>", 200));
        AssertTooLarge(Archive("word/document.xml", $"<document><body>{open}<p><r><t>", "a", 1, $"</t></r></p>{close}</body></document>"), "a.docx");
    }

    [Fact]
    public void ColumnFarBeyondExcelDoesNotAllocateEmptyCells()
    {
        var bytes = Archive("xl/worksheets/sheet1.xml",
            """<worksheet><sheetData><row r="1"><c r="ZZZZZZ1"><v>7</v></c></row>""", " ", 0, "</sheetData></worksheet>", Workbook);

        Assert.Equal("Лист: Л\n1\t7", AssistantFileText.Extract(bytes, "a.xlsx", 1000).Text);
    }

    [Fact]
    public void LongWordTextIsCutAndMarked()
    {
        var bytes = Archive("word/document.xml", "<document><body>", "<p><r><t>хлеб</t></r></p>", 2, "</body></document>");

        var content = AssistantFileText.Extract(bytes, "a.docx", 1000);

        Assert.True(content.Truncated);
        Assert.Equal(1000, content.Text.Length);
    }

    [Fact]
    public async Task LibraryTakesSharedAndInlineStringsAndStopsAtItsLimit()
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, Archive("xl/worksheets/sheet1.xml",
                "<worksheet><sheetData>", "<row><c><is><t>сыр</t></is></c></row>", 8, "</sheetData></worksheet>",
                ("xl/sharedStrings.xml", "<sst><si><r><t>Хл</t></r><r><t>еб</t></r></si></sst>")));

            var text = await KnowledgeLibraryContentExtractor.ExtractAsync(path, ".xlsx", new FileInfo(path).Length, CancellationToken.None);

            Assert.StartsWith("Хлеб сыр сыр", text);
            Assert.Equal(KnowledgeLibraryContentExtractor.MaxContentLength, text!.Length);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void RowOfReferencesToOneLongStringIsCut()
    {
        var bytes = Archive("xl/worksheets/sheet1.xml",
            "<worksheet><sheetData><row>", """<c t="s"><v>0</v></c>""", 5, "</row></sheetData></worksheet>",
            [.. Workbook, ("xl/sharedStrings.xml", $"<sst><si><t>{new string('a', Megabyte)}</t></si></sst>")]);

        var content = AssistantFileText.Extract(bytes, "a.xlsx", 1000);

        Assert.True(content.Truncated);
        Assert.Equal(1000, content.Text.Length);
    }

    [Fact]
    public void EmptyParagraphsDoNotHideTheTextAfterThem()
    {
        var bytes = Archive("word/document.xml", "<document><body>", "<p/>", 1, "<p><r><t>Итог</t></r></p></body></document>");

        Assert.Equal(new AssistantFileContent("Итог", false), AssistantFileText.Extract(bytes, "a.docx", 1000));
    }
}
