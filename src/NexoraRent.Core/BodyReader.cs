using System.Globalization;
using System.Text;
using System.Text.Json;

namespace NexoraRent.Core;

/// <summary>
/// Reads and checks the fields of an admin request body, keeping the first error.
/// <para>
/// Express checks little and lets MySQL reject bad values, which turns them into a 500. The
/// ported endpoints check the same values here and answer 400 with the field's message instead
/// (see "Known differences" in docs/migration-plan.md). After an error, later reads still run but
/// return defaults, so a request reader can read every field and check <see cref="Error"/> once.
/// </para>
/// </summary>
public sealed class BodyReader(JsonElement body)
{
    /// <summary>The largest value a <c>DECIMAL(10,2)</c> column holds.</summary>
    public const decimal MaxMoney = 99_999_999.99m;

    /// <summary>
    /// What a MySQL <c>TEXT</c> column holds: 65,535 bytes, not characters. Text read with this
    /// limit is measured in UTF-8 bytes, so multibyte text cannot overflow the column.
    /// </summary>
    public const int TextColumnBytes = 65_535;

    private const string MaxMoneyText = "99999999.99";

    public string? Error { get; private set; }

    /// <summary>JavaScript truthiness of <c>body[key]</c>, as in <c>if (!body.name)</c>.</summary>
    public bool IsTruthy(string key) =>
        body.TryGetProperty(key, out var value) && value.ValueKind switch
        {
            JsonValueKind.String => value.GetString()!.Length > 0,
            JsonValueKind.Number => value.GetDouble() != 0,
            JsonValueKind.True or JsonValueKind.Object or JsonValueKind.Array => true,
            _ => false,
        };

    /// <summary>Whether the key was sent at all, as in <c>if (body.name !== undefined)</c>.</summary>
    public bool Has(string key, out JsonElement value) => body.TryGetProperty(key, out value);

    /// <summary>Text that is not blank and at most <paramref name="maxLength"/> characters.</summary>
    public string? RequiredText(string key, int maxLength) =>
        Value(key) is { ValueKind: JsonValueKind.String } value && value.GetString()!.Trim().Length > 0 && Fits(value.GetString()!, maxLength)
            ? value.GetString()
            : Fail<string>($"{key} must be text of 1 to {Limit(maxLength)}");

    /// <summary><c>x || null</c> for a text column: missing, null, false or empty is NULL.</summary>
    public string? OptionalText(string key, int maxLength)
    {
        var value = Value(key);
        if (IsEmpty(value))
        {
            return null;
        }

        return value!.Value.ValueKind == JsonValueKind.String && Fits(value.Value.GetString()!, maxLength)
            ? value.Value.GetString()
            : Fail<string>($"{key} must be text of at most {Limit(maxLength)}");
    }

    /// <summary>A value stored as sent: null clears the column, any text (empty too) is kept.</summary>
    public string? NullableText(string key, int maxLength)
    {
        var value = Value(key);
        if (value is null || value.Value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return value.Value.ValueKind == JsonValueKind.String && Fits(value.Value.GetString()!, maxLength)
            ? value.Value.GetString()
            : Fail<string>($"{key} must be text of at most {Limit(maxLength)}");
    }

    /// <summary>One of the values of an <c>ENUM</c> column.</summary>
    public string? OneOf(string key, IReadOnlyCollection<string> allowed) =>
        Value(key) is { ValueKind: JsonValueKind.String } value && allowed.Contains(value.GetString()!)
            ? value.GetString()
            : Fail<string>($"{key} must be one of: {string.Join(", ", allowed)}");

    /// <summary>
    /// A number above 0 and at most <paramref name="max"/>, rounded to cents like a
    /// <c>DECIMAL(n,2)</c> column. A numeric string is accepted too, as MySQL would.
    /// </summary>
    public decimal PositiveDecimal(string key, decimal max)
    {
        var number = DecimalValue(key);
        return number > 0 && number <= max
            ? Math.Round(number.Value, 2, MidpointRounding.AwayFromZero)
            : Fail<decimal>($"{key} must be a number above 0 and at most {max.ToString(CultureInfo.InvariantCulture)}");
    }

    /// <summary>
    /// An amount for a <c>DECIMAL(10,2)</c> column that is not 0, rounded to cents (negative amounts,
    /// such as refunds, are allowed). A numeric string is accepted too, as MySQL would.
    /// </summary>
    public decimal NonZeroMoney(string key)
    {
        var number = DecimalValue(key);
        // Both bounds, not Math.Abs, which overflows on decimal.MinValue.
        return number is { } value && value != 0 && value >= -MaxMoney && value <= MaxMoney
            ? Math.Round(value, 2, MidpointRounding.AwayFromZero)
            : Fail<decimal>($"{key} must be a number other than 0, from -{MaxMoneyText} to {MaxMoneyText}");
    }

    /// <summary>
    /// A number from <paramref name="min"/> to <paramref name="max"/>, rounded to
    /// <paramref name="scale"/> decimals like a <c>DECIMAL(n,scale)</c> column. A numeric string is accepted too.
    /// </summary>
    public decimal DecimalInRange(string key, decimal min, decimal max, int scale)
    {
        var number = DecimalValue(key);
        return number is { } value && value >= min && value <= max
            ? Math.Round(value, scale, MidpointRounding.AwayFromZero)
            : Fail<decimal>($"{key} must be a number from {min.ToString(CultureInfo.InvariantCulture)} to {max.ToString(CultureInfo.InvariantCulture)}");
    }

    /// <summary><c>x || null</c> for a decimal column: missing, null, 0 or empty is NULL, anything else must be in range.</summary>
    public decimal? OptionalDecimalInRange(string key, decimal min, decimal max, int scale) =>
        IsTruthy(key) ? DecimalInRange(key, min, max, scale) : null;

    /// <summary>A whole number from <paramref name="min"/> to <paramref name="max"/>; an integer string is accepted too.</summary>
    public int WholeNumber(string key, int min = int.MinValue, int max = int.MaxValue)
    {
        long? number = Value(key) switch
        {
            { ValueKind: JsonValueKind.Number } value when value.TryGetInt64(out var n) => n,
            { ValueKind: JsonValueKind.String } value when long.TryParse(value.GetString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) => n,
            _ => null,
        };

        if (number is null)
        {
            return Fail<int>($"{key} must be a whole number");
        }

        return number >= min && number <= max
            ? (int)number.Value
            : Fail<int>($"{key} must be from {min.ToString(CultureInfo.InvariantCulture)} to {max.ToString(CultureInfo.InvariantCulture)}");
    }

    public bool Flag(string key) =>
        Value(key) is { ValueKind: JsonValueKind.True or JsonValueKind.False } value
            ? value.ValueKind == JsonValueKind.True
            : Fail<bool>($"{key} must be true or false");

    /// <summary><c>x || null</c> for a <c>DATE</c> column, sent as <c>YYYY-MM-DD</c>.</summary>
    public DateOnly? OptionalDate(string key)
    {
        var value = Value(key);
        if (IsEmpty(value))
        {
            return null;
        }

        return value!.Value.ValueKind == JsonValueKind.String
            && DateOnly.TryParseExact(value.Value.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : Fail<DateOnly?>($"{key} must be a date (YYYY-MM-DD)");
    }

    /// <summary>A <c>DATE</c> sent as <c>YYYY-MM-DD</c>; anything else, empty or null included, is an error.</summary>
    public DateOnly RequiredDate(string key) =>
        OptionalDate(key) ?? Fail<DateOnly>($"{key} must be a date (YYYY-MM-DD)");

    /// <summary>A nullable <c>DATE</c>: null clears it, otherwise it must be <c>YYYY-MM-DD</c>.</summary>
    public DateOnly? NullableDate(string key) =>
        Value(key) is { ValueKind: JsonValueKind.Null } ? null : RequiredDate(key);

    /// <summary>A nullable <c>INT</c>: null clears it, otherwise a whole number in range.</summary>
    public int? NullableWholeNumber(string key, int min = int.MinValue, int max = int.MaxValue) =>
        Value(key) is { ValueKind: JsonValueKind.Null } ? null : WholeNumber(key, min, max);

    /// <summary>A nullable <c>DECIMAL(10,2)</c> that cannot be negative: null clears it.</summary>
    public decimal? NullableAmount(string key)
    {
        if (Value(key) is { ValueKind: JsonValueKind.Null })
        {
            return null;
        }

        return DecimalValue(key) is { } value && value >= 0 && value <= MaxMoney
            ? Math.Round(value, 2, MidpointRounding.AwayFromZero)
            : Fail<decimal?>($"{key} must be a number from 0 to {MaxMoneyText}");
    }

    /// <summary>
    /// Whether the key holds no value: missing, null or empty text. HTML forms send a cleared
    /// number field as <c>""</c>, so the optional readers below treat it as not given.
    /// </summary>
    public bool IsBlank(string key) =>
        Value(key) is not { } value
        || value.ValueKind == JsonValueKind.Null
        || (value.ValueKind == JsonValueKind.String && value.GetString()!.Length == 0);

    /// <summary>An optional <c>INT</c>: blank (see <see cref="IsBlank"/>) is null, otherwise a whole number in range.</summary>
    public int? OptionalWholeNumber(string key, int min = int.MinValue, int max = int.MaxValue) =>
        IsBlank(key) ? null : WholeNumber(key, min, max);

    /// <summary>An optional <c>DECIMAL(10,2)</c> that cannot be negative: blank is null.</summary>
    public decimal? OptionalAmount(string key) => IsBlank(key) ? null : NullableAmount(key);

    /// <summary>Whether the text fits: in characters for a <c>VARCHAR</c>, in UTF-8 bytes for a <c>TEXT</c> column.</summary>
    private static bool Fits(string text, int maxLength) =>
        text.Length <= maxLength && (maxLength != TextColumnBytes || Encoding.UTF8.GetByteCount(text) <= TextColumnBytes);

    private static string Limit(int maxLength) =>
        maxLength == TextColumnBytes ? $"{TextColumnBytes} bytes" : $"{maxLength} characters";

    /// <summary>Records <paramref name="message"/> unless an earlier field already failed.</summary>
    public T? Fail<T>(string message)
    {
        Error ??= message;
        return default;
    }

    private decimal? DecimalValue(string key) => Value(key) switch
    {
        { ValueKind: JsonValueKind.Number } value when value.TryGetDecimal(out var d) => d,
        { ValueKind: JsonValueKind.String } value when decimal.TryParse(value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var d) => d,
        _ => null,
    };

    private JsonElement? Value(string key) => body.TryGetProperty(key, out var value) ? value : null;

    private static bool IsEmpty(JsonElement? value) =>
        value is null
        || value.Value.ValueKind is JsonValueKind.Null or JsonValueKind.False
        || (value.Value.ValueKind == JsonValueKind.String && value.Value.GetString()!.Length == 0);
}
