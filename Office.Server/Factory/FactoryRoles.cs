namespace Office.Server.Factory;

public static class FactoryRoles
{
    /// <summary>Весь раздел «Сотрудники завода».</summary>
    public const string Full = "FactoryPerson";

    /// <summary>Только сотрудники и структура, без справочников и СКУД.</summary>
    public const string Staff = "FactoryPersonStaff";

    /// <summary>Роли, которым доступны сотрудники и структура.</summary>
    public const string Any = Full + "," + Staff;
}
