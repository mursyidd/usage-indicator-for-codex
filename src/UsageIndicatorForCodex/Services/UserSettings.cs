using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using UsageIndicatorForCodex.Core;

namespace UsageIndicatorForCodex.Services;

public sealed record UserSettings(
    bool Enabled,
    double HorizontalOffset,
    double VerticalOffset,
    bool CreditExpiryEnabled = false,
    UsageWindowPreference UsageWindow = UsageWindowPreference.Auto)
{
    public static UserSettings Default { get; } = new(true, 0, 6);
}

public sealed class UserSettingsStore
{
    internal const double MaximumOffset = 500;
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();
    private readonly string _path;
    private readonly string? _legacyPath;
    private readonly Action? _beforeMigrationCommit;

    public UserSettingsStore() : this(GetDefaultPath(), GetLegacyPath())
    {
    }

    internal UserSettingsStore(string path) : this(path, null)
    {
    }

    internal UserSettingsStore(string path, string? legacyPath, Action? beforeMigrationCommit = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (legacyPath is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(legacyPath);
        }

        _path = path;
        _legacyPath = legacyPath;
        _beforeMigrationCommit = beforeMigrationCommit;
    }

    public UserSettings Load()
    {
        if (File.Exists(_path))
        {
            return LoadPath(_path);
        }

        if (_legacyPath is null || !File.Exists(_legacyPath))
        {
            return UserSettings.Default;
        }

        var legacySettings = LoadValid(_legacyPath);
        if (legacySettings is null)
        {
            return UserSettings.Default;
        }

        return Migrate(legacySettings);
    }

    internal UserSettings Inspect()
    {
        var canonical = LoadStrictIfPresent(_path);
        if (canonical is not null)
        {
            return canonical;
        }

        if (_legacyPath is not null)
        {
            var legacy = LoadStrictIfPresent(_legacyPath);
            if (legacy is not null)
            {
                return legacy;
            }
        }

        return UserSettings.Default;
    }

    // An idempotent command must verify durability without replacing unrelated settings.
    internal void EnsurePersisted(UserSettings settings, Func<UserSettings, bool> matches)
    {
        var canonical = LoadStrictIfPresent(_path);
        if (canonical is not null)
        {
            if (!matches(canonical))
            {
                throw new InvalidOperationException("Persisted settings differ from the active preference.");
            }

            return;
        }

        var legacy = _legacyPath is null ? null : LoadStrictIfPresent(_legacyPath);
        if (legacy is not null && legacy != settings)
        {
            throw new InvalidOperationException("Legacy settings differ from the active settings.");
        }

        var temporaryPath = WriteTemporaryFile(_path, settings);
        try
        {
            // Never replace a canonical file created by another writer after inspection.
            File.Move(temporaryPath, _path, overwrite: false);
        }
        finally
        {
            DeleteTemporaryFile(temporaryPath);
        }
    }

    public void Save(UserSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!IsValid(settings))
        {
            throw new ArgumentOutOfRangeException(nameof(settings), $"Offsets must be finite values from {-MaximumOffset} through {MaximumOffset}.");
        }

        var temporaryPath = WriteTemporaryFile(_path, settings);
        try
        {
            File.Move(temporaryPath, _path, overwrite: true);
        }
        finally
        {
            DeleteTemporaryFile(temporaryPath);
        }
    }

    internal static string GetDefaultPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UsageIndicatorForCodex", "settings.json");

    internal static string GetLegacyPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexUsageIndicator", "settings.json");

    public static string FormatUsageWindowPreference(UsageWindowPreference preference) => preference switch
    {
        UsageWindowPreference.FiveHour => "five-hour",
        UsageWindowPreference.Weekly => "weekly",
        _ => "auto"
    };

    public static bool TryParseUsageWindowPreference(string? value, out UsageWindowPreference preference)
    {
        if (string.Equals(value, "auto", StringComparison.OrdinalIgnoreCase))
        {
            preference = UsageWindowPreference.Auto;
            return true;
        }

        if (string.Equals(value, "five-hour", StringComparison.OrdinalIgnoreCase))
        {
            preference = UsageWindowPreference.FiveHour;
            return true;
        }

        if (string.Equals(value, "weekly", StringComparison.OrdinalIgnoreCase))
        {
            preference = UsageWindowPreference.Weekly;
            return true;
        }

        preference = UsageWindowPreference.Auto;
        return false;
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions { WriteIndented = true };
        options.Converters.Add(new UsageWindowPreferenceJsonConverter());
        return options;
    }

    private UserSettings Migrate(UserSettings settings)
    {
        string? temporaryPath = null;
        try
        {
            temporaryPath = WriteTemporaryFile(_path, settings);
            _beforeMigrationCommit?.Invoke();
            File.Move(temporaryPath, _path, overwrite: false);
            temporaryPath = null;
            return settings;
        }
        catch (IOException)
        {
            return File.Exists(_path) ? LoadPath(_path) : UserSettings.Default;
        }
        catch (UnauthorizedAccessException)
        {
            return UserSettings.Default;
        }
        finally
        {
            if (temporaryPath is not null)
            {
                DeleteTemporaryFile(temporaryPath);
            }
        }
    }

    private static UserSettings LoadPath(string path) => LoadValid(path) ?? UserSettings.Default;

    private static UserSettings? LoadStrictIfPresent(string path)
    {
        try
        {
            return LoadStrict(path);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static UserSettings LoadStrict(string path)
    {
        try
        {
            var settings = Deserialize(File.ReadAllText(path));
            return settings is not null && IsValid(settings)
                ? settings
                : throw new InvalidDataException($"Settings are malformed: {path}");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"Settings are malformed: {path}", exception);
        }
    }

    private static UserSettings? LoadValid(string path)
    {
        try
        {
            var settings = Deserialize(File.ReadAllText(path));
            return settings is not null && IsValid(settings) ? settings : null;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string WriteTemporaryFile(string destinationPath, UserSettings settings)
    {
        var directory = Path.GetDirectoryName(destinationPath)
            ?? throw new InvalidOperationException("The settings path has no parent directory.");
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(
            directory,
            $".{Path.GetFileName(destinationPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(settings, JsonOptions));
            using var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
            return temporaryPath;
        }
        catch
        {
            DeleteTemporaryFile(temporaryPath);
            throw;
        }
    }

    private static void DeleteTemporaryFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static UserSettings? Deserialize(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty(nameof(UserSettings.Enabled), out var enabled)
            || enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !root.TryGetProperty(nameof(UserSettings.HorizontalOffset), out var horizontalOffset)
            || horizontalOffset.ValueKind != JsonValueKind.Number
            || !horizontalOffset.TryGetDouble(out var horizontal)
            || !root.TryGetProperty(nameof(UserSettings.VerticalOffset), out var verticalOffset)
            || verticalOffset.ValueKind != JsonValueKind.Number
            || !verticalOffset.TryGetDouble(out var vertical))
        {
            return null;
        }

        var creditExpiryEnabled = false;
        if (root.TryGetProperty(nameof(UserSettings.CreditExpiryEnabled), out var creditExpiry))
        {
            if (creditExpiry.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return null;
            }

            creditExpiryEnabled = creditExpiry.GetBoolean();
        }

        var usageWindow = UsageWindowPreference.Auto;
        if (root.TryGetProperty(nameof(UserSettings.UsageWindow), out var usageWindowElement))
        {
            if (usageWindowElement.ValueKind != JsonValueKind.String
                || !TryParseUsageWindowPreference(usageWindowElement.GetString(), out usageWindow))
            {
                return null;
            }
        }

        return new UserSettings(enabled.GetBoolean(), horizontal, vertical, creditExpiryEnabled, usageWindow);
    }

    private static bool IsValid(UserSettings settings) =>
        double.IsFinite(settings.HorizontalOffset)
        && double.IsFinite(settings.VerticalOffset)
        && Math.Abs(settings.HorizontalOffset) <= MaximumOffset
        && Math.Abs(settings.VerticalOffset) <= MaximumOffset;

    private sealed class UsageWindowPreferenceJsonConverter : JsonConverter<UsageWindowPreference>
    {
        public override UsageWindowPreference Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String &&
                TryParseUsageWindowPreference(reader.GetString(), out var preference))
            {
                return preference;
            }

            throw new JsonException("Invalid usage window preference value.");
        }

        public override void Write(Utf8JsonWriter writer, UsageWindowPreference value, JsonSerializerOptions options)
        {
            writer.WriteStringValue(FormatUsageWindowPreference(value));
        }
    }
}
