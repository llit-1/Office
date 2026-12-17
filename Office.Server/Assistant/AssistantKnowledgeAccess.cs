using System.Linq.Expressions;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Office.Server.DbContexts.RKNETDB;
using Office.Server.DbContexts.RKNETDB.Models;
using Office.Server.KnowledgeLibrary;

namespace Office.Server.Assistant;

/// <summary>
/// Какие документы библиотеки знаний видит пользователь. Это КОПИЯ правил из KnowledgeLibraryController
/// (GetAccessibleSectionIdsAsync, CanAccess, GetAuthorizedTopLevelPathsAsync, ApplyDocumentAccess):
/// код библиотеки по решению владельца не трогается. Поменялись правила там, их надо повторить здесь.
/// Совпадение проверяет AssistantKnowledgeAccessTests.
/// </summary>
public sealed class AssistantKnowledgeAccess(RKNETDBContext db)
{
    private const string AdminRole = KnowledgeLibraryRoles.AdminRole;
    private const string CommonDocumentsFolder = "Общие документы";
    public static readonly Guid ReferenceDocumentsSectionId = Guid.Parse("3EFDA7C2-591C-4DC8-AA54-302E95CB1DA8");

    /// <summary>Разделы, открытые пользователю: админу библиотеки все, остальным по роли раздела.</summary>
    public async Task<IReadOnlyList<OfficeKnowledgeSection>> GetSectionsAsync(ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        var isAdmin = user.IsInRole(AdminRole);
        var sections = await db.OfficeKnowledgeSections
            .AsNoTracking()
            .Include(x => x.Roles)
                .ThenInclude(x => x.OfficeRole)
            .Where(x => x.IsActive || isAdmin)
            .ToListAsync(cancellationToken);
        return sections.Where(x => CanAccess(user, x)).ToList();
    }

    /// <summary>Документы раздела, которые пользователь вправе открыть.</summary>
    public async Task<IQueryable<OfficeKnowledgeDocument>> DocumentsAsync(
        ClaimsPrincipal user,
        int userId,
        Guid sectionId,
        CancellationToken cancellationToken)
    {
        var authorizedTopLevelPaths = await GetAuthorizedTopLevelPathsAsync(user, userId, sectionId, cancellationToken);
        return ApplyDocumentAccess(
            db.OfficeKnowledgeDocuments.AsNoTracking().Where(x => x.SectionId == sectionId),
            authorizedTopLevelPaths);
    }

    private static bool CanAccess(ClaimsPrincipal user, OfficeKnowledgeSection section)
    {
        if (user.IsInRole(AdminRole))
            return true;

        var roles = user.FindAll(ClaimTypes.Role).Select(x => x.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return section.Roles.Any(x => roles.Contains(x.OfficeRole.Role));
    }

    private async Task<HashSet<string>?> GetAuthorizedTopLevelPathsAsync(
        ClaimsPrincipal user,
        int userId,
        Guid sectionId,
        CancellationToken cancellationToken)
    {
        if (sectionId != ReferenceDocumentsSectionId || user.IsInRole(AdminRole))
            return null;

        var allowedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            NormalizeAccessName(CommonDocumentsFolder)
        };

        var userAccess = await db.OfficeUser
            .AsNoTracking()
            .Where(x => x.Id == userId)
            .Select(x => new { x.DefaultLocations })
            .FirstOrDefaultAsync(cancellationToken);

        if (userAccess is not null)
        {
            // Юрлицо берётся из реквизитов, действующих сегодня; учитываются только работающие локации.
            var today = DateTime.Today;
            var currentRequisites = db.OfficeLocationRequisites
                .AsNoTracking()
                .Where(x => x.EntityGuid != null
                    && x.Begin <= today
                    && (x.End == null || x.End > today)
                    && db.LocationVersions.Any(v => v.LocationGuid == x.LocationGuid && v.Actual == 1 && v.VersionEndDate == null));

            if (userAccess.DefaultLocations != 1)
            {
                var linkedLocationIds = db.OfficeUser
                    .AsNoTracking()
                    .Where(x => x.Id == userId)
                    .SelectMany(x => x.Locations.Select(location => location.Guid));
                currentRequisites = currentRequisites.Where(x => linkedLocationIds.Contains(x.LocationGuid));
            }

            var entityNames = await currentRequisites
                .Where(x => x.Entity != null)
                .Select(x => x.Entity!.Name)
                .Distinct()
                .ToListAsync(cancellationToken);

            foreach (var entityName in entityNames)
            {
                var normalizedName = NormalizeAccessName(entityName);
                if (!string.IsNullOrEmpty(normalizedName))
                    allowedNames.Add(normalizedName);
            }
        }

        var topLevelFolders = await db.OfficeKnowledgeDocuments
            .AsNoTracking()
            .Where(x => x.SectionId == sectionId && x.IsDirectory && !x.RelativePath.Contains("/"))
            .Select(x => new { x.Name, x.RelativePath })
            .ToListAsync(cancellationToken);

        return topLevelFolders
            .Where(x => allowedNames.Contains(NormalizeAccessName(x.Name)))
            .Select(x => x.RelativePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static IQueryable<OfficeKnowledgeDocument> ApplyDocumentAccess(
        IQueryable<OfficeKnowledgeDocument> documents,
        HashSet<string>? authorizedTopLevelPaths)
    {
        if (authorizedTopLevelPaths is null)
            return documents;
        if (authorizedTopLevelPaths.Count == 0)
            return documents.Where(_ => false);

        var document = Expression.Parameter(typeof(OfficeKnowledgeDocument), "document");
        var relativePath = Expression.Property(document, nameof(OfficeKnowledgeDocument.RelativePath));
        var startsWith = typeof(string).GetMethod(nameof(string.StartsWith), [typeof(string)])!;
        Expression? accessExpression = null;

        foreach (var topLevelPath in authorizedTopLevelPaths)
        {
            var exactMatch = Expression.Equal(relativePath, Expression.Constant(topLevelPath));
            var childMatch = Expression.Call(relativePath, startsWith, Expression.Constant(topLevelPath + "/"));
            var pathMatch = Expression.OrElse(exactMatch, childMatch);
            accessExpression = accessExpression is null ? pathMatch : Expression.OrElse(accessExpression, pathMatch);
        }

        var predicate = Expression.Lambda<Func<OfficeKnowledgeDocument, bool>>(accessExpression!, document);
        return documents.Where(predicate);
    }

    // Сначала приводим к имени папки, как её создаёт флаг «Папка на диске» у организации (без кавычек и прочих
    // недопустимых символов), иначе юрлицо ООО "Верона" не совпадёт со своей папкой «ООО Верона».
    private static string NormalizeAccessName(string? value) =>
        Office.Server.Locations.EntityFolderService.FolderName(value)?.Replace(".", string.Empty, StringComparison.Ordinal).Trim() ?? string.Empty;
}
