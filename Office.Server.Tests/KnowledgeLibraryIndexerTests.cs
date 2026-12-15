using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Office.Server.DbContexts.RKNETDB;
using Office.Server.DbContexts.RKNETDB.Models;
using Office.Server.KnowledgeLibrary;
using Xunit;

namespace Office.Server.Tests;

/// <summary>Вместе с документом каскадом уходят избранное и история, поэтому сбой чтения папки не равен удалению.</summary>
public sealed class KnowledgeLibraryIndexerTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("office-kb-").FullName;
    private readonly Guid _sectionId = Guid.NewGuid();
    private readonly RKNETDBContext _db = new(new DbContextOptionsBuilder<RKNETDBContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    public KnowledgeLibraryIndexerTests()
    {
        _db.OfficeKnowledgeSections.Add(new OfficeKnowledgeSection { Id = _sectionId, Title = "Раздел", RootPath = _root, IsActive = true });
        _db.SaveChanges();
        Write("Общая/Закрытая/a.txt");
        Write("Открытая/b.txt");
        Write("Открытая/c.txt");
    }

    private void Write(string relativePath)
    {
        var path = Path.Combine(_root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "текст");
    }

    private async Task<(List<string> Paths, string Status)> IndexAsync()
    {
        await new KnowledgeLibraryIndexer(_db, NullLogger<KnowledgeLibraryIndexer>.Instance)
            .IndexSectionAsync(_sectionId, CancellationToken.None);
        _db.ChangeTracker.Clear();
        return (
            await _db.OfficeKnowledgeDocuments.Select(x => x.RelativePath).ToListAsync(),
            (await _db.OfficeKnowledgeSections.AsNoTracking().SingleAsync()).IndexStatus);
    }

    /// <summary>Запрет на чтение списка файлов текущему пользователю, как «отказано в доступе» от сетевой папки.</summary>
    private static void SetClosed(string path, bool closed)
    {
        var directory = new DirectoryInfo(path);
        var security = directory.GetAccessControl();
        var rule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory, AccessControlType.Deny);
        if (closed) security.AddAccessRule(rule);
        else security.RemoveAccessRule(rule);
        directory.SetAccessControl(security);
    }

    [Fact]
    public async Task UnreadableFolderKeepsItsDocumentsWhileDeletedFilesGoAway()
    {
        await IndexAsync();
        File.Delete(Path.Combine(_root, "Открытая/c.txt"));
        var closed = Path.Combine(_root, "Общая", "Закрытая");

        SetClosed(closed, true);
        try
        {
            var (paths, status) = await IndexAsync();

            Assert.Equal("ReadyWithErrors", status);
            Assert.Equal(
                new[] { "Общая", "Общая/Закрытая", "Общая/Закрытая/a.txt", "Открытая", "Открытая/b.txt" }.Order(),
                paths.Order());
        }
        finally
        {
            SetClosed(closed, false);
        }
    }

    [Fact]
    public async Task UnreadableRootRemovesNothing()
    {
        var before = (await IndexAsync()).Paths;

        SetClosed(_root, true);
        try
        {
            Assert.Equal(before.Order(), (await IndexAsync()).Paths.Order());
        }
        finally
        {
            SetClosed(_root, false);
        }
    }

    public void Dispose()
    {
        _db.Dispose();
        Directory.Delete(_root, recursive: true);
    }
}
