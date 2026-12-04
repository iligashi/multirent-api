using System.Text.Json;

namespace NexoraRent.Core;

/// <summary>
/// The body of a bulk action: one change applied to up to <see cref="MaxIds"/> records of the
/// company, each handled as the single-record route would and answered on its own.
/// </summary>
public static class BulkRequest
{
    public const int MaxIds = 100;

    /// <summary>The longest id: a UUID's 36 characters.</summary>
    public const int MaxIdLength = 36;

    public const string IdsMessage = "ids must be a list of 1 to 100 ids";

    /// <summary>
    /// The body's <c>ids</c>: a list of 1 to <see cref="MaxIds"/> non-empty strings of at most
    /// <see cref="MaxIdLength"/> characters. Repeats (case ignored) are dropped; the order is kept.
    /// </summary>
    public static (IReadOnlyList<string>? Ids, string? Error) ReadIds(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object
            || !body.TryGetProperty("ids", out var list)
            || list.ValueKind != JsonValueKind.Array
            || list.GetArrayLength() is 0 or > MaxIds)
        {
            return (null, IdsMessage);
        }

        var ids = new List<string>(list.GetArrayLength());
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 and <= MaxIdLength } id)
            {
                return (null, IdsMessage);
            }

            if (seen.Add(id))
            {
                ids.Add(id);
            }
        }

        return (ids, null);
    }

    /// <summary>A required <c>true</c> or <c>false</c>; null when missing or anything else.</summary>
    public static bool? ReadFlag(JsonElement body, string key) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty(key, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;
}

/// <summary>What became of one id of a bulk action: done, or the error the single route would have answered.</summary>
public sealed record BulkOutcome(string Id, bool Ok, string? Error = null);
