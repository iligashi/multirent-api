using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NexoraRent.Core.Drivers;

/// <summary>A driver of a rental and their documents as staff record them (ADR 12).</summary>
public sealed record DriverDocuments
{
    public bool IsPrimary { get; init; }
    public required string FullName { get; init; }
    public DateOnly DateOfBirth { get; init; }
    public required string LicenceNumber { get; init; }

    /// <summary>ISO 3166-1 alpha-2 code of the issuing country, upper case (XK for Kosovo).</summary>
    public required string LicenceCountry { get; init; }

    /// <summary>The licence's categories, upper case, comma separated (for example <c>AM,B</c>).</summary>
    public required string LicenceCategories { get; init; }

    public DateOnly LicenceIssuedOn { get; init; }
    public DateOnly LicenceExpiresOn { get; init; }
    public required string IdDocumentType { get; init; }
    public required string IdDocumentNumber { get; init; }
    public DateOnly IdDocumentExpiresOn { get; init; }
}

/// <summary>Reads a driver from an admin request body; the first problem is the error.</summary>
public static partial class DriverDocumentsRequest
{
    public static readonly IReadOnlyList<string> IdDocumentTypes = ["kosovo_id", "passport"];

    private const int MaxNameLength = 200;
    private const int MaxNumberLength = 50;
    private const int MaxCategoriesLength = 50;

    public static (DriverDocuments? Driver, string? Error) Read(JsonElement body)
    {
        var reader = new BodyReader(body);
        var isPrimary = !reader.IsBlank("is_primary") && reader.Flag("is_primary");
        var fullName = reader.RequiredText("full_name", MaxNameLength)?.Trim();
        var dateOfBirth = reader.RequiredDate("date_of_birth");
        var licenceNumber = DocumentNumber(reader, "licence_number");
        var country = reader.RequiredText("licence_country", 2)?.Trim().ToUpperInvariant();
        if (country is not null && !CountryPattern().IsMatch(country))
        {
            reader.Fail<string>("licence_country must be a two-letter country code");
        }

        var categories = Categories(reader);
        var issuedOn = reader.RequiredDate("licence_issued_on");
        var expiresOn = reader.RequiredDate("licence_expires_on");
        var idType = reader.OneOf("id_document_type", IdDocumentTypes);
        var idNumber = DocumentNumber(reader, "id_document_number");
        var idExpiresOn = reader.RequiredDate("id_document_expires_on");

        if (reader.Error is null && issuedOn < dateOfBirth)
        {
            reader.Fail<string>("licence_issued_on must be after date_of_birth");
        }

        if (reader.Error is null && expiresOn < issuedOn)
        {
            reader.Fail<string>("licence_expires_on must be after licence_issued_on");
        }

        if (reader.Error is not null)
        {
            return (null, reader.Error);
        }

        return (new DriverDocuments
        {
            IsPrimary = isPrimary,
            FullName = fullName!,
            DateOfBirth = dateOfBirth,
            LicenceNumber = licenceNumber!,
            LicenceCountry = country!,
            LicenceCategories = categories!,
            LicenceIssuedOn = issuedOn,
            LicenceExpiresOn = expiresOn,
            IdDocumentType = idType!,
            IdDocumentNumber = idNumber!,
            IdDocumentExpiresOn = idExpiresOn,
        }, null);
    }

    /// <summary>Letters, digits, spaces and dashes, stored upper case without surrounding spaces.</summary>
    private static string? DocumentNumber(BodyReader reader, string key)
    {
        var text = reader.RequiredText(key, MaxNumberLength)?.Trim().ToUpperInvariant();
        return text is null || DocumentNumberPattern().IsMatch(text)
            ? text
            : reader.Fail<string>($"{key} may hold only letters, digits, spaces and dashes");
    }

    /// <summary>"b, am" becomes "AM,B": known categories only, each once, sorted.</summary>
    private static string? Categories(BodyReader reader)
    {
        var text = reader.RequiredText("licence_categories", MaxCategoriesLength);
        if (text is null)
        {
            return null;
        }

        var categories = text.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(category => category.ToUpperInvariant())
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
        return categories.Count > 0 && categories.All(DriverChecks.LicenceCategories.Contains)
            ? string.Join(',', categories)
            : reader.Fail<string>($"licence_categories must be a list of: {string.Join(", ", DriverChecks.LicenceCategories)}");
    }

    [GeneratedRegex("^[A-Z]{2}$")]
    private static partial Regex CountryPattern();

    [GeneratedRegex("^[A-Z0-9][A-Z0-9 -]*$")]
    private static partial Regex DocumentNumberPattern();
}

/// <summary>The pick-up rules (ADR 12). Companies may tighten them later, never loosen them.</summary>
public sealed record DriverCheckRules(int MinimumAge, int MinimumLicenceYears, string RequiredCategory)
{
    /// <summary>The defaults for Kosovo (docs/saas/README.md).</summary>
    public static DriverCheckRules Default { get; } = new(MinimumAge: 21, MinimumLicenceYears: 2, RequiredCategory: "B");
}

public static class DriverCheckFailures
{
    public const string UnderMinimumAge = "under_minimum_age";
    public const string LicenceTooRecent = "licence_too_recent";
    public const string LicenceCategoryMissing = "licence_category_missing";
    public const string LicenceExpiresBeforeReturn = "licence_expires_before_return";
    public const string IdDocumentExpiresBeforeReturn = "id_document_expires_before_return";

    /// <summary>A rental needs one primary driver before pick-up.</summary>
    public const string NoPrimaryDriver = "no_primary_driver";

    /// <summary>The documents were removed by the retention job; there is nothing left to check.</summary>
    public const string DocumentsRemoved = "documents_removed";
}

public static class DriverChecks
{
    /// <summary>The licence categories of the EU and Kosovo licence model.</summary>
    public static readonly IReadOnlySet<string> LicenceCategories = new HashSet<string>(StringComparer.Ordinal)
    {
        "AM", "A1", "A2", "A", "B1", "B", "BE", "C1", "C1E", "C", "CE", "D1", "D1E", "D", "DE", "F", "T",
    };

    /// <summary>
    /// Every rule the driver fails for a rental from <paramref name="pickup"/> to
    /// <paramref name="dropoff"/>; empty when the driver may take the car.
    /// </summary>
    public static IReadOnlyList<string> Evaluate(DriverDocuments driver, DateOnly pickup, DateOnly dropoff, DriverCheckRules rules)
    {
        ArgumentNullException.ThrowIfNull(driver);
        ArgumentNullException.ThrowIfNull(rules);
        var failures = new List<string>();

        if (FullYears(driver.DateOfBirth, pickup) < rules.MinimumAge)
        {
            failures.Add(DriverCheckFailures.UnderMinimumAge);
        }

        if (FullYears(driver.LicenceIssuedOn, pickup) < rules.MinimumLicenceYears)
        {
            failures.Add(DriverCheckFailures.LicenceTooRecent);
        }

        if (!driver.LicenceCategories.Split(',').Contains(rules.RequiredCategory, StringComparer.Ordinal))
        {
            failures.Add(DriverCheckFailures.LicenceCategoryMissing);
        }

        if (driver.LicenceExpiresOn < dropoff)
        {
            failures.Add(DriverCheckFailures.LicenceExpiresBeforeReturn);
        }

        if (driver.IdDocumentExpiresOn < dropoff)
        {
            failures.Add(DriverCheckFailures.IdDocumentExpiresBeforeReturn);
        }

        return failures;
    }

    /// <summary>
    /// Why keys may not be handed over yet, checked again against the rental's current dates (an
    /// extension can outlast a document): no primary driver, removed documents, or any failed rule.
    /// Empty when every driver may take the car.
    /// </summary>
    public static IReadOnlyList<string> PickupProblems(IReadOnlyList<RentalDriver> drivers, DateOnly pickup, DateOnly dropoff, DriverCheckRules rules)
    {
        ArgumentNullException.ThrowIfNull(drivers);
        var problems = new SortedSet<string>(StringComparer.Ordinal);
        if (!drivers.Any(driver => driver.IsPrimary))
        {
            problems.Add(DriverCheckFailures.NoPrimaryDriver);
        }

        foreach (var driver in drivers)
        {
            if (ToDocuments(driver) is { } documents)
            {
                problems.UnionWith(Evaluate(documents, pickup, dropoff, rules));
            }
            else
            {
                problems.Add(DriverCheckFailures.DocumentsRemoved);
            }
        }

        return [.. problems];
    }

    /// <summary>The 409 message when keys may not be handed over: the problems, as codes the admin translates.</summary>
    public static string PickupRefusal(IReadOnlyList<string> problems) =>
        $"Drivers are not cleared for pick-up: {string.Join(", ", problems)}";

    /// <summary>The documents of a stored driver; null once the retention job removed them.</summary>
    public static DriverDocuments? ToDocuments(RentalDriver driver)
    {
        ArgumentNullException.ThrowIfNull(driver);
        return driver is
        {
            FullName: { } name, DateOfBirth: { } born, LicenceNumber: { } licence, LicenceCountry: { } country,
            LicenceCategories: { } categories, LicenceIssuedOn: { } issued, LicenceExpiresOn: { } expires,
            IdDocumentType: { } idType, IdDocumentNumber: { } idNumber, IdDocumentExpiresOn: { } idExpires,
        }
            ? new DriverDocuments
            {
                IsPrimary = driver.IsPrimary, FullName = name, DateOfBirth = born, LicenceNumber = licence, LicenceCountry = country,
                LicenceCategories = categories, LicenceIssuedOn = issued, LicenceExpiresOn = expires,
                IdDocumentType = idType, IdDocumentNumber = idNumber, IdDocumentExpiresOn = idExpires,
            }
            : null;
    }

    /// <summary>Whole years from <paramref name="from"/> to <paramref name="on"/>; someone born on 29 February turns a year older on 1 March.</summary>
    public static int FullYears(DateOnly from, DateOnly on)
    {
        var years = on.Year - from.Year;
        var anniversary = from.AddYears(years);

        // AddYears moves 29 February to the 28th in other years; the stricter reading is 1 March.
        if (from is { Month: 2, Day: 29 } && anniversary.Day == 28)
        {
            anniversary = anniversary.AddDays(1);
        }

        return anniversary > on ? years - 1 : years;
    }

    /// <summary>The calendar day of a stored rental time, which is local Kosovo time.</summary>
    public static DateOnly Day(DateTime value) => DateOnly.FromDateTime(value);

    public static string ToText(IReadOnlyList<string> failures) => JsonSerializer.Serialize(failures);

    public static string Format(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}

/// <summary>A rental's driver as staff see it. Personal fields are null once the retention job removed them.</summary>
public sealed record RentalDriver
{
    public required string Id { get; init; }
    public required string ReservationId { get; init; }
    public bool IsPrimary { get; init; }
    public string? FullName { get; init; }
    public DateOnly? DateOfBirth { get; init; }
    public string? LicenceNumber { get; init; }
    public string? LicenceCountry { get; init; }
    public string? LicenceCategories { get; init; }
    public DateOnly? LicenceIssuedOn { get; init; }
    public DateOnly? LicenceExpiresOn { get; init; }
    public string? IdDocumentType { get; init; }
    public string? IdDocumentNumber { get; init; }
    public DateOnly? IdDocumentExpiresOn { get; init; }
    public required string CheckResult { get; init; }
    public IReadOnlyList<string> CheckFailures { get; init; } = [];
    public string? CheckedBy { get; init; }
    public string? CheckedByEmail { get; init; }
    public DateTime CheckedAt { get; init; }
    public bool RetentionHold { get; init; }
    public DateTime? PurgedAt { get; init; }
}

/// <summary>A rental's drivers and whether keys may be handed over now.</summary>
public sealed record RentalDrivers(string ReservationId, string ReservationStatus, bool ReadyForPickup, IReadOnlyList<string> PickupProblems, IReadOnlyList<RentalDriver> Drivers);

public enum DriverWriteStatus
{
    Saved,
    ReservationNotFound,
    DriverNotFound,
    PrimaryExists,
    Purged,
}

public sealed record DriverWrite(DriverWriteStatus Status, RentalDriver? Driver = null);

public interface IRentalDriverRepository
{
    /// <summary>The reservation's drivers, or null when it is not the company's.</summary>
    Task<RentalDrivers?> ListAsync(string tenantId, string reservationId, CancellationToken cancellationToken);

    Task<DriverWrite> AddAsync(string tenantId, string reservationId, DriverDocuments driver, string staffUserId, CancellationToken cancellationToken);

    Task<DriverWrite> UpdateAsync(string tenantId, string reservationId, string driverId, DriverDocuments driver, string staffUserId, CancellationToken cancellationToken);

    Task<DriverWriteStatus> RemoveAsync(string tenantId, string reservationId, string driverId, CancellationToken cancellationToken);

    Task<DriverWrite> SetRetentionHoldAsync(string tenantId, string reservationId, string driverId, bool hold, CancellationToken cancellationToken);

    /// <summary>Clears the personal fields of drivers whose rental closed before <paramref name="closedBefore"/>, unless held. Returns how many.</summary>
    Task<int> PurgeExpiredAsync(DateTime closedBefore, CancellationToken cancellationToken);
}
