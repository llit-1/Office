namespace Office.Server.Assistant;

/// <summary>Лимит месячный, и месяц считается по Москве: так его видит пользователь.</summary>
public static class AssistantClock
{
    private static readonly TimeZoneInfo Moscow = ResolveMoscow();

    public static DateTime MonthStart(DateTime utcNow)
    {
        var moscow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc), Moscow);
        return new DateTime(moscow.Year, moscow.Month, 1, 0, 0, 0, DateTimeKind.Unspecified);
    }

    private static TimeZoneInfo ResolveMoscow()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Russian Standard Time");
        }
        catch (TimeZoneNotFoundException)
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Europe/Moscow");
        }
    }
}
