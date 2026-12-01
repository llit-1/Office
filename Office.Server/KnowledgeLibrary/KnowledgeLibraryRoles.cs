using System.Security.Claims;

namespace Office.Server.KnowledgeLibrary;

/// <summary>
/// У каждого раздела библиотеки своя роль: она создаётся вместе с разделом и только она открывает раздел.
/// Код роли строится по Id раздела и не меняется при переименовании.
/// </summary>
public static class KnowledgeLibraryRoles
{
    public const string AdminRole = "KnowledgeLibraryAdmin";
    public const string SectionRolePrefix = "KnowledgeLibrary_";
    public const string PortalSection = "Библиотека знаний";

    /// <summary>Политика входа в библиотеку: админ или роль хотя бы одного раздела.</summary>
    public const string ReaderPolicy = "KnowledgeLibraryReader";

    private const int RoleNameMaxLength = 50;

    public static string CodeFor(Guid sectionId) => SectionRolePrefix + sectionId.ToString("N").ToUpperInvariant();

    public static string NameFor(string sectionTitle)
    {
        var name = $"{PortalSection} - {sectionTitle.Trim()}";
        return name.Length <= RoleNameMaxLength ? name : name[..RoleNameMaxLength].TrimEnd();
    }

    public static string DescriptionFor(string sectionTitle) =>
        $"Доступ к разделу «{sectionTitle.Trim()}» библиотеки знаний";

    public static bool IsReader(ClaimsPrincipal user) =>
        user.IsInRole(AdminRole)
        || user.FindAll(ClaimTypes.Role).Any(x => x.Value.StartsWith(SectionRolePrefix, StringComparison.OrdinalIgnoreCase));
}
