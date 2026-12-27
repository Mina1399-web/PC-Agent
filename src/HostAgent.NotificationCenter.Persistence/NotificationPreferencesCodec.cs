using System.Text.Json;
using HostAgent.NotificationCenter.Models;
using HostAgent.NotificationCenter.Simulation;

namespace HostAgent.NotificationCenter.Persistence;

public static class NotificationPreferencesCodec
{
    public const int SupportedVersion = 1;
    public const int MaxEncodedBytes = 2048;

    public static NotificationPreferencesEncodeResult Serialize(
        NotificationPreferences? preferences)
    {
        var validation = NotificationPreferencesValidator.Validate(preferences);
        if (!validation.IsValid || preferences is null)
        {
            return new NotificationPreferencesEncodeResult(
                false,
                PersistenceCodes.PreferencesInvalid,
                ReadOnlyMemory<byte>.Empty,
                validation.Issues);
        }

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", SupportedVersion);
            WriteChannel(writer, "localInApp", preferences.LocalInApp);
            WriteChannel(writer, "pushoverPush", preferences.PushoverPush);
            writer.WriteStartObject("heartbeat");
            writer.WriteBoolean("enabled", preferences.Heartbeat.Enabled);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        var bytes = stream.ToArray();
        return bytes.Length > MaxEncodedBytes
            ? new NotificationPreferencesEncodeResult(
                false,
                PersistenceCodes.InputTooLarge,
                ReadOnlyMemory<byte>.Empty,
                [PersistenceCodes.InputTooLarge])
            : new NotificationPreferencesEncodeResult(
                true,
                PersistenceCodes.Success,
                bytes,
                Array.Empty<string>());
    }

    public static NotificationPreferencesDecodeResult Decode(ReadOnlySpan<byte> bytes)
    {
        try { return DecodeCore(bytes); }
        catch (JsonException) { return Failure(PersistenceCodes.Malformed); }
        catch (InvalidOperationException) { return Failure(PersistenceCodes.Malformed); }
        catch (ArgumentException) { return Failure(PersistenceCodes.Malformed); }
    }

    private static NotificationPreferencesDecodeResult DecodeCore(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
        {
            return Failure(PersistenceCodes.InputEmpty);
        }

        if (bytes.Length > MaxEncodedBytes)
        {
            return Failure(PersistenceCodes.InputTooLarge);
        }

        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = 4 });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            return Failure(PersistenceCodes.Malformed);
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var hasVersion = false;
        var hasLocal = false;
        var hasPushover = false;
        var hasHeartbeat = false;
        ChannelPreference? local = null;
        ChannelPreference? pushover = null;
        HeartbeatPreference? heartbeat = null;

        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var propertyName = reader.GetString();
            if (propertyName is null || !seen.Add(propertyName))
            {
                return Failure(propertyName is null
                    ? PersistenceCodes.Malformed
                    : PersistenceCodes.DuplicateProperty);
            }

            if (!reader.Read())
            {
                return Failure(PersistenceCodes.Malformed);
            }

            if (propertyName == "version")
            {
                if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt64(out var version))
                {
                    return Failure(PersistenceCodes.PropertyInvalid);
                }

                hasVersion = true;
                if (version != SupportedVersion)
                {
                    return Failure(PersistenceCodes.VersionUnknown);
                }
            }
            else if (propertyName == "localInApp")
            {
                local = ReadChannel(ref reader, out var error);
                if (error is not null)
                {
                    return Failure(error);
                }

                hasLocal = true;
            }
            else if (propertyName == "pushoverPush")
            {
                pushover = ReadChannel(ref reader, out var error);
                if (error is not null)
                {
                    return Failure(error);
                }

                hasPushover = true;
            }
            else if (propertyName == "heartbeat")
            {
                heartbeat = ReadHeartbeat(ref reader, out var error);
                if (error is not null)
                {
                    return Failure(error);
                }

                hasHeartbeat = true;
            }
            else
            {
                return Failure(PersistenceCodes.UnknownProperty);
            }
        }

        if (reader.TokenType != JsonTokenType.EndObject ||
            !hasVersion || !hasLocal || !hasPushover || !hasHeartbeat ||
            local is null || pushover is null || heartbeat is null)
        {
            return Failure(PersistenceCodes.PropertyMissing);
        }

        if (reader.Read())
        {
            return Failure(PersistenceCodes.Malformed);
        }

        var preferences = new NotificationPreferences(local, pushover, heartbeat);
        var validation = NotificationPreferencesValidator.Validate(preferences);
        return validation.IsValid
            ? new NotificationPreferencesDecodeResult(
                true,
                PersistenceCodes.Success,
                preferences,
                Array.Empty<string>())
            : new NotificationPreferencesDecodeResult(
                false,
                PersistenceCodes.PreferencesInvalid,
                null,
                validation.Issues);
    }

    public static NotificationPreferencesDecodeResult Decode(ReadOnlyMemory<byte> bytes) =>
        Decode(bytes.Span);

    private static ChannelPreference? ReadChannel(
        ref Utf8JsonReader reader,
        out string? errorCode)
    {
        errorCode = null;
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            errorCode = reader.TokenType == JsonTokenType.Null
                ? PersistenceCodes.PropertyNull
                : PersistenceCodes.PropertyInvalid;
            return null;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var hasEnabled = false;
        var hasCategories = false;
        var hasSeverities = false;
        var enabled = false;
        NotificationCategoryFilter categories = default;
        NotificationSeverityFilter severities = default;

        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var propertyName = reader.GetString();
            if (propertyName is null || !seen.Add(propertyName))
            {
                errorCode = propertyName is null
                    ? PersistenceCodes.Malformed
                    : PersistenceCodes.DuplicateProperty;
                return null;
            }

            if (!reader.Read())
            {
                errorCode = PersistenceCodes.Malformed;
                return null;
            }

            if (propertyName == "enabled")
            {
                if (reader.TokenType is not (JsonTokenType.True or JsonTokenType.False))
                {
                    errorCode = InvalidOrNull(reader.TokenType);
                    return null;
                }

                enabled = reader.GetBoolean();
                hasEnabled = true;
            }
            else if (propertyName == "categories")
            {
                if (reader.TokenType != JsonTokenType.String ||
                    !TryReadCategories(reader.GetString(), out categories))
                {
                    errorCode = InvalidOrNull(reader.TokenType);
                    return null;
                }

                hasCategories = true;
            }
            else if (propertyName == "severities")
            {
                if (reader.TokenType != JsonTokenType.String ||
                    !TryReadSeverities(reader.GetString(), out severities))
                {
                    errorCode = InvalidOrNull(reader.TokenType);
                    return null;
                }

                hasSeverities = true;
            }
            else
            {
                errorCode = PersistenceCodes.UnknownProperty;
                return null;
            }
        }

        if (reader.TokenType != JsonTokenType.EndObject ||
            !hasEnabled || !hasCategories || !hasSeverities)
        {
            errorCode = PersistenceCodes.PropertyMissing;
            return null;
        }

        return new ChannelPreference(enabled, new NotificationFilter(categories, severities));
    }

    private static HeartbeatPreference? ReadHeartbeat(
        ref Utf8JsonReader reader,
        out string? errorCode)
    {
        errorCode = null;
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            errorCode = InvalidOrNull(reader.TokenType);
            return null;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var hasEnabled = false;
        var enabled = false;

        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var propertyName = reader.GetString();
            if (propertyName is null || !seen.Add(propertyName))
            {
                errorCode = propertyName is null
                    ? PersistenceCodes.Malformed
                    : PersistenceCodes.DuplicateProperty;
                return null;
            }

            if (!reader.Read())
            {
                errorCode = PersistenceCodes.Malformed;
                return null;
            }

            if (propertyName != "enabled")
            {
                errorCode = PersistenceCodes.UnknownProperty;
                return null;
            }

            if (reader.TokenType is not (JsonTokenType.True or JsonTokenType.False))
            {
                errorCode = InvalidOrNull(reader.TokenType);
                return null;
            }

            enabled = reader.GetBoolean();
            hasEnabled = true;
        }

        if (reader.TokenType != JsonTokenType.EndObject || !hasEnabled)
        {
            errorCode = PersistenceCodes.PropertyMissing;
            return null;
        }

        return new HeartbeatPreference(enabled);
    }

    private static void WriteChannel(
        Utf8JsonWriter writer,
        string propertyName,
        ChannelPreference preference)
    {
        writer.WriteStartObject(propertyName);
        writer.WriteBoolean("enabled", preference.Enabled);
        writer.WriteString("categories", preference.Filter.Categories.ToString());
        writer.WriteString("severities", preference.Filter.Severities.ToString());
        writer.WriteEndObject();
    }

    private static string InvalidOrNull(JsonTokenType tokenType) =>
        tokenType == JsonTokenType.Null
            ? PersistenceCodes.PropertyNull
            : PersistenceCodes.PropertyInvalid;

    private static bool TryReadCategories(string? value, out NotificationCategoryFilter filter) =>
        Enum.TryParse(value, ignoreCase: false, out filter) &&
        NotificationMaskCatalog.IsKnown(filter) &&
        string.Equals(value, filter.ToString(), StringComparison.Ordinal);

    private static bool TryReadSeverities(string? value, out NotificationSeverityFilter filter) =>
        Enum.TryParse(value, ignoreCase: false, out filter) &&
        NotificationMaskCatalog.IsKnown(filter) &&
        string.Equals(value, filter.ToString(), StringComparison.Ordinal);

    private static NotificationPreferencesDecodeResult Failure(
        string code,
        IReadOnlyList<string>? issues = null) =>
        new(false, code, null, issues ?? Array.Empty<string>());
}
