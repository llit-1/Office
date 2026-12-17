using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Office.Server.Assistant;
using Office.Server.Controllers;
using Office.Server.DbContexts.RKNETDB;
using Office.Server.DbContexts.RKNETDB.Models;
using Xunit;

namespace Office.Server.Tests;

public class AssistantTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    /// <summary>Модель отвечает заданными кусками и запоминает, что ей прислали.</summary>
    internal sealed class FakeModel : IAssistantModelClient
    {
        public List<AssistantStreamChunk> Chunks { get; } = [];
        /// <summary>Ответы по кругам вызова функций; когда кончились, идут Chunks.</summary>
        public Queue<List<AssistantStreamChunk>> Rounds { get; } = new();
        public string? FailWith { get; set; }
        public List<IReadOnlyList<AssistantChatMessage>> Requests { get; } = [];
        public List<IReadOnlyList<AssistantToolDefinition>?> Tools { get; } = [];
        public List<AssistantModelMode> Modes { get; } = [];

        public async IAsyncEnumerable<AssistantStreamChunk> StreamAsync(
            IReadOnlyList<AssistantChatMessage> messages,
            IReadOnlyList<AssistantToolDefinition>? tools,
            AssistantModelMode mode,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Requests.Add(messages.ToList());
            Tools.Add(tools);
            Modes.Add(mode);
            foreach (var chunk in Rounds.Count > 0 ? Rounds.Dequeue() : Chunks)
            {
                await Task.Yield();
                yield return chunk;
            }
            if (FailWith is not null) throw new AssistantProviderException(FailWith);
        }
    }

    internal static RKNETDBContext NewDb() =>
        new(new DbContextOptionsBuilder<RKNETDBContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    internal static AssistantOptions Settings() => new() { ApiKey = "test", DefaultMonthlyTokenLimit = 1000 };

    internal static AssistantController Controller(
        RKNETDBContext db,
        int userId,
        FakeModel? model = null,
        AssistantOptions? settings = null,
        params string[] roles)
    {
        var options = Options.Create(settings ?? Settings());
        var clock = new FixedClock(Now);
        var claims = roles.Select(role => new Claim(ClaimTypes.Role, role)).Prepend(new Claim(ClaimTypes.NameIdentifier, userId.ToString()));
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")),
        };
        http.Response.Body = new MemoryStream();
        return new AssistantController(db, model ?? new FakeModel(), new AssistantQuota(db, options, clock), Connectors(db, options, clock), options, clock, NullLogger<AssistantController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };
    }

    /// <summary>Те же разделы, что регистрирует Program.cs.</summary>
    internal static AssistantConnectors Connectors(RKNETDBContext db, IOptions<AssistantOptions> options, TimeProvider clock) =>
        new([
            new AssistantKnowledgeTools(new AssistantKnowledgeAccess(db), options),
            new Office.Server.Assistant.Connectors.OrdersConnector(db, new Office.Server.Services.GlobalService(db), clock),
            new Office.Server.Assistant.Connectors.TradePointsConnector(db),
            new Office.Server.Assistant.Connectors.FranchiseeReportsConnector(db, new Office.Server.Services.GlobalService(db), FranchiseeReports(db), clock),
            new Office.Server.Assistant.Connectors.ReportFilesConnector(db, options, NullLogger<Office.Server.Assistant.Connectors.ReportFilesConnector>.Instance),
            new Office.Server.Assistant.Connectors.FileOutputConnector(db, clock),
        ], options);

    internal static Office.Server.Reports.FranchiseeReportBuilder FranchiseeReports(RKNETDBContext db) => new(
        db,
        new Office.Server.DbContexts.RK7.Rk7Context(new DbContextOptionsBuilder<Office.Server.DbContexts.RK7.Rk7Context>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options),
        new Office.Server.DbContexts.Reports1C.Reports1CContext(new DbContextOptionsBuilder<Office.Server.DbContexts.Reports1C.Reports1CContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options),
        new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());

    internal static List<JsonElement> StreamEvents(AssistantController controller)
    {
        var body = (MemoryStream)controller.HttpContext.Response.Body;
        return Encoding.UTF8.GetString(body.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .ToList();
    }

    private static int? ErrorStatus(IActionResult result) => (result as ObjectResult)?.StatusCode;

    private static async Task<int> UploadAsync(RKNETDBContext db, int userId, string fileName, byte[] bytes)
    {
        var file = new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", fileName);
        var result = await Controller(db, userId).UploadAttachment(file, default);
        return Assert.IsType<AssistantController.AssistantAttachmentDto>(Assert.IsType<OkObjectResult>(result.Result).Value).Id;
    }

    [Fact]
    public async Task Answer_is_streamed_saved_and_charged_by_provider_usage()
    {
        var db = NewDb();
        var model = new FakeModel();
        model.Chunks.AddRange([new("При", null), new("вет", null), new(null, new AssistantTokenUsage(40, 2))]);
        var controller = Controller(db, 7, model);

        Assert.IsType<EmptyResult>(await controller.Send(new(null, "Привет", null), default));

        var events = StreamEvents(controller);
        Assert.Equal(["start", "delta", "delta", "done"], events.Select(e => e.GetProperty("type").GetString()));
        Assert.Equal(42, events[^1].GetProperty("usage").GetProperty("used").GetInt64());

        var chat = await db.OfficeAssistantChats.Include(x => x.Messages).SingleAsync();
        Assert.Equal((7, "Привет"), (chat.UserId, chat.Title));
        Assert.Equal([("user", "Привет"), ("assistant", "Привет")], chat.Messages.OrderBy(x => x.Id).Select(x => (x.Role, x.Content)));
        Assert.Equal(42, (await db.OfficeAssistantUsage.SingleAsync()).TokensUsed);
    }

    [Fact]
    public async Task Chosen_mode_is_remembered_charged_with_weight_and_its_reasoning_goes_back_to_the_model()
    {
        var db = NewDb();
        var model = new FakeModel();
        model.Rounds.Enqueue([new(null, null, Reasoning: "Думаю о продажах."), new("Ответ.", null), new(null, new AssistantTokenUsage(40, 2))]);
        model.Rounds.Enqueue([new("Второй.", null), new(null, new AssistantTokenUsage(10, 0))]);
        var controller = Controller(db, 7, model, roles: "AssistantAdmin");

        await controller.Send(new(null, "Продажи", null, "deep"), default);

        Assert.Equal(new AssistantModelMode("deepseek-v4-pro", "max", 64_000), model.Modes[0]);
        Assert.Contains(StreamEvents(controller), e => e.GetProperty("type").GetString() == "status" && e.GetProperty("text").GetString() == "Думаю…");
        Assert.DoesNotContain(StreamEvents(controller), e => e.ToString().Contains("Думаю о продажах."));
        var chat = await db.OfficeAssistantChats.SingleAsync();
        Assert.Equal("deep", chat.Mode);
        var answer = await db.OfficeAssistantMessages.SingleAsync(x => x.Role == "assistant");
        Assert.Equal("Думаю о продажах.", answer.Reasoning);
        Assert.Equal(42 * 3, answer.TokensUsed);

        // Без режима в запросе чат отвечает своим сохранённым режимом и возвращает модели прошлые рассуждения.
        await Controller(db, 7, model, roles: "AssistantAdmin").Send(new(chat.Id, "Ещё", null), default);

        Assert.Equal("deepseek-v4-pro", model.Modes[1].Model);
        Assert.Equal("Думаю о продажах.", model.Requests[1].Single(m => m.Role == "assistant").Reasoning);
        var reply = await Controller(db, 7, roles: "AssistantAdmin").GetChat(chat.Id, default);
        Assert.Equal("deep", Assert.IsType<AssistantController.AssistantChatDto>(Assert.IsType<OkObjectResult>(reply.Result).Value).Mode);
    }

    [Fact]
    public async Task Closed_or_unknown_mode_is_refused_and_lost_access_falls_back_to_fast()
    {
        var db = NewDb();
        var model = new FakeModel();
        var settings = Settings();
        settings.DefaultMonthlyTokenLimit = 1_000_000;
        model.Chunks.Add(new("Ок", null));

        Assert.Equal(400, ErrorStatus(await Controller(db, 7, model, settings).Send(new(null, "Привет", null, "deep"), default)));
        Assert.Equal(400, ErrorStatus(await Controller(db, 7, model, settings).Send(new(null, "Привет", null, "turbo"), default)));
        Assert.Empty(model.Requests);

        await Controller(db, 7, model, settings, "AssistantAdmin").Send(new(null, "Привет", null, "deep"), default);
        var chatId = (await db.OfficeAssistantChats.SingleAsync()).Id;
        var again = Controller(db, 7, model, settings);
        Assert.IsType<EmptyResult>(await again.Send(new(chatId, "Снова", null), default));
        Assert.DoesNotContain(StreamEvents(again), e => e.GetProperty("type").GetString() == "error");

        Assert.Equal("deepseek-flash", model.Modes[1].Model);
        Assert.False(model.Modes[1].Thinking);
        Assert.Equal("fast", (await db.OfficeAssistantChats.AsNoTracking().SingleAsync()).Mode);

        var modes = (await Controller(db, 7).GetModes(default)).Value!;
        Assert.Equal(["fast", "think"], modes.Select(x => x.Id));
        Assert.Equal(["fast", "think", "deep"], (await Controller(db, 7, roles: "AssistantAdmin").GetModes(default)).Value!.Select(x => x.Id));
    }

    [Fact]
    public async Task Personal_model_list_replaces_mode_roles()
    {
        var db = NewDb();
        db.OfficeUser.Add(new OfficeUser { Id = 7, Login = "ivanov", Actual = 1 });
        await db.SaveChangesAsync();
        var admin = Controller(db, 1, roles: "AssistantAdmin");

        Assert.IsType<NoContentResult>(await admin.SetModels(7, new(["DeepSeek-V4-Pro"]), default));
        Assert.Equal("deepseek-v4-pro", (await db.OfficeAssistantModelAccess.AsNoTracking().SingleAsync()).Models);
        Assert.Equal(["deep"], (await Controller(db, 7).GetModes(default)).Value!.Select(x => x.Id));

        // Быстрый режим закрыт: запрос с ним отклоняется, а без режима чат идёт на открытой модели.
        var model = new FakeModel();
        model.Chunks.Add(new("Ок", null));
        Assert.IsType<BadRequestObjectResult>(await Controller(db, 7, model).Send(new(null, "Привет", null, "fast"), default));
        Assert.IsType<EmptyResult>(await Controller(db, 7, model).Send(new(null, "Привет", null), default));
        Assert.Equal("deepseek-v4-pro", Assert.Single(model.Modes).Model);
        Assert.Equal("deep", (await db.OfficeAssistantChats.AsNoTracking().SingleAsync()).Mode);

        // Только flash закрывает глубокий режим даже администратору.
        db.OfficeUser.Add(new OfficeUser { Id = 2, Login = "admin2", Actual = 1 });
        await db.SaveChangesAsync();
        await admin.SetModels(2, new(["deepseek-flash"]), default);
        Assert.Equal(["fast", "think"], (await Controller(db, 2, roles: "AssistantAdmin").GetModes(default)).Value!.Select(x => x.Id));

        Assert.IsType<BadRequestObjectResult>(await admin.SetModels(7, new(["gpt-5"]), default));
        Assert.IsType<NoContentResult>(await admin.SetModels(7, new([]), default));
        Assert.Null(await db.OfficeAssistantModelAccess.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == 7));
        Assert.Equal(["fast", "think"], (await Controller(db, 7).GetModes(default)).Value!.Select(x => x.Id));
    }

    [Fact]
    public void Stored_models_missing_from_settings_fall_back_to_roles()
    {
        Assert.Null(AssistantQuota.ParseModels("old-model", Settings()));
        Assert.Null(AssistantQuota.ParseModels(null, Settings()));
        Assert.Equal(["deepseek-flash"], AssistantQuota.ParseModels("old-model, DEEPSEEK-FLASH", Settings())!);
    }

    [Fact]
    public async Task Next_message_sends_previous_dialog_and_files_to_the_model()
    {
        var db = NewDb();
        var fileId = await UploadAsync(db, 7, "план.csv", Encoding.UTF8.GetBytes("Месяц;Выручка\nЯнварь;100"));
        var model = new FakeModel();
        model.Chunks.Add(new("Ок", null));
        await Controller(db, 7, model).Send(new(null, "Посчитай", [fileId]), default);
        var chatId = (await db.OfficeAssistantChats.SingleAsync()).Id;

        await Controller(db, 7, model).Send(new(chatId, "А за февраль?", null), default);

        var second = model.Requests[^1];
        Assert.Equal(["system", "user", "assistant", "user"], second.Select(m => m.Role));
        Assert.Contains("Файл: план.csv", second[1].Content);
        Assert.Contains("Январь;100", second[1].Content);
        Assert.Equal("А за февраль?", second[^1].Content);
    }

    [Fact]
    public async Task Exhausted_limit_is_refused_before_calling_the_model()
    {
        var db = NewDb();
        db.OfficeAssistantUsage.Add(new OfficeAssistantUsage { UserId = 7, Month = new DateTime(2026, 12, 1), TokensUsed = 1000 });
        await db.SaveChangesAsync();
        var model = new FakeModel();

        var result = await Controller(db, 7, model).Send(new(null, "Привет", null), default);

        Assert.Equal(StatusCodes.Status429TooManyRequests, ErrorStatus(result));
        Assert.Empty(model.Requests);
        Assert.Empty(db.OfficeAssistantChats);
    }

    [Fact]
    public async Task Usage_of_last_month_does_not_count_against_this_month()
    {
        var db = NewDb();
        db.OfficeAssistantUsage.Add(new OfficeAssistantUsage { UserId = 7, Month = new DateTime(2026, 11, 1), TokensUsed = 5000 });
        await db.SaveChangesAsync();

        var result = await Controller(db, 7).GetUsage(default);

        var usage = Assert.IsType<AssistantUsageDto>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal((0L, 1000L), (usage.Used, usage.Limit));
    }

    [Fact]
    public async Task Personal_limit_overrides_the_default_and_empty_value_resets_it()
    {
        var db = NewDb();
        db.OfficeUser.Add(new OfficeUser { Id = 7, Login = "ivanov", Actual = 1 });
        await db.SaveChangesAsync();
        var admin = Controller(db, 1);

        Assert.IsType<NoContentResult>(await admin.SetQuota(7, new(5000), default));
        var usage = Assert.IsType<AssistantUsageDto>(Assert.IsType<OkObjectResult>((await Controller(db, 7).GetUsage(default)).Result).Value);
        Assert.Equal(5000, usage.Limit);

        Assert.IsType<NoContentResult>(await admin.SetQuota(7, new(null), default));
        usage = Assert.IsType<AssistantUsageDto>(Assert.IsType<OkObjectResult>((await Controller(db, 7).GetUsage(default)).Result).Value);
        Assert.Equal(1000, usage.Limit);
    }

    [Fact]
    public async Task Quota_list_shows_only_active_users_with_assistant_roles()
    {
        var db = NewDb();
        var role = new OfficeRole { Role = AssistantRoles.User, Name = "Доступ" };
        var group = new OfficeGroup { Name = "ИИ", OfficeRole = [role] };
        db.OfficeUser.AddRange(
            new OfficeUser { Id = 7, Login = "ivanov", Surname = "Иванов", Name = "Иван", Actual = 1, OfficeGroup = [group] },
            new OfficeUser { Id = 8, Login = "fired", Actual = 0, OfficeGroup = [group] },
            new OfficeUser { Id = 9, Login = "other", Actual = 1 });
        db.OfficeAssistantQuotas.Add(new OfficeAssistantQuota { UserId = 7, MonthlyTokenLimit = 3000 });
        db.OfficeAssistantModelAccess.Add(new OfficeAssistantModelAccess { UserId = 7, Models = "deepseek-v4-pro" });
        db.OfficeAssistantUsage.Add(new OfficeAssistantUsage { UserId = 7, Month = new DateTime(2026, 12, 1), TokensUsed = 120 });
        await db.SaveChangesAsync();

        var result = await Controller(db, 1).GetQuotas(default);

        var quotas = Assert.IsType<AssistantController.AssistantQuotasDto>(Assert.IsType<OkObjectResult>(result.Result).Value);
        var row = Assert.Single(quotas.Users);
        Assert.Equal((7, "Иванов Иван", 120L, 3000L, true), (row.UserId, row.FullName, row.Used, row.Limit, row.IsPersonal));
        Assert.Equal(["deepseek-v4-pro"], row.AllowedModels!);
        Assert.Equal([("deepseek-flash", "Быстро, Думать"), ("deepseek-v4-pro", "Глубоко")], quotas.Models.Select(m => (m.Id, m.Modes)));
    }

    [Fact]
    public async Task Someone_elses_chat_and_files_are_not_reachable()
    {
        var db = NewDb();
        var model = new FakeModel();
        model.Chunks.Add(new("Ок", null));
        await Controller(db, 7, model).Send(new(null, "Секрет", null), default);
        var chatId = (await db.OfficeAssistantChats.SingleAsync()).Id;
        var fileId = await UploadAsync(db, 7, "a.txt", Encoding.UTF8.GetBytes("текст"));

        Assert.IsType<NotFoundObjectResult>((await Controller(db, 8).GetChat(chatId, default)).Result);
        Assert.IsType<NotFoundObjectResult>(await Controller(db, 8).DeleteChat(chatId, default));
        Assert.IsType<NotFoundObjectResult>(await Controller(db, 8, model).Send(new(chatId, "Покажи", null), default));
        Assert.IsType<BadRequestObjectResult>(await Controller(db, 8, model).Send(new(null, "Покажи", [fileId]), default));
        Assert.Empty((Assert.IsType<OkObjectResult>((await Controller(db, 8).GetChats(default)).Result).Value as IEnumerable<object>)!);
    }

    [Fact]
    public async Task Provider_failure_is_reported_in_the_stream_and_question_is_kept()
    {
        var db = NewDb();
        var model = new FakeModel { FailWith = "На счёте сервиса ИИ закончились средства." };
        var controller = Controller(db, 7, model);

        await controller.Send(new(null, "Привет", null), default);

        var last = StreamEvents(controller)[^1];
        Assert.Equal(("error", "На счёте сервиса ИИ закончились средства."), (last.GetProperty("type").GetString(), last.GetProperty("message").GetString()));
        Assert.Equal("user", (await db.OfficeAssistantMessages.SingleAsync()).Role);
        Assert.Empty(db.OfficeAssistantUsage);
    }

    [Fact]
    public async Task Deleting_a_chat_does_not_return_spent_tokens()
    {
        var db = NewDb();
        var model = new FakeModel();
        model.Chunks.AddRange([new("Ок", null), new(null, new AssistantTokenUsage(10, 5))]);
        await Controller(db, 7, model).Send(new(null, "Привет", null), default);
        var chatId = (await db.OfficeAssistantChats.SingleAsync()).Id;

        Assert.IsType<NoContentResult>(await Controller(db, 7).DeleteChat(chatId, default));

        Assert.Empty(db.OfficeAssistantMessages);
        Assert.Equal(15, (await db.OfficeAssistantUsage.SingleAsync()).TokensUsed);
    }

    [Fact]
    public async Task Missing_api_key_is_a_clear_error()
    {
        var result = await Controller(NewDb(), 7, settings: new AssistantOptions()).Send(new(null, "Привет", null), default);

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, ErrorStatus(result));
    }

    [Fact]
    public async Task Unsupported_and_unreadable_files_are_rejected_with_a_message()
    {
        var db = NewDb();

        var exe = await Controller(db, 7).UploadAttachment(new FormFile(new MemoryStream([1, 2]), 0, 2, "file", "virus.exe"), default);
        var broken = await Controller(db, 7).UploadAttachment(new FormFile(new MemoryStream([1, 2, 3]), 0, 3, "file", "отчёт.xlsx"), default);

        Assert.IsType<BadRequestObjectResult>(exe.Result);
        Assert.IsType<BadRequestObjectResult>(broken.Result);
        Assert.Empty(db.OfficeAssistantAttachments);
    }

    [Fact]
    public async Task Long_file_is_cut_and_marked_as_truncated()
    {
        var db = NewDb();
        var bytes = Encoding.UTF8.GetBytes(new string('а', 500));
        var file = new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", "long.txt");

        var result = await Controller(db, 7, settings: new AssistantOptions { ApiKey = "k", MaxAttachmentChars = 100 }).UploadAttachment(file, default);

        var dto = Assert.IsType<AssistantController.AssistantAttachmentDto>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal((100, true), (dto.CharCount, dto.Truncated));
    }

    [Fact]
    public void Old_messages_drop_out_first_when_context_is_too_long()
    {
        var history = new List<AssistantHistoryMessage>
        {
            new("user", new string('1', 50), []),
            new("assistant", new string('2', 50), []),
            new("user", new string('3', 50), []),
            new("assistant", new string('4', 50), []),
            new("user", "последний", []),
        };

        // В бюджет влезают последний вопрос и ответ перед ним, но ответ без своего вопроса отбрасывается.
        var messages = AssistantContextBuilder.Build("sys", history, 70);

        Assert.Equal(["system", "user"], messages.Select(m => m.Role));
        Assert.Equal("последний", messages[^1].Content);
    }

    [Fact]
    public void Excel_sheet_is_read_row_by_row_with_numbers_and_dates()
    {
        var bytes = Zip(new()
        {
            ["xl/workbook.xml"] = """<workbook xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="Продажи" sheetId="1" r:id="rId1"/><sheet name="Скрытый" sheetId="2" state="hidden" r:id="rId2"/></sheets></workbook>""",
            ["xl/_rels/workbook.xml.rels"] = """<Relationships><Relationship Id="rId1" Target="worksheets/sheet1.xml"/><Relationship Id="rId2" Target="worksheets/sheet2.xml"/></Relationships>""",
            ["xl/sharedStrings.xml"] = """<sst><si><t>Дата</t></si><si><t>Сумма</t></si><si><t>Точка</t></si></sst>""",
            ["xl/styles.xml"] = """<styleSheet><cellXfs><xf numFmtId="0"/><xf numFmtId="14"/></cellXfs></styleSheet>""",
            ["xl/worksheets/sheet1.xml"] = """<worksheet><sheetData><row r="1"><c r="A1" t="s"><v>0</v></c><c r="B1" t="s"><v>1</v></c><c r="D1" t="s"><v>2</v></c></row><row r="2"><c r="A2" s="1"><v>46000</v></c><c r="B2"><v>1234.5</v></c></row></sheetData></worksheet>""",
            ["xl/worksheets/sheet2.xml"] = """<worksheet><sheetData><row r="1"><c r="A1" t="inlineStr"><is><t>секрет</t></is></c></row></sheetData></worksheet>""",
        });

        var text = AssistantFileText.Extract(bytes, "отчёт.xlsx", 100_000).Text;

        Assert.Equal("Лист: Продажи\n1\tДата\tСумма\t\tТочка\n2\t09.12.2025\t1234.5", text);
    }

    [Fact]
    public void Huge_sheet_stops_at_the_text_limit_and_shows_the_full_range()
    {
        var rows = string.Concat(Enumerable.Range(1, 20_000).Select(i => $"""<row r="{i}"><c r="A{i}"><v>{i}</v></c></row>"""));
        var bytes = Zip(new()
        {
            ["xl/workbook.xml"] = """<workbook xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="Продажи" sheetId="1" r:id="rId1"/></sheets></workbook>""",
            ["xl/_rels/workbook.xml.rels"] = """<Relationships><Relationship Id="rId1" Target="worksheets/sheet1.xml"/></Relationships>""",
            ["xl/worksheets/sheet1.xml"] = $"""<worksheet><dimension ref="A1:A20000"/><sheetData>{rows}</sheetData></worksheet>""",
        });

        var content = AssistantFileText.Extract(bytes, "продажи.xlsx", 500);

        Assert.True(content.Truncated);
        Assert.InRange(content.Text.Length, 490, 500);
        Assert.StartsWith("Лист: Продажи (диапазон A1:A20000)\n1\t1\n2\t2\n", content.Text);
    }

    [Fact]
    public void Assistant_tables_live_in_the_AI_schema()
    {
        // InMemory не знает реляционных имён таблиц; модель на SQL Server строится без подключения к базе.
        using var db = new RKNETDBContext(new DbContextOptionsBuilder<RKNETDBContext>().UseSqlServer("Server=unused").Options);
        var types = new[] { typeof(OfficeAssistantChat), typeof(OfficeAssistantMessage), typeof(OfficeAssistantAttachment), typeof(OfficeAssistantQuota), typeof(OfficeAssistantUsage), typeof(OfficeAssistantModelAccess) };

        var tables = types.Select(type => db.Model.FindEntityType(type)!).Select(entity => $"{entity.GetSchema()}.{entity.GetTableName()}");

        Assert.Equal(["AI.Chats", "AI.Messages", "AI.Attachments", "AI.Quotas", "AI.Usage", "AI.ModelAccess"], tables);
    }

    [Fact]
    public void Word_keeps_paragraphs_and_table_rows()
    {
        var bytes = Zip(new()
        {
            ["word/document.xml"] = """<document><body><p><r><t>Договор</t></r></p><tbl><tr><tc><p><r><t>Товар</t></r></p></tc><tc><p><r><t>Цена</t></r></p></tc></tr><tr><tc><p><r><t>Хлеб</t></r></p></tc><tc><p><r><t>50</t></r></p></tc></tr></tbl><p><r><t>Подпись</t></r></p></body></document>""",
        });

        var text = AssistantFileText.Extract(bytes, "договор.docx", 100_000).Text;

        Assert.Equal("Договор\nТовар\tЦена\nХлеб\t50\n\nПодпись", text);
    }

    [Fact]
    public void Admin_actions_need_the_admin_role_and_the_rest_any_assistant_role()
    {
        var type = typeof(AssistantController);
        Assert.Equal(AssistantRoles.Any, type.GetCustomAttribute<AuthorizeAttribute>()!.Roles);
        foreach (var name in new[] { nameof(AssistantController.GetQuotas), nameof(AssistantController.SetQuota) })
            Assert.Equal(AssistantRoles.Admin, type.GetMethod(name)!.GetCustomAttribute<AuthorizeAttribute>()!.Roles);
    }

    private static byte[] Zip(Dictionary<string, string> entries)
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                using var writer = new StreamWriter(archive.CreateEntry(name).Open(), new UTF8Encoding(false));
                writer.Write(content);
            }
        }
        return buffer.ToArray();
    }
}

public class AssistantModelClientTests
{
    private sealed class FakeProvider(HttpStatusCode status, string body) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpRequestMessage? Request { get; private set; }
        public string? RequestBody { get; private set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request;
            RequestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "text/event-stream") };
        }
    }

    private static OpenAiCompatibleAssistantClient Client(FakeProvider provider) => new(
        provider,
        Options.Create(new AssistantOptions { ApiKey = "sk-test", BaseUrl = "https://api.deepseek.com/", Model = "deepseek-flash" }),
        NullLogger<OpenAiCompatibleAssistantClient>.Instance);

    private static readonly AssistantModelMode FastMode = new("deepseek-flash", "none", 8_000);

    private static async Task<List<AssistantStreamChunk>> ReadAll(
        OpenAiCompatibleAssistantClient client,
        IReadOnlyList<AssistantChatMessage>? messages = null,
        IReadOnlyList<AssistantToolDefinition>? tools = null,
        AssistantModelMode? mode = null)
    {
        var chunks = new List<AssistantStreamChunk>();
        await foreach (var chunk in client.StreamAsync(messages ?? [new("user", "Привет")], tools, mode ?? FastMode, default))
            chunks.Add(chunk);
        return chunks;
    }

    [Fact]
    public async Task Stream_glues_tool_call_pieces_and_sends_tools_and_tool_results()
    {
        var provider = new FakeProvider(HttpStatusCode.OK, """
            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_1","type":"function","function":{"name":"search_knowledge_library","arguments":""}}]}}]}

            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"{\"query\":"}}]}}]}

            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"\"возврат\"}"}}]}}]}

            data: {"choices":[{"delta":{},"finish_reason":"tool_calls"}]}

            data: [DONE]

            """);
        AssistantChatMessage[] history =
        [
            new("user", "Как вернуть брак?"),
            new("assistant", "", [new AssistantToolCall("call_0", "search_knowledge_library", "{}")]),
            new("tool", "{\"found\":0}", ToolCallId: "call_0"),
        ];

        var chunks = await ReadAll(Client(provider), history, AssistantKnowledgeTools.Definitions);

        var call = Assert.Single(Assert.Single(chunks).ToolCalls!);
        Assert.Equal(new AssistantToolCall("call_1", "search_knowledge_library", "{\"query\":\"возврат\"}"), call);
        var body = JsonDocument.Parse(provider.RequestBody!).RootElement;
        Assert.Equal("search_knowledge_library", body.GetProperty("tools")[0].GetProperty("function").GetProperty("name").GetString());
        Assert.Equal("call_0", body.GetProperty("messages")[1].GetProperty("tool_calls")[0].GetProperty("id").GetString());
        Assert.Equal("call_0", body.GetProperty("messages")[2].GetProperty("tool_call_id").GetString());
    }

    [Fact]
    public async Task Stream_yields_text_pieces_and_final_usage()
    {
        var provider = new FakeProvider(HttpStatusCode.OK, """
            : keep-alive

            data: {"choices":[{"delta":{"role":"assistant","content":""}}]}

            data: {"choices":[{"delta":{"content":"Здрав"}}]}

            data: {"choices":[{"delta":{"content":"ствуйте"}}]}

            data: {"choices":[],"usage":{"prompt_tokens":12,"completion_tokens":3,"total_tokens":15}}

            data: [DONE]

            """);

        var chunks = await ReadAll(Client(provider));

        Assert.Equal("Здравствуйте", string.Concat(chunks.Select(c => c.Text)));
        Assert.Equal(15, chunks.Single(c => c.Usage is not null).Usage!.Total);
        Assert.Equal("https://api.deepseek.com/chat/completions", provider.Request!.RequestUri!.ToString());
        Assert.Equal("Bearer sk-test", provider.Request.Headers.Authorization!.ToString());
        var body = JsonDocument.Parse(provider.RequestBody!).RootElement;
        Assert.Equal("deepseek-flash", body.GetProperty("model").GetString());
        // У новых моделей рассуждения включены по умолчанию, поэтому быстрый режим выключает их явно.
        Assert.Equal("disabled", body.GetProperty("thinking").GetProperty("type").GetString());
        Assert.False(body.TryGetProperty("reasoning_effort", out _));
        Assert.False(body.GetProperty("messages")[0].TryGetProperty("reasoning_content", out _));
    }

    [Fact]
    public async Task Thinking_mode_streams_reasoning_apart_and_returns_previous_reasoning_to_the_api()
    {
        var provider = new FakeProvider(HttpStatusCode.OK, """
            data: {"choices":[{"delta":{"reasoning_content":"Сначала "}}]}

            data: {"choices":[{"delta":{"reasoning_content":"посчитаю."}}]}

            data: {"choices":[{"delta":{"content":"Итого 5."}}]}

            data: [DONE]

            """);
        AssistantChatMessage[] history =
        [
            new("user", "Сколько?"),
            new("assistant", "", [new AssistantToolCall("call_0", "orders_get", "{}")], Reasoning: "Нужны заказы."),
            new("tool", "{}", ToolCallId: "call_0"),
            new("assistant", "Старый ответ без рассуждений"),
            new("user", "А теперь?"),
        ];

        var chunks = await ReadAll(Client(provider), history, AssistantKnowledgeTools.Definitions, new("deepseek-v4-pro", "max", 64_000));

        Assert.Equal("Сначала посчитаю.", string.Concat(chunks.Select(c => c.Reasoning)));
        Assert.Equal("Итого 5.", string.Concat(chunks.Select(c => c.Text)));
        var body = JsonDocument.Parse(provider.RequestBody!).RootElement;
        Assert.Equal("deepseek-v4-pro", body.GetProperty("model").GetString());
        Assert.Equal("enabled", body.GetProperty("thinking").GetProperty("type").GetString());
        Assert.Equal("max", body.GetProperty("reasoning_effort").GetString());
        Assert.Equal(64_000, body.GetProperty("max_tokens").GetInt32());
        var messages = body.GetProperty("messages");
        Assert.Equal("Нужны заказы.", messages[1].GetProperty("reasoning_content").GetString());
        // Без reasoning_content у любого прошлого ответа DeepSeek вернёт 400.
        Assert.Equal("", messages[3].GetProperty("reasoning_content").GetString());
        Assert.False(messages[0].TryGetProperty("reasoning_content", out _));
    }

    [Fact]
    public async Task Empty_balance_becomes_a_readable_message()
    {
        var provider = new FakeProvider(HttpStatusCode.PaymentRequired, """{"error":{"message":"Insufficient Balance"}}""");

        var error = await Assert.ThrowsAsync<AssistantProviderException>(() => ReadAll(Client(provider)));

        Assert.Contains("закончились средства", error.Message);
    }
}
