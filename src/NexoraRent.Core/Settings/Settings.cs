using System.Text.Encodings.Web;
using System.Text.Json;
using NexoraRent.Core.Drivers;
using NexoraRent.Core.Reservations;

namespace NexoraRent.Core.Settings;

/// <summary>A setting to store: its key and its value as JSON text (<c>JSON.stringify(value)</c>).</summary>
public sealed record SettingValue(string Key, string Json);

/// <summary>Reads a <c>PUT /admin/settings</c> body: every property is a setting.</summary>
public static class SettingsRequest
{
    public const int MaxKeyLength = 100;
    public const int MaxSettings = 100;

    // LONGTEXT holds far more; a settings value has no business being larger than this.
    public const int MaxValueLength = 65_535;

    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static (IReadOnlyList<SettingValue>? Settings, string? Error) Read(JsonElement body)
    {
        var settings = new List<SettingValue>();
        foreach (var property in body.EnumerateObject())
        {
            if (settings.Count == MaxSettings)
            {
                return (null, $"At most {MaxSettings} settings can be saved at once");
            }

            if (property.Name.Length is 0 or > MaxKeyLength)
            {
                return (null, $"Setting keys must be 1 to {MaxKeyLength} characters");
            }

            // Settings are free-form, except the ones the API itself reads (ADR 13, ADR 15).
            if (property.Name == Turnaround.SettingKey && !Turnaround.IsValid(property.Value))
            {
                return (null, Turnaround.InvalidMessage);
            }

            if (property.Name == DocumentScanRules.SettingKey && !DocumentScanRules.IsValidSetting(property.Value))
            {
                return (null, DocumentScanRules.InvalidSettingMessage);
            }

            var json = Compact(property.Value);
            if (json.Length > MaxValueLength)
            {
                return (null, $"{property.Name} must be at most {MaxValueLength} characters as JSON");
            }

            settings.Add(new SettingValue(property.Name, json));
        }

        return (settings, null);
    }

    /// <summary>
    /// The value as <c>JSON.stringify(JSON.parse(body))</c> writes it: compact, non-ASCII text
    /// kept as is, and numbers in their shortest form (<c>12.50</c> becomes <c>12.5</c>).
    /// </summary>
    public static string Compact(JsonElement value)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, WriterOptions))
        {
            Write(writer, value);
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void Write(Utf8JsonWriter writer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in value.EnumerateObject())
                {
                    writer.WritePropertyName(property.Name);
                    Write(writer, property.Value);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray())
                {
                    Write(writer, item);
                }

                writer.WriteEndArray();
                break;
            case JsonValueKind.Number:
                // JavaScript numbers are doubles, written as JSON.stringify writes them.
                writer.WriteRawValue(JsNumber.Format(value.GetDouble()));
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }
}

/// <summary>Mirrors the settings routes of <c>server/src/routes/admin.routes.js</c>.</summary>
public interface ISettingsRepository
{
    /// <summary>Every setting, its value as the stored JSON text, in key order.</summary>
    Task<IReadOnlyDictionary<string, string>> ListAsync(string tenantId, CancellationToken cancellationToken);

    /// <summary>Adds or replaces every setting, in one transaction.</summary>
    Task SaveAsync(string tenantId, IReadOnlyList<SettingValue> settings, CancellationToken cancellationToken);
}
