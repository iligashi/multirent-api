using System.Text.Json;
using NexoraRent.Core.Drivers;

namespace NexoraRent.UnitTests;

/// <summary>The pick-up rules for drivers and reading their documents (ADR 12).</summary>
public class DriverCheckTests
{
    private static readonly DateOnly Pickup = new(2032, 6, 10);
    private static readonly DateOnly Dropoff = new(2032, 6, 14);

    private static DriverDocuments Driver(
        DateOnly? born = null, DateOnly? issued = null, DateOnly? licenceExpires = null, DateOnly? idExpires = null, string categories = "B") => new()
    {
        IsPrimary = true,
        FullName = "Arta Krasniqi",
        DateOfBirth = born ?? new DateOnly(1990, 4, 2),
        LicenceNumber = "KS-123456",
        LicenceCountry = "XK",
        LicenceCategories = categories,
        LicenceIssuedOn = issued ?? new DateOnly(2010, 5, 1),
        LicenceExpiresOn = licenceExpires ?? new DateOnly(2040, 5, 1),
        IdDocumentType = "kosovo_id",
        IdDocumentNumber = "ID-998877",
        IdDocumentExpiresOn = idExpires ?? new DateOnly(2040, 5, 1),
    };

    private static IReadOnlyList<string> Check(DriverDocuments driver) =>
        DriverChecks.Evaluate(driver, Pickup, Dropoff, DriverCheckRules.Default);

    [Fact]
    public void A_driver_with_valid_documents_passes() => Assert.Empty(Check(Driver()));

    [Fact]
    public void A_driver_turns_21_on_the_pickup_day_and_not_a_day_earlier()
    {
        Assert.Empty(Check(Driver(born: new DateOnly(2011, 6, 10), issued: new DateOnly(2029, 1, 1))));
        Assert.Equal([DriverCheckFailures.UnderMinimumAge], Check(Driver(born: new DateOnly(2011, 6, 11), issued: new DateOnly(2029, 1, 1))));
    }

    [Fact]
    public void The_licence_must_be_held_two_full_years_at_pickup()
    {
        Assert.Empty(Check(Driver(issued: new DateOnly(2030, 6, 10))));
        Assert.Equal([DriverCheckFailures.LicenceTooRecent], Check(Driver(issued: new DateOnly(2030, 6, 11))));
    }

    [Fact]
    public void Both_documents_must_be_valid_until_the_return_day()
    {
        Assert.Empty(Check(Driver(licenceExpires: Dropoff, idExpires: Dropoff)));
        Assert.Equal(
            [DriverCheckFailures.LicenceExpiresBeforeReturn, DriverCheckFailures.IdDocumentExpiresBeforeReturn],
            Check(Driver(licenceExpires: new DateOnly(2032, 6, 13), idExpires: new DateOnly(2032, 6, 13))));
    }

    [Fact]
    public void A_licence_without_category_B_fails() =>
        Assert.Equal([DriverCheckFailures.LicenceCategoryMissing], Check(Driver(categories: "A,AM")));

    [Fact]
    public void Someone_born_on_29_February_is_a_year_older_on_1_March()
    {
        Assert.Equal(20, DriverChecks.FullYears(new DateOnly(2008, 2, 29), new DateOnly(2029, 2, 28)));
        Assert.Equal(21, DriverChecks.FullYears(new DateOnly(2008, 2, 29), new DateOnly(2029, 3, 1)));
    }

    [Fact]
    public void Pickup_needs_a_primary_driver_and_every_driver_cleared()
    {
        var primary = Stored(Driver(), isPrimary: true);
        var young = Stored(Driver(born: new DateOnly(2012, 1, 1), issued: new DateOnly(2029, 1, 1)), isPrimary: false);

        Assert.Equal([DriverCheckFailures.NoPrimaryDriver], DriverChecks.PickupProblems([], Pickup, Dropoff, DriverCheckRules.Default));
        Assert.Empty(DriverChecks.PickupProblems([primary], Pickup, Dropoff, DriverCheckRules.Default));
        Assert.Equal([DriverCheckFailures.UnderMinimumAge], DriverChecks.PickupProblems([primary, young], Pickup, Dropoff, DriverCheckRules.Default));
    }

    [Fact]
    public void Pickup_is_checked_against_the_current_dates_so_an_extension_can_outlast_a_document()
    {
        var primary = Stored(Driver(licenceExpires: new DateOnly(2032, 6, 20)), isPrimary: true);

        Assert.Empty(DriverChecks.PickupProblems([primary], Pickup, Dropoff, DriverCheckRules.Default));
        Assert.Equal(
            [DriverCheckFailures.LicenceExpiresBeforeReturn],
            DriverChecks.PickupProblems([primary], Pickup, new DateOnly(2032, 6, 25), DriverCheckRules.Default));
    }

    [Fact]
    public void Removed_documents_block_pickup()
    {
        var purged = Stored(Driver(), isPrimary: true) with { FullName = null, LicenceNumber = null, PurgedAt = DateTime.UtcNow };

        Assert.Equal([DriverCheckFailures.DocumentsRemoved], DriverChecks.PickupProblems([purged], Pickup, Dropoff, DriverCheckRules.Default));
    }

    [Fact]
    public void A_request_is_read_and_normalised()
    {
        var (driver, error) = DriverDocumentsRequest.Read(Parse("""
            {"is_primary":true,"full_name":"  Arta Krasniqi ","date_of_birth":"1990-04-02","licence_number":" ks-123456 ",
             "licence_country":"xk","licence_categories":"b, am, B","licence_issued_on":"2010-05-01","licence_expires_on":"2040-05-01",
             "id_document_type":"passport","id_document_number":"p 1234567","id_document_expires_on":"2040-05-01"}
            """));

        Assert.Null(error);
        Assert.NotNull(driver);
        Assert.True(driver.IsPrimary);
        Assert.Equal(("Arta Krasniqi", "KS-123456", "XK", "AM,B", "P 1234567"),
            (driver.FullName, driver.LicenceNumber, driver.LicenceCountry, driver.LicenceCategories, driver.IdDocumentNumber));
    }

    [Theory]
    [InlineData("licence_country", "\"Kosovo\"", "licence_country must be text of 1 to 2 characters")]
    [InlineData("licence_country", "\"1A\"", "licence_country must be a two-letter country code")]
    [InlineData("licence_categories", "\"B, Z\"", "licence_categories must be a list of:")]
    [InlineData("licence_number", "\"<script>\"", "licence_number may hold only letters, digits, spaces and dashes")]
    [InlineData("id_document_type", "\"driving_licence\"", "id_document_type must be one of: kosovo_id, passport")]
    [InlineData("date_of_birth", "\"02.04.1990\"", "date_of_birth must be a date (YYYY-MM-DD)")]
    [InlineData("licence_issued_on", "\"1980-01-01\"", "licence_issued_on must be after date_of_birth")]
    [InlineData("licence_expires_on", "\"2009-01-01\"", "licence_expires_on must be after licence_issued_on")]
    public void A_bad_field_is_refused(string field, string json, string message)
    {
        var body = new Dictionary<string, JsonElement>
        {
            ["full_name"] = Json("\"Arta\""), ["date_of_birth"] = Json("\"1990-04-02\""), ["licence_number"] = Json("\"KS-1\""),
            ["licence_country"] = Json("\"XK\""), ["licence_categories"] = Json("\"B\""), ["licence_issued_on"] = Json("\"2010-05-01\""),
            ["licence_expires_on"] = Json("\"2040-05-01\""), ["id_document_type"] = Json("\"kosovo_id\""),
            ["id_document_number"] = Json("\"ID-1\""), ["id_document_expires_on"] = Json("\"2040-05-01\""),
        };
        body[field] = Json(json);

        var (driver, error) = DriverDocumentsRequest.Read(JsonSerializer.SerializeToElement(body));

        Assert.Null(driver);
        Assert.StartsWith(message, error, StringComparison.Ordinal);
    }

    private static RentalDriver Stored(DriverDocuments documents, bool isPrimary) => new()
    {
        Id = Guid.NewGuid().ToString(),
        ReservationId = "reservation",
        IsPrimary = isPrimary,
        FullName = documents.FullName,
        DateOfBirth = documents.DateOfBirth,
        LicenceNumber = documents.LicenceNumber,
        LicenceCountry = documents.LicenceCountry,
        LicenceCategories = documents.LicenceCategories,
        LicenceIssuedOn = documents.LicenceIssuedOn,
        LicenceExpiresOn = documents.LicenceExpiresOn,
        IdDocumentType = documents.IdDocumentType,
        IdDocumentNumber = documents.IdDocumentNumber,
        IdDocumentExpiresOn = documents.IdDocumentExpiresOn,
        CheckResult = "passed",
    };

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static JsonElement Json(string json) => Parse(json);
}
