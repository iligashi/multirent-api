namespace NexoraRent.Infrastructure.Data;

/// <summary>
/// LIKE patterns from a search box. The text is matched literally: <c>%</c>, <c>_</c> and the
/// escape character itself are escaped (MySQL's default escape is <c>\</c>), so a search for
/// "50%" finds "50%" and not every row containing "50".
/// </summary>
public static class SqlLike
{
    public static string Escape(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);
    }

    /// <summary>A pattern matching any text that contains <paramref name="value"/>.</summary>
    public static string Contains(string value) => $"%{Escape(value)}%";
}
