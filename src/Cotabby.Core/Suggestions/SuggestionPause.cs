namespace Cotabby.Core.Suggestions;

/// <summary>A tray pause choice. The calendar math lives here so the menu only expresses intent.</summary>
public enum PauseDuration
{
    FifteenMinutes,
    ThirtyMinutes,
    OneHour,
    UntilTomorrow,
    Indefinitely,
}

/// <summary>
/// A temporary disable with an optional end. This stays separate from the global
/// enabled preference, which is the normal configuration the user chose.
/// </summary>
/// <param name="Until">When the pause ends, or null when it lasts until the user resumes.</param>
public sealed record PauseState(DateTimeOffset? Until)
{
    public static PauseState For(PauseDuration duration, DateTimeOffset now) => duration switch
    {
        PauseDuration.FifteenMinutes => new(now.AddMinutes(15)),
        PauseDuration.ThirtyMinutes => new(now.AddMinutes(30)),
        PauseDuration.OneHour => new(now.AddHours(1)),
        PauseDuration.UntilTomorrow => new(StartOfTomorrow(now)),
        _ => new((DateTimeOffset?)null),
    };

    public static string MenuLabel(PauseDuration duration) => duration switch
    {
        PauseDuration.FifteenMinutes => "15分間一時停止",
        PauseDuration.ThirtyMinutes => "30分間一時停止",
        PauseDuration.OneHour => "1時間一時停止",
        PauseDuration.UntilTomorrow => "明日まで一時停止",
        _ => "再開するまで一時停止",
    };

    public bool IsActive(DateTimeOffset now) => Until is null || Until > now;

    public string? StatusText(DateTimeOffset now)
    {
        if (!IsActive(now)) return null;
        if (Until is not { } until) return "再開するまで一時停止中";
        if (until == StartOfTomorrow(now)) return "明日まで一時停止中";
        var local = until.ToLocalTime();
        return local.Date == now.ToLocalTime().Date
            ? $"{local:t}まで一時停止中"
            : $"{local:M'月'd'日'} {local:t}まで一時停止中";
    }

    private static DateTimeOffset StartOfTomorrow(DateTimeOffset now)
    {
        var midnight = now.ToLocalTime().Date.AddDays(1);
        return new DateTimeOffset(midnight, TimeZoneInfo.Local.GetUtcOffset(midnight));
    }
}
