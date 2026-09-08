using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace UsageIndicatorForCodex.Core;

public static class AppServerResponses
{
    public static string CreateAccountFingerprint(JsonElement accountReadResult)
    {
        if (!accountReadResult.TryGetProperty("account", out var account) || account.ValueKind != JsonValueKind.Object ||
            !account.TryGetProperty("type", out var type) || !string.Equals(type.GetString(), "chatgpt", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The active Codex account cannot be verified as a ChatGPT account.");
        }

        var email = account.TryGetProperty("email", out var emailElement) ? emailElement.GetString() : null;
        if (string.IsNullOrWhiteSpace(email))
        {
            throw new InvalidOperationException("The active Codex account has no verifiable account identity.");
        }

        var plan = account.TryGetProperty("planType", out var planElement) ? planElement.GetString() : null;
        var identity = $"chatgpt\n{email.Trim().ToLowerInvariant()}\n{plan ?? "unknown"}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..16];
    }

    public static IReadOnlyList<RateLimitWindow> ExtractRateLimitWindows(JsonElement rateLimitReadResult)
    {
        var bucket = SelectRateLimitBucket(rateLimitReadResult);
        var windows = new List<RateLimitWindow>();
        AddWindow(bucket, "primary", windows);
        AddWindow(bucket, "secondary", windows);

        if (windows.Count == 0)
        {
            throw new InvalidOperationException("The Codex app-server response contains no usable rate-limit windows.");
        }

        return windows;
    }

    private static JsonElement SelectRateLimitBucket(JsonElement rateLimitReadResult)
    {
        if (rateLimitReadResult.TryGetProperty("rateLimitsByLimitId", out var buckets) && buckets.ValueKind == JsonValueKind.Object)
        {
            // 1. Prefer property named "codex"
            foreach (var property in buckets.EnumerateObject())
            {
                if (string.Equals(property.Name, "codex", StringComparison.OrdinalIgnoreCase) &&
                    property.Value.ValueKind == JsonValueKind.Object &&
                    (!property.Value.TryGetProperty("limitId", out var keyedLimitId) ||
                     (keyedLimitId.ValueKind == JsonValueKind.String &&
                      string.Equals(keyedLimitId.GetString(), "codex", StringComparison.OrdinalIgnoreCase))))
                {
                    return property.Value;
                }
            }

            // 2. Check for bucket where limitId property is "codex"
            foreach (var property in buckets.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.Object &&
                    property.Value.TryGetProperty("limitId", out var idElem) &&
                    idElem.ValueKind == JsonValueKind.String &&
                    string.Equals(idElem.GetString(), "codex", StringComparison.OrdinalIgnoreCase))
                {
                    return property.Value;
                }
            }

            // 3. Match limitId indicated by top-level rateLimits only if it identifies the Codex family
            if (rateLimitReadResult.TryGetProperty("rateLimits", out var topLimits) &&
                topLimits.ValueKind == JsonValueKind.Object &&
                topLimits.TryGetProperty("limitId", out var topLimitId) &&
                topLimitId.ValueKind == JsonValueKind.String &&
                string.Equals(topLimitId.GetString(), "codex", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var property in buckets.EnumerateObject())
                {
                    if (string.Equals(property.Name, "codex", StringComparison.OrdinalIgnoreCase) &&
                        property.Value.ValueKind == JsonValueKind.Object &&
                        (!property.Value.TryGetProperty("limitId", out var keyedLimitId) ||
                         (keyedLimitId.ValueKind == JsonValueKind.String &&
                          string.Equals(keyedLimitId.GetString(), "codex", StringComparison.OrdinalIgnoreCase))))
                    {
                        return property.Value;
                    }

                    if (property.Value.ValueKind == JsonValueKind.Object &&
                        property.Value.TryGetProperty("limitId", out var bucketLimitId) &&
                        bucketLimitId.ValueKind == JsonValueKind.String &&
                        string.Equals(bucketLimitId.GetString(), "codex", StringComparison.OrdinalIgnoreCase))
                    {
                        return property.Value;
                    }
                }
            }
        }

        // 4. Fallback to top-level rateLimits if it is a usable Codex rate limit object
        if (rateLimitReadResult.TryGetProperty("rateLimits", out var fallbackSnapshot) &&
            fallbackSnapshot.ValueKind == JsonValueKind.Object &&
            IsUsableCodexRateLimitObject(fallbackSnapshot))
        {
            return fallbackSnapshot;
        }

        // 5 & 6. Do not select an unrelated single by-limit bucket. Fail safely.
        throw new InvalidOperationException("The Codex app-server response contains no usable rate-limit windows.");
    }

    private static bool IsUsableCodexRateLimitObject(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (element.TryGetProperty("limitId", out var limitIdElement))
        {
            if (limitIdElement.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var limitId = limitIdElement.GetString();
            if (!string.Equals(limitId, "codex", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return (element.TryGetProperty("primary", out var primary) && primary.ValueKind == JsonValueKind.Object)
            || (element.TryGetProperty("secondary", out var secondary) && secondary.ValueKind == JsonValueKind.Object);
    }

    internal static DateTimeOffset? ExtractEarliestResetCreditExpiry(
        JsonElement rateLimitReadResult,
        DateTimeOffset now)
    {
        if (!rateLimitReadResult.TryGetProperty("rateLimitResetCredits", out var resetCredits) ||
            resetCredits.ValueKind != JsonValueKind.Object ||
            !resetCredits.TryGetProperty("availableCount", out var availableCount) ||
            availableCount.ValueKind != JsonValueKind.Number ||
            !availableCount.TryGetInt32(out var count) ||
            count <= 0 ||
            !resetCredits.TryGetProperty("credits", out var credits) ||
            credits.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        DateTimeOffset? earliest = null;
        foreach (var row in credits.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object ||
                !row.TryGetProperty("status", out var status) ||
                status.ValueKind != JsonValueKind.String ||
                !string.Equals(status.GetString(), "available", StringComparison.Ordinal) ||
                !row.TryGetProperty("expiresAt", out var expiresAt) ||
                expiresAt.ValueKind != JsonValueKind.Number ||
                !expiresAt.TryGetInt64(out var unixSeconds))
            {
                continue;
            }

            DateTimeOffset candidate;
            try
            {
                candidate = DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
            }
            catch (ArgumentOutOfRangeException)
            {
                continue;
            }

            if (candidate <= now)
            {
                continue;
            }

            if (earliest is null || candidate < earliest)
            {
                earliest = candidate;
            }
        }

        return earliest;
    }

    private static void AddWindow(JsonElement snapshot, string propertyName, ICollection<RateLimitWindow> windows)
    {
        if (!snapshot.TryGetProperty(propertyName, out var window))
        {
            return;
        }

        if (window.ValueKind == JsonValueKind.Null)
        {
            return;
        }

        if (window.ValueKind != JsonValueKind.Object ||
            !window.TryGetProperty("usedPercent", out var usedPercent) || usedPercent.ValueKind != JsonValueKind.Number)
        {
            throw new InvalidOperationException($"The Codex app-server {propertyName} rate-limit window is malformed.");
        }

        var percent = usedPercent.GetInt32();
        if (percent is < 0 or > 100)
        {
            throw new InvalidOperationException($"The Codex app-server {propertyName} rate-limit percentage is outside the supported range.");
        }

        DateTimeOffset? resetTime = null;
        if (window.TryGetProperty("resetsAt", out var resetsAt))
        {
            if (resetsAt.ValueKind == JsonValueKind.Number)
            {
                resetTime = DateTimeOffset.FromUnixTimeSeconds(resetsAt.GetInt64());
            }
            else if (resetsAt.ValueKind != JsonValueKind.Null)
            {
                throw new InvalidOperationException($"The Codex app-server {propertyName} rate-limit window is malformed.");
            }
        }

        int? durationMins = null;
        if (window.TryGetProperty("windowDurationMins", out var durationElement))
        {
            if (durationElement.ValueKind == JsonValueKind.Number)
            {
                durationMins = durationElement.GetInt32();
            }
            else if (durationElement.ValueKind != JsonValueKind.Null)
            {
                throw new InvalidOperationException($"The Codex app-server {propertyName} rate-limit window is malformed.");
            }
        }

        string? limitId = null;
        if (snapshot.TryGetProperty("limitId", out var limitIdElement) && limitIdElement.ValueKind == JsonValueKind.String)
        {
            limitId = limitIdElement.GetString();
        }

        windows.Add(new RateLimitWindow(percent, resetTime, durationMins, limitId));
    }
}
