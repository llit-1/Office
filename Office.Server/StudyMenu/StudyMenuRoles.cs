namespace Office.Server.StudyMenu;

/// <summary>
/// Учебное меню читают все, в том числе без входа: ссылка висит QR-кодом на точках.
/// Роль нужна только редактору.
/// </summary>
public static class StudyMenuRoles
{
    public const string Editor = "StudyMenuEditor";
    public const string PortalSection = "Учебное меню";
}
