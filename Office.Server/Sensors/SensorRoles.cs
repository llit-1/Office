namespace Office.Server.Sensors;

public static class SensorRoles
{
    /// <summary>Полный доступ: все датчики, правила, чаты.</summary>
    public const string Full = "Sensors";

    /// <summary>Датчики и правила из своих чатов, только просмотр.</summary>
    public const string View = "SensorsView";

    /// <summary>Датчики и правила из своих чатов с правкой.</summary>
    public const string Edit = "SensorsEdit";

    /// <summary>Графики всех датчиков без настроек.</summary>
    public const string ViewAll = "SensorsViewAll";

    /// <summary>Роли, которым доступны правила датчиков.</summary>
    public const string RuleReaders = Full + "," + View + "," + Edit;

    /// <summary>Все роли раздела.</summary>
    public const string Any = RuleReaders + "," + ViewAll;
}
