using System.Globalization;

namespace UsageIndicatorForCodex.Core;

public enum IndicatorState
{
    Loading,
    Available,
    Unavailable
}

public enum UnavailableReason
{
    Provider,
    Selection
}

public enum IndicatorTone
{
    Neutral,
    Green,
    Amber,
    Red
}

public enum OverlayLayout
{
    Hidden,
    Compact,
    Narrow,
    Full
}

public enum RateLimitWindowKind
{
    FiveHour,
    Weekly,
    Unknown
}

public enum UsageWindowPreference
{
    Auto,
    FiveHour,
    Weekly
}

public sealed record RateLimitWindow(
    int UsedPercent,
    DateTimeOffset? ResetsAt,
    int? WindowDurationMins = null,
    string? LimitId = null)
{
    public RateLimitWindowKind Kind => WindowDurationMins switch
    {
        300 => RateLimitWindowKind.FiveHour,
        10080 => RateLimitWindowKind.Weekly,
        _ => RateLimitWindowKind.Unknown
    };

    public bool IsSelectable(DateTimeOffset now) =>
        UsedPercent is >= 0 and <= 100
        && ResetsAt is not null
        && ResetsAt.Value > now;
}

public sealed record UsageReading(
    string AccountFingerprint,
    IReadOnlyList<RateLimitWindow> Windows,
    DateTimeOffset? CreditExpiresAt = null);

public sealed record UsageSnapshot(
    string AccountFingerprint,
    int RemainingPercent,
    DateTimeOffset ResetsAt,
    DateTimeOffset? CreditExpiresAt = null,
    RateLimitWindowKind WindowKind = RateLimitWindowKind.Unknown);

public static class IndicatorPresentation
{
    private const double ReservedTitleBarWidth = 480;

    public static UsageSnapshot? SelectSnapshot(
        UsageReading reading,
        UsageWindowPreference preference,
        DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(reading);
        return SelectSnapshot(
            reading.AccountFingerprint,
            reading.Windows,
            preference,
            reading.CreditExpiresAt,
            now);
    }

    public static UsageSnapshot? SelectSnapshot(
        string accountFingerprint,
        IEnumerable<RateLimitWindow> windows,
        UsageWindowPreference preference,
        DateTimeOffset? creditExpiresAt = null,
        DateTimeOffset? now = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountFingerprint);
        ArgumentNullException.ThrowIfNull(windows);

        var candidates = windows.ToList();
        if (candidates.Any(window => window.UsedPercent is < 0 or > 100))
        {
            throw new InvalidOperationException("A rate-limit percentage is outside the supported range.");
        }

        var currentTime = now ?? DateTimeOffset.UtcNow;
        var selectable = candidates.Where(window => window.IsSelectable(currentTime)).ToList();

        RateLimitWindow? selected = preference switch
        {
            UsageWindowPreference.FiveHour => selectable
                .Where(window => window.Kind == RateLimitWindowKind.FiveHour)
                .OrderByDescending(window => window.UsedPercent)
                .ThenBy(window => window.ResetsAt)
                .FirstOrDefault(),
            UsageWindowPreference.Weekly => selectable
                .Where(window => window.Kind == RateLimitWindowKind.Weekly)
                .OrderByDescending(window => window.UsedPercent)
                .ThenBy(window => window.ResetsAt)
                .FirstOrDefault(),
            _ => selectable
                .OrderByDescending(window => window.UsedPercent)
                .ThenBy(window => window.ResetsAt)
                .FirstOrDefault()
        };

        if (selected is null || selected.ResetsAt is null)
        {
            return null;
        }

        return new UsageSnapshot(
            accountFingerprint,
            100 - selected.UsedPercent,
            selected.ResetsAt.Value,
            creditExpiresAt,
            selected.Kind);
    }

    public static UsageSnapshot SelectMostRestrictive(
        string accountFingerprint,
        IEnumerable<RateLimitWindow> windows,
        DateTimeOffset? creditExpiresAt = null)
    {
        return SelectSnapshot(accountFingerprint, windows, UsageWindowPreference.Auto, creditExpiresAt)
            ?? throw new InvalidOperationException("No active rate-limit windows were available.");
    }

    public static IndicatorTone GetTone(int remainingPercent) => remainingPercent switch
    {
        >= 50 => IndicatorTone.Green,
        >= 20 => IndicatorTone.Amber,
        _ => IndicatorTone.Red
    };

    public static string FormatUsageLabel(
        IndicatorState state,
        UsageSnapshot? snapshot,
        OverlayLayout layout,
        UnavailableReason unavailableReason = UnavailableReason.Provider,
        UsageWindowPreference preference = UsageWindowPreference.Auto)
    {
        if (state == IndicatorState.Available && snapshot is not null)
        {
            var prefix = snapshot.WindowKind switch
            {
                RateLimitWindowKind.FiveHour => "5h",
                RateLimitWindowKind.Weekly => "Weekly",
                _ => "Usage"
            };

            return layout == OverlayLayout.Compact
                ? $"{prefix} {snapshot.RemainingPercent}%"
                : $"{prefix} {snapshot.RemainingPercent}% left";
        }

        if (state == IndicatorState.Unavailable)
        {
            if (unavailableReason == UnavailableReason.Selection)
            {
                return preference switch
                {
                    UsageWindowPreference.FiveHour => "5h unavailable",
                    UsageWindowPreference.Weekly => "Weekly unavailable",
                    _ => "Usage unavailable"
                };
            }

            return "Usage unavailable";
        }

        return "Usage \u2014";
    }

    public static string FormatUsageLabel(
        IndicatorState state,
        UsageSnapshot? snapshot,
        OverlayLayout layout,
        UsageWindowPreference preference) =>
        FormatUsageLabel(state, snapshot, layout, UnavailableReason.Provider, preference);

    public static OverlayLayout SelectLayout(double codexWindowWidth)
    {
        var availableWidth = GetAvailableOverlayWidth(codexWindowWidth);
        return availableWidth switch
        {
            >= 430 => OverlayLayout.Full,
            >= 250 => OverlayLayout.Narrow,
            >= 90 => OverlayLayout.Compact,
            _ => OverlayLayout.Hidden
        };
    }

    public static double GetAvailableOverlayWidth(double codexWindowWidth) => Math.Max(0, codexWindowWidth - ReservedTitleBarWidth);

    public static string FormatResetTime(DateTimeOffset resetAt) => FormatResetTime(resetAt, TimeZoneInfo.Local);

    public static string FormatResetTime(DateTimeOffset resetAt, TimeZoneInfo timezone)
    {
        var local = TimeZoneInfo.ConvertTime(resetAt, timezone);
        return local.ToString("d MMMM h:mm tt", CultureInfo.GetCultureInfo("en-US"))
            .Replace("AM", "am", StringComparison.Ordinal)
            .Replace("PM", "pm", StringComparison.Ordinal);
    }
}
