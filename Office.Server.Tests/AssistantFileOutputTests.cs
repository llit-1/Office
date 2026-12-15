using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClosedXML.Excel;
using DocumentFormat.OpenXml.Packaging;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Office.Server.Assistant;
using Office.Server.Assistant.Connectors;
using Office.Server.DbContexts.RKNETDB;
using Xunit;

namespace Office.Server.Tests;

/// <summary>Ответ файлом: модель описывает содержимое, сервер собирает файл, отдаёт его только владельцу.</summary>
public class AssistantFileOutputTests
{
    private const int UserId = 7;
    private const int OtherUserId = 8;

    private static async Task<(AssistantTests.FakeModel Model, List<JsonElement> Events, RKNETDBContext Db)> Ask(string arguments, string? answer = "Готово.")
    {
        var db = AssistantTests.NewDb();
        var model = new AssistantTests.FakeModel();
        model.Rounds.Enqueue([new(null, null, [new AssistantToolCall("c1", FileOutputConnector.CreateTool, arguments)])]);
        if (answer is not null) model.Chunks.Add(new(answer, null));
        var controller = AssistantTests.Controller(db, UserId, model, null, "Assistant");

        await controller.Send(new(null, "Сделай файл", null), CancellationToken.None);

        return (model, AssistantTests.StreamEvents(controller), db);
    }

    private static string ToolResult(AssistantTests.FakeModel model) => model.Requests[1][^1].Content;

    [Fact]
    public async Task Excel_file_is_built_attached_to_the_answer_and_downloadable_only_by_its_owner()
    {
        var (_, events, db) = await Ask("""
            {"format":"xlsx","file_name":"Сводка: ноябрь?","sheets":[
              {"name":"Точки/итог","columns":["Точка","Выручка","Дата"],"rows":[["Ленина 5",125000.5,"2026-11-30"],["Мира 12",98000,"2026-11-30"]]}
            ]}
            """);
        await using var _db = db;

        var fileEvent = events.Single(e => e.GetProperty("type").GetString() == "file").GetProperty("file");
        Assert.Equal("Сводка ноябрь.xlsx", fileEvent.GetProperty("fileName").GetString());
        var answer = await db.OfficeAssistantMessages.SingleAsync(x => x.Role == "assistant");
        var stored = await db.OfficeAssistantFiles.SingleAsync();
        Assert.Equal(answer.Id, stored.MessageId);
        Assert.Equal(answer.ChatId, stored.ChatId);

        var download = Assert.IsType<FileContentResult>(await AssistantTests.Controller(db, UserId).DownloadFile(stored.Id, CancellationToken.None));
        Assert.Equal(AssistantFileBuilder.XlsxType, download.ContentType);
        Assert.Equal("Сводка ноябрь.xlsx", download.FileDownloadName);
        using (var workbook = new XLWorkbook(new MemoryStream(download.FileContents)))
        {
            var sheet = workbook.Worksheet(1);
            Assert.Equal("Точки итог", sheet.Name);
            Assert.Equal("Точка", sheet.Cell(1, 1).GetString());
            Assert.True(sheet.Cell(1, 1).Style.Font.Bold);
            Assert.Equal(125000.5, sheet.Cell(2, 2).GetDouble());
            Assert.Equal(new DateTime(2026, 11, 30), sheet.Cell(2, 3).GetDateTime());
            Assert.Equal("Мира 12", sheet.Cell(3, 1).GetString());
        }

        Assert.IsType<NotFoundObjectResult>(await AssistantTests.Controller(db, OtherUserId).DownloadFile(stored.Id, CancellationToken.None));

        var chat = Assert.IsType<OkObjectResult>((await AssistantTests.Controller(db, UserId).GetChat(answer.ChatId, CancellationToken.None)).Result);
        var messages = Assert.IsAssignableFrom<IReadOnlyList<Office.Server.Controllers.AssistantController.AssistantMessageDto>>(
            ((Office.Server.Controllers.AssistantController.AssistantChatDto)chat.Value!).Messages);
        Assert.Equal([new AssistantFileDto(stored.Id, "Сводка ноябрь.xlsx", stored.SizeBytes)], messages.Single(x => x.Id == answer.Id).Files);
    }

    [Fact]
    public async Task Word_file_keeps_headings_lists_tables_and_bold()
    {
        var (_, _, db) = await Ask(JsonSerializer.Serialize(new
        {
            format = "docx",
            file_name = "Регламент",
            text = "# Возврат брака\n\nСрок **3 дня**.\n\n- составить акт\n- позвонить поставщику\n\n| Шаг | Кто |\n|---|---|\n| Акт | Управляющий |",
        }));
        await using var _db = db;

        var stored = await db.OfficeAssistantFiles.SingleAsync();
        using var document = WordprocessingDocument.Open(new MemoryStream(stored.Content), false);
        var body = document.MainDocumentPart!.Document.Body!;
        var paragraphs = body.Elements<DocumentFormat.OpenXml.Wordprocessing.Paragraph>().ToList();

        Assert.Equal("Heading1", paragraphs[0].ParagraphProperties!.ParagraphStyleId!.Val!.Value);
        Assert.Equal("Возврат брака", paragraphs[0].InnerText);
        Assert.Equal("Срок 3 дня.", paragraphs[1].InnerText);
        Assert.NotNull(paragraphs[1].Elements<DocumentFormat.OpenXml.Wordprocessing.Run>().ElementAt(1).RunProperties?.Bold);
        Assert.Equal(["• составить акт", "• позвонить поставщику"], paragraphs.Skip(2).Select(x => x.InnerText));
        var table = Assert.Single(body.Elements<DocumentFormat.OpenXml.Wordprocessing.Table>());
        Assert.Equal(["ШагКто", "АктУправляющий"], table.Elements<DocumentFormat.OpenXml.Wordprocessing.TableRow>().Select(x => x.InnerText));
    }

    [Fact]
    public async Task Csv_opens_in_russian_excel_and_a_silent_model_still_gets_an_answer()
    {
        var (_, events, db) = await Ask("""
            {"format":"csv","file_name":"остатки.csv","sheets":[{"columns":["Товар","Кол-во"],"rows":[["Багет; большой",1.5],["Круассан",2]]}]}
            """, answer: null);
        await using var _db = db;

        var stored = await db.OfficeAssistantFiles.SingleAsync();
        Assert.Equal("остатки.csv", stored.FileName);
        Assert.Equal(Encoding.UTF8.GetPreamble(), stored.Content[..3]);
        Assert.Equal("Товар;Кол-во\r\n\"Багет; большой\";1,5\r\nКруассан;2\r\n".Replace("\r\n", Environment.NewLine), Encoding.UTF8.GetString(stored.Content[3..]));
        Assert.Equal("Файл готов.", (await db.OfficeAssistantMessages.SingleAsync(x => x.Role == "assistant")).Content);
        Assert.Contains(events, e => e.GetProperty("type").GetString() == "file");
    }

    [Fact]
    public async Task Pdf_keeps_cyrillic_text_and_turns_wide_tables_to_landscape()
    {
        var (model, events, db) = await Ask(JsonSerializer.Serialize(new
        {
            format = "pdf",
            file_name = "Продажи за ноябрь",
            text = "# Продажи за ноябрь\n\nВыручка выросла на **12%**.\n\n- Ленина 5: 125 000 ₽\n\n" +
                "| Точка | Пн | Вт | Ср | Чт | Пт | Сб | Вс |\n|---|---|---|---|---|---|---|---|\n| Ленина 5 | 1 | 2 | 3 | 4 | 5 | 6 | 7 |",
        }));
        await using var _db = db;

        var stored = await db.OfficeAssistantFiles.SingleAsync();
        Assert.Equal("Продажи за ноябрь.pdf", stored.FileName);
        Assert.Equal(AssistantPdfBuilder.PdfType, stored.ContentType);
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(stored.Content);
        var page = pdf.GetPage(1);
        Assert.True(page.Width > page.Height);
        var text = string.Join(" ", page.GetWords().Select(x => x.Text));
        Assert.Contains("Продажи за ноябрь", text);
        Assert.Contains("Выручка выросла на 12%.", text);
        Assert.Contains("Ленина 5", text);
        Assert.Contains(events, e => e.GetProperty("type").GetString() == "file");
        Assert.Contains("Продажи за ноябрь.pdf", ToolResult(model));
    }

    [Fact]
    public async Task Model_is_told_it_can_answer_with_a_file_even_with_portal_sections()
    {
        await using var db = AssistantTests.NewDb();
        var model = new AssistantTests.FakeModel();
        model.Chunks.Add(new("Ок", null));

        await AssistantTests.Controller(db, UserId, model, null, "Assistant", "Location").Send(new(null, "Дай отчёт в пдф", null), CancellationToken.None);

        var prompt = model.Requests[0][0].Content;
        Assert.Contains("Ты умеешь отдавать ответ файлом: Excel (xlsx), Word (docx), PDF (pdf) или CSV.", prompt);
        Assert.Contains("Это не касается файлов", prompt);
        var create = model.Tools[0]!.Single(x => x.Name == FileOutputConnector.CreateTool);
        Assert.Equal(["xlsx", "docx", "pdf", "csv"], create.Parameters["properties"]!["format"]!["enum"]!.AsArray().Select(x => x!.ToString()));
    }

    [Theory]
    [InlineData("""{"format":"xlsx","file_name":"x","sheets":[{"columns":["a"],"rows":[[1""", "Аргументы не разобрались: скорее всего файл слишком большой и ответ обрезался. Сделай файл меньше.")]
    [InlineData("""{"format":"csv","file_name":"x","sheets":[{"columns":["a"],"rows":[]},{"columns":["b"],"rows":[]}]}""", "В CSV ровно один лист.")]
    [InlineData("""{"format":"docx","file_name":"x","text":"  "}""", "Для docx нужен text.")]
    [InlineData("""{"format":"pdf","file_name":"x"}""", "Для pdf нужен text.")]
    [InlineData("""{"format":"pptx","file_name":"x"}""", "format: xlsx, docx, pdf или csv.")]
    public async Task Bad_requests_produce_no_file_and_tell_the_model_why(string arguments, string expected)
    {
        var (model, _, db) = await Ask(arguments);
        await using var _db = db;

        Assert.Equal(expected, JsonNode.Parse(ToolResult(model))!["error"]!.ToString());
        Assert.Empty(db.OfficeAssistantFiles);
    }

    [Theory]
    [InlineData("Отчёт за ноябрь", "xlsx", "Отчёт за ноябрь.xlsx")]
    [InlineData("..\\..\\secret.xlsx", "xlsx", "secret.xlsx")]
    [InlineData("  ", "docx", "Файл.docx")]
    public void File_names_are_safe(string name, string format, string expected) =>
        Assert.Equal(expected, FileOutputConnector.FileName(name, format));
}
