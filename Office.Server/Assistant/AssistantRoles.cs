namespace Office.Server.Assistant;

/// <summary>
/// Пользователь и администратор ассистента. Администратор тоже пишет в чат, поэтому роли
/// взаимоисключающие: это два уровня одного доступа, а не два разных права.
/// </summary>
public static class AssistantRoles
{
    public const string User = "Assistant";
    public const string Admin = "AssistantAdmin";
    public const string Any = User + "," + Admin;
    public const string PortalSection = "ИИ-ассистент";
    public const string ExclusiveKey = "assistant";
}
