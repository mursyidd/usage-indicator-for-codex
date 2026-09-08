using UsageIndicatorForCodex.Core;
using UsageIndicatorForCodex.Services;

namespace UsageIndicatorForCodex;

internal sealed record ApplicationStatusSnapshot(
    bool IsRunning,
    bool IsIndicatorEnabled,
    bool IsCreditExpiryEnabled,
    StartupTaskState StartupState,
    UsageWindowPreference UsageWindow = UsageWindowPreference.Auto)
{
    internal int ExitCode => 0;

    internal string Format() => string.Join(
        Environment.NewLine,
        $"running: {FormatBoolean(IsRunning)}",
        $"indicator-enabled: {FormatBoolean(IsIndicatorEnabled)}",
        $"usage-window: {UserSettingsStore.FormatUsageWindowPreference(UsageWindow)}",
        $"credit-expiry: {(IsCreditExpiryEnabled ? "enabled" : "disabled")}",
        $"startup: {StartupState.ToString().ToLowerInvariant()}");

    private static string FormatBoolean(bool value) => value ? "true" : "false";
}
