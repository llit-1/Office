using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Office.Server.Assistant;
using Office.Server.Controllers;
using Office.Server.DbContexts.RKNETDB;
using Office.Server.DbContexts.RKNETDB.Models;
using Office.Server.KnowledgeLibrary;
using Xunit;

namespace Office.Server.Tests;

/// <summary>
/// Библиотека знаний в чате: модель ищет и читает только то, что пользователь открыл бы в самой библиотеке,
/// а копия правил доступа в ассистенте совпадает с правилами KnowledgeLibraryController.
/// </summary>
public class AssistantKnowledgeTests
{
    private const int UserId = 7;
    private static readonly Guid ReferenceId = AssistantKnowledgeAccess.ReferenceDocumentsSectionId;
    private static readonly Guid HrId = Guid.NewGuid();
    private static readonly Guid ClosedId = Guid.NewGuid();
    private static readonly Guid CommonDocId = Guid.NewGuid();
    private static readonly Guid ForeignEntityDocId = Guid.NewGuid();
    private static readonly Guid HrDocId = Guid.NewGuid();
    private static readonly Guid ClosedDocId = Guid.NewGuid();

    private static readonly string ReferenceRole = KnowledgeLibraryRoles.CodeFor(ReferenceId);
    private static readonly string HrRole = KnowledgeLibraryRoles.CodeFor(HrId);

    private sealed class LibraryController(RKNETDBContext db)
        : KnowledgeLibraryController(db, new KnowledgeLibraryIndexQueue(), new KnowledgeLibraryFileTickets(), NullLogger<KnowledgeLibraryController>.Instance);

    /// <summary>
    /// Справочные документы с папкой «Общие документы» и папкой чужого юрлица, раздел кадров
    /// и закрытый раздел, на который у пользователя нет роли. Во всех есть документ про возврат.
    /// </summary>
    private static RKNETDBContext Library()
    {
        var db = AssistantTests.NewDb();
        db.OfficeUser.Add(new OfficeUser { Id = UserId, Login = "ivanov", Actual = 1, DefaultLocations = 0 });

        OfficeKnowledgeSection Section(Guid id, string title) => new()
        {
            Id = id,
            Title = title,
            RootPath = @"\\files\" + id,
            IsActive = true,
            Roles = [new OfficeKnowledgeSectionRole { OfficeRole = new OfficeRole { Name = title, Role = KnowledgeLibraryRoles.CodeFor(id) } }],
        };
        db.OfficeKnowledgeSections.AddRange(Section(ReferenceId, "Справочные документы"), Section(HrId, "Кадры"), Section(ClosedId, "Финансы"));

        OfficeKnowledgeDocument Document(Guid sectionId, string path, string? content, Guid? id = null) => new()
        {
            Id = id ?? Guid.NewGuid(),
            SectionId = sectionId,
            RelativePath = path,
            Name = path.Contains('/') ? path[(path.LastIndexOf('/') + 1)..] : path,
            Extension = content is null ? "" : ".docx",
            IsDirectory = content is null,
            Content = content,
        };
        db.OfficeKnowledgeDocuments.AddRange(
            Document(ReferenceId, "Общие документы", null),
            Document(ReferenceId, "ООО Ромашка", null),
            Document(ReferenceId, "Общие документы/Регламент брака.docx", "Порядок: возврат брака поставщику оформляется в течение 3 дней актом.", CommonDocId),
            Document(ReferenceId, "ООО Ромашка/Договор.docx", "возврат брака по договору Ромашки", ForeignEntityDocId),
            Document(HrId, "Отпуск/Отпуска.docx", "возврат из отпуска оформляется приказом", HrDocId),
            Document(ClosedId, "Бюджет.docx", "возврат средств бюджета", ClosedDocId));
        db.SaveChanges();
        return db;
    }

    private static ClaimsPrincipal User(params string[] roles) => new(new ClaimsIdentity(
        roles.Select(role => new Claim(ClaimTypes.Role, role)).Prepend(new Claim(ClaimTypes.NameIdentifier, UserId.ToString())),
        "test"));

    private static async Task<HashSet<Guid>> LibrarySearch(RKNETDBContext db, ClaimsPrincipal user, Guid sectionId, string term)
    {
        var controller = new LibraryController(db)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } },
        };
        var result = (await controller.Search(sectionId, term, CancellationToken.None)).Result;
        if (result is NotFoundResult) return [];
        var found = (KnowledgeSearchResultDto)((OkObjectResult)result!).Value!;
        return found.NameMatches.Concat(found.ContentMatches).Select(x => x.Id).ToHashSet();
    }

    [Theory]
    [InlineData("reader")]
    [InlineData("admin")]
    [InlineData("nobody")]
    public async Task Copied_access_rules_match_the_library(string who)
    {
        await using var db = Library();
        var user = who switch
        {
            "reader" => User(ReferenceRole, HrRole),
            "admin" => User(KnowledgeLibraryRoles.AdminRole),
            _ => User("Assistant"),
        };
        var access = new AssistantKnowledgeAccess(db);
        var assistantSections = (await access.GetSectionsAsync(user, CancellationToken.None)).Select(x => x.Id).ToHashSet();

        foreach (var sectionId in new[] { ReferenceId, HrId, ClosedId })
        {
            var expected = await LibrarySearch(db, user, sectionId, "возврат");
            var actual = assistantSections.Contains(sectionId)
                ? (await access.DocumentsAsync(user, UserId, sectionId, CancellationToken.None))
                    .Where(x => !x.IsDirectory && x.Content!.Contains("возврат"))
                    .Select(x => x.Id)
                    .ToHashSet()
                : [];
            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public async Task Answer_is_a_summary_from_readable_documents_with_sources_added_by_the_server()
    {
        await using var db = Library();
        var model = new AssistantTests.FakeModel();
        model.Rounds.Enqueue([
            new(null, new AssistantTokenUsage(100, 10)),
            new(null, null, [new AssistantToolCall("c1", AssistantKnowledgeTools.SearchTool, """{"query":"возврат брака"}""")]),
        ]);
        model.Rounds.Enqueue([
            new(null, new AssistantTokenUsage(200, 10)),
            new(null, null, [new AssistantToolCall("c2", AssistantKnowledgeTools.ReadTool, $$"""{"document_id":"{{CommonDocId}}"}""")]),
        ]);
        model.Chunks.Add(new("Брак возвращают поставщику актом, срок 3 дня.", null));
        model.Chunks.Add(new(null, new AssistantTokenUsage(300, 20)));
        var controller = AssistantTests.Controller(db, UserId, model, null, "Assistant", ReferenceRole, HrRole);

        await controller.Send(new(null, "Как вернуть брак поставщику?", null), CancellationToken.None);

        var events = AssistantTests.StreamEvents(controller);
        Assert.Contains(events, e => e.GetProperty("type").GetString() == "status"
            && e.GetProperty("text").GetString() == "Ищу в библиотеке знаний: возврат брака");
        var done = events.Single(e => e.GetProperty("type").GetString() == "done");
        Assert.Equal(640, done.GetProperty("tokensUsed").GetInt32());

        var searchResult = model.Requests[1][^1];
        Assert.Equal("tool", searchResult.Role);
        Assert.Equal("c1", searchResult.ToolCallId);
        Assert.Contains(CommonDocId.ToString(), searchResult.Content);
        Assert.Contains(HrDocId.ToString(), searchResult.Content);
        Assert.DoesNotContain(ForeignEntityDocId.ToString(), searchResult.Content);
        Assert.DoesNotContain(ClosedDocId.ToString(), searchResult.Content);
        Assert.Contains("3 дней актом", model.Requests[2][^1].Content);
        Assert.Contains(AssistantKnowledgeTools.Instructions, model.Requests[0][0].Content);

        var answer = await db.OfficeAssistantMessages.SingleAsync(x => x.Role == "assistant");
        Assert.StartsWith("Брак возвращают поставщику актом, срок 3 дня.", answer.Content);
        Assert.EndsWith(
            $"**Источники на портале:**\n- [Регламент брака.docx](/KnowledgeLibrary?section={ReferenceId}&path=%D0%9E%D0%B1%D1%89%D0%B8%D0%B5%20%D0%B4%D0%BE%D0%BA%D1%83%D0%BC%D0%B5%D0%BD%D1%82%D1%8B)",
            answer.Content);
    }

    [Fact]
    public async Task Document_of_another_entity_cannot_be_read_by_id()
    {
        await using var db = Library();
        var tools = new AssistantKnowledgeTools(new AssistantKnowledgeAccess(db), Microsoft.Extensions.Options.Options.Create(AssistantTests.Settings()));
        var context = new AssistantToolContext(User(ReferenceRole), UserId, 100_000);

        var result = await tools.ExecuteAsync(
            new AssistantToolCall("c1", AssistantKnowledgeTools.ReadTool, $$"""{"document_id":"{{ForeignEntityDocId}}"}"""),
            context,
            CancellationToken.None);

        Assert.Equal("Документ не найден или недоступен этому пользователю.", JsonDocument.Parse(result).RootElement.GetProperty("error").GetString());
        Assert.Empty(context.Sources);
    }

    /// <summary>
    /// В справочнике юрлицо пишут с кавычками любого вида, точками и лишними пробелами, а папку создают как «ООО Ромашка».
    /// Пользователь с ТТ этого юрлица должен видеть её и в библиотеке, и в ассистенте.
    /// </summary>
    [Theory]
    [InlineData("ООО \"Ромашка\"")]
    [InlineData("ООО «Ромашка»")]
    [InlineData("О.О.О. „Ромашка“")]
    [InlineData("ООО  'Ромашка'.")]
    [InlineData("ООО\u00A0«Ромашка»")]
    [InlineData("ооо ромашка")]
    public async Task Entity_with_quotes_in_name_opens_its_folder_created_without_quotes(string entityName)
    {
        await using var db = Library();
        var entity = new Entity { Guid = Guid.NewGuid(), Name = entityName };
        var point = new Location { Guid = Guid.NewGuid(), Name = "Ромашка, Невский 1", Actual = 1 };
        db.Entity.Add(entity);
        db.Locations.Add(point);
        db.LocationVersions.Add(new LocationVersion { Guid = Guid.NewGuid(), LocationGuid = point.Guid, Name = point.Name, Actual = 1 });
        db.OfficeLocationRequisites.Add(new OfficeLocationRequisite { LocationGuid = point.Guid, EntityGuid = entity.Guid, Begin = DateTime.Today.AddYears(-1) });
        var reader = db.OfficeUser.Find(UserId)!;
        (reader.Locations ??= []).Add(point);
        db.SaveChanges();
        var user = User(ReferenceRole);

        Assert.Contains(ForeignEntityDocId, await LibrarySearch(db, user, ReferenceId, "Ромашки"));
        var assistantDocuments = await new AssistantKnowledgeAccess(db).DocumentsAsync(user, UserId, ReferenceId, CancellationToken.None);
        Assert.Contains(assistantDocuments, x => x.Id == ForeignEntityDocId);
    }

    [Fact]
    public async Task Without_library_access_the_model_gets_no_tools()
    {
        await using var db = Library();
        var model = new AssistantTests.FakeModel();
        model.Chunks.Add(new("Привет", null));

        await AssistantTests.Controller(db, UserId, model, null, "Assistant").Send(new(null, "Привет", null), CancellationToken.None);

        Assert.DoesNotContain(Assert.Single(model.Tools)!, x => x.Name.StartsWith("search_knowledge") || x.Name.StartsWith("read_knowledge"));
        Assert.DoesNotContain(AssistantKnowledgeTools.Instructions, model.Requests[0][0].Content);
    }

    [Fact]
    public async Task After_the_round_limit_the_model_must_answer_without_tools()
    {
        await using var db = Library();
        var model = new AssistantTests.FakeModel();
        var settings = AssistantTests.Settings();
        settings.MaxToolRounds = 1;
        model.Rounds.Enqueue([new(null, null, [new AssistantToolCall("c1", AssistantKnowledgeTools.SearchTool, """{"query":"возврат"}""")])]);
        model.Chunks.Add(new("Ответ по найденному", null));

        await AssistantTests.Controller(db, UserId, model, settings, "Assistant", HrRole).Send(new(null, "Возврат?", null), CancellationToken.None);

        Assert.Equal(2, model.Tools.Count);
        Assert.NotNull(model.Tools[0]);
        Assert.Null(model.Tools[1]);
        Assert.Equal("Ответ по найденному", (await db.OfficeAssistantMessages.SingleAsync(x => x.Role == "assistant")).Content);
    }

    [Theory]
    [InlineData("возврат брака поставщику", new[] { "возвр", "брака", "поставщи" })]
    [InlineData("Что в регламенте?", new[] { "что", "регламен" })]
    [InlineData("в на по", new string[0])]
    public void Search_words_drop_short_ones_and_cut_long_ones_to_a_stem(string query, string[] expected)
    {
        Assert.Equal(expected, AssistantKnowledgeTools.SearchWords(query));
    }
}
