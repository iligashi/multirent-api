using System.Text;
using System.Text.Json;

namespace NexoraRent.Core.Cars;

/// <summary>A car as the admin endpoints return it: every column, the VIN and plate included.</summary>
public sealed record AdminCar : Car
{
    public string? LicensePlate { get; init; }
    public string? Vin { get; init; }
}

/// <summary>A row of <c>car_images</c> (<c>SELECT *</c>).</summary>
public sealed record AdminCarImage
{
    public required string Id { get; init; }
    public required string CarId { get; init; }
    public required string Url { get; init; }
    public string? AltText { get; init; }
    public bool IsPrimary { get; init; }
    public int SortOrder { get; init; }
    public DateTime CreatedAt { get; init; }
}

/// <summary>The answer of <c>PATCH /admin/cars/:id/toggle</c>.</summary>
public sealed record CarAvailability
{
    public required string Id { get; init; }
    public bool IsAvailable { get; init; }
}

public sealed record NewCar
{
    public required string Brand { get; init; }
    public required string Model { get; init; }
    public int Year { get; init; }
    public required string Category { get; init; }
    public required string Fuel { get; init; }
    public required string Transmission { get; init; }
    public int Seats { get; init; }
    public int Doors { get; init; }
    public int? Horsepower { get; init; }
    public int? EngineCc { get; init; }
    public string? Color { get; init; }
    public string? LicensePlate { get; init; }
    public string? Vin { get; init; }
    public int Mileage { get; init; }
    public decimal PricePerDay { get; init; }
    public decimal? PricePerWeek { get; init; }
    public decimal Deposit { get; init; }
    public string? Description { get; init; }
    public IReadOnlyList<string> Features { get; init; } = [];
    public bool IsFeatured { get; init; }
    public string? HomeBranchId { get; init; }

    /// <summary>Express's slug: <c>`${brand}-${model}-${year}`.toLowerCase().replace(/[^a-z0-9]+/g, '-')</c>.</summary>
    public string Slug => CarSlug.From(Brand, Model, Year);
}

/// <summary>
/// The columns <c>PUT /admin/cars/:id</c> changes. Express writes each one with
/// <c>COALESCE(value, column)</c>, so a field that is not sent (or is null) keeps its value.
/// The VIN, slug and availability are not changed here. <see cref="HomeBranchId"/> is the
/// exception (ADR 16): sent as null or <c>""</c> it clears the home branch.
/// </summary>
public sealed record CarChanges
{
    public FieldChange<string> Brand { get; init; }
    public FieldChange<string> Model { get; init; }
    public FieldChange<int> Year { get; init; }
    public FieldChange<string> Category { get; init; }
    public FieldChange<string> Fuel { get; init; }
    public FieldChange<string> Transmission { get; init; }
    public FieldChange<int> Seats { get; init; }
    public FieldChange<int> Doors { get; init; }
    public FieldChange<int> Horsepower { get; init; }
    public FieldChange<int> EngineCc { get; init; }
    public FieldChange<string> Color { get; init; }
    public FieldChange<string> LicensePlate { get; init; }
    public FieldChange<int> Mileage { get; init; }
    public FieldChange<decimal> PricePerDay { get; init; }
    public FieldChange<decimal> PricePerWeek { get; init; }
    public FieldChange<decimal> Deposit { get; init; }
    public FieldChange<string> Description { get; init; }
    public FieldChange<IReadOnlyList<string>> Features { get; init; }
    public FieldChange<bool> IsFeatured { get; init; }
    public FieldChange<string?> HomeBranchId { get; init; }

    /// <summary>The changed columns and their values, in Express's column order.</summary>
    public IReadOnlyList<(string Column, object Value)> Columns()
    {
        var columns = new List<(string, object)>();
        Add("brand", Brand);
        Add("model", Model);
        Add("year", Year);
        Add("category", Category);
        Add("fuel", Fuel);
        Add("transmission", Transmission);
        Add("seats", Seats);
        Add("doors", Doors);
        Add("horsepower", Horsepower);
        Add("engine_cc", EngineCc);
        Add("color", Color);
        Add("license_plate", LicensePlate);
        Add("mileage", Mileage);
        Add("price_per_day", PricePerDay);
        Add("price_per_week", PricePerWeek);
        Add("deposit", Deposit);
        Add("description", Description);
        if (Features.IsSet)
        {
            columns.Add(("features", JsonSerializer.Serialize(Features.Value)));
        }

        Add("is_featured", IsFeatured);
        Add("home_branch_id", HomeBranchId);
        return columns;

        void Add<T>(string column, FieldChange<T> change)
        {
            if (change.IsSet)
            {
                columns.Add((column, change.Value!));
            }
        }
    }
}

public sealed record NewCarImage(string Url, string? AltText, bool IsPrimary);

public enum CarWriteStatus
{
    Saved,
    NotFound,
    DuplicateSlug,
    DuplicateLicensePlate,
    DuplicateVin,

    /// <summary>The home branch is not one of the company's (ADR 16).</summary>
    BranchNotFound,

    /// <summary>The home branch is closed; only an open branch can be chosen.</summary>
    BranchClosed,
}

public sealed record CarWrite(CarWriteStatus Status, AdminCar? Car = null);

public static class CarSlug
{
    public static string From(string brand, string model, int year)
    {
        ArgumentNullException.ThrowIfNull(brand);
        ArgumentNullException.ThrowIfNull(model);
        var text = $"{brand}-{model}-{year}".ToLowerInvariant();
        var slug = new StringBuilder(text.Length);
        var inRun = false;
        foreach (var c in text)
        {
            if (c is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
            {
                slug.Append(c);
                inRun = false;
            }
            else if (!inRun)
            {
                slug.Append('-');
                inRun = true;
            }
        }

        return slug.ToString();
    }
}

/// <summary>Reads the bodies of the <c>/admin/cars</c> writes.</summary>
public static class AdminCarRequest
{
    public const string UrlRequiredMessage = "URL is required";
    public const string HomeBranchMessage = "home_branch_id must be a branch id";

    public static readonly IReadOnlyList<string> Categories = ["economy", "compact", "sedan", "suv", "luxury", "van", "sports"];
    public static readonly IReadOnlyList<string> Fuels = ["petrol", "diesel", "hybrid", "electric"];
    public static readonly IReadOnlyList<string> Transmissions = ["manual", "automatic"];

    public const int MinYear = 1900;
    public const int MaxYear = 2100;

    private const int MaxNameLength = 100;
    private const int MaxColorLength = 50;
    private const int MaxPlateLength = 20;
    private const int MaxVinLength = 17;
    private const int MaxAltTextLength = 255;
    private const int MaxFeatures = 50;
    private const int MaxFeatureLength = 100;
    private const int MaxCount = 100;

    public static (NewCar? Car, string? Error) ReadNew(JsonElement body)
    {
        var reader = new BodyReader(body);
        var car = new NewCar
        {
            Brand = reader.RequiredText("brand", MaxNameLength)!,
            Model = reader.RequiredText("model", MaxNameLength)!,
            Year = reader.WholeNumber("year", MinYear, MaxYear),
            Category = reader.OneOf("category", Categories)!,
            Fuel = reader.OneOf("fuel", Fuels)!,
            Transmission = reader.OneOf("transmission", Transmissions)!,

            // `seats || 5`, `doors || 4`, `mileage || 0`, `deposit || 0`.
            Seats = Count(reader, "seats") ?? 5,
            Doors = Count(reader, "doors") ?? 4,
            Horsepower = reader.OptionalWholeNumber("horsepower", 0),
            EngineCc = reader.OptionalWholeNumber("engine_cc", 0),
            Color = reader.OptionalText("color", MaxColorLength),
            LicensePlate = reader.OptionalText("license_plate", MaxPlateLength),
            Vin = reader.OptionalText("vin", MaxVinLength),
            Mileage = reader.OptionalWholeNumber("mileage", 0) ?? 0,
            PricePerDay = reader.PositiveDecimal("price_per_day", BodyReader.MaxMoney),
            PricePerWeek = reader.OptionalAmount("price_per_week"),
            Deposit = reader.OptionalAmount("deposit") ?? 0,
            Description = reader.OptionalText("description", BodyReader.TextColumnBytes),
            Features = Features(reader, body) ?? [],
            IsFeatured = !reader.IsBlank("is_featured") && reader.Flag("is_featured"),
            HomeBranchId = reader.IsBlank("home_branch_id") ? null : BranchId(reader, body),
        };

        return reader.Error is null ? (car, null) : (null, reader.Error);
    }

    /// <summary>
    /// A field that is missing, null or <c>""</c> keeps its value, as <c>COALESCE</c> does in
    /// Express (which would write the empty text; the admin form sends <c>license_plate: ""</c>
    /// on every save, so that would wipe the plate).
    /// </summary>
    public static (CarChanges? Changes, string? Error) ReadChanges(JsonElement body)
    {
        var reader = new BodyReader(body);
        var changes = new CarChanges();
        bool Given(string key) => !reader.IsBlank(key);

        if (Given("brand")) changes = changes with { Brand = reader.RequiredText("brand", MaxNameLength)! };
        if (Given("model")) changes = changes with { Model = reader.RequiredText("model", MaxNameLength)! };
        if (Given("year")) changes = changes with { Year = reader.WholeNumber("year", MinYear, MaxYear) };
        if (Given("category")) changes = changes with { Category = reader.OneOf("category", Categories)! };
        if (Given("fuel")) changes = changes with { Fuel = reader.OneOf("fuel", Fuels)! };
        if (Given("transmission")) changes = changes with { Transmission = reader.OneOf("transmission", Transmissions)! };
        if (Given("seats")) changes = changes with { Seats = reader.WholeNumber("seats", 1, MaxCount) };
        if (Given("doors")) changes = changes with { Doors = reader.WholeNumber("doors", 1, MaxCount) };
        if (Given("horsepower")) changes = changes with { Horsepower = reader.WholeNumber("horsepower", 0) };
        if (Given("engine_cc")) changes = changes with { EngineCc = reader.WholeNumber("engine_cc", 0) };
        if (Given("color")) changes = changes with { Color = reader.RequiredText("color", MaxColorLength)! };
        if (Given("license_plate")) changes = changes with { LicensePlate = reader.RequiredText("license_plate", MaxPlateLength)! };
        if (Given("mileage")) changes = changes with { Mileage = reader.WholeNumber("mileage", 0) };
        if (Given("price_per_day")) changes = changes with { PricePerDay = reader.PositiveDecimal("price_per_day", BodyReader.MaxMoney) };
        if (Given("price_per_week")) changes = changes with { PricePerWeek = reader.OptionalAmount("price_per_week") ?? 0 };
        if (Given("deposit")) changes = changes with { Deposit = reader.OptionalAmount("deposit") ?? 0 };
        if (Given("description")) changes = changes with { Description = reader.RequiredText("description", BodyReader.TextColumnBytes)! };
        if (Features(reader, body) is { } features) changes = changes with { Features = new FieldChange<IReadOnlyList<string>>(true, features) };
        if (Given("is_featured")) changes = changes with { IsFeatured = reader.Flag("is_featured") };

        // Unlike the fields above, a home branch sent as null or "" is cleared (ADR 16).
        if (reader.Has("home_branch_id", out _))
        {
            changes = changes with { HomeBranchId = new FieldChange<string?>(true, reader.IsBlank("home_branch_id") ? null : BranchId(reader, body)) };
        }

        return reader.Error is null ? (changes, null) : (null, reader.Error);
    }

    public static (NewCarImage? Image, string? Error) ReadImage(JsonElement body)
    {
        var reader = new BodyReader(body);
        if (!reader.IsTruthy("url"))
        {
            return (null, UrlRequiredMessage);
        }

        var url = reader.RequiredText("url", ImageUrl.MaxLength);
        if (url is not null && !ImageUrl.IsAllowed(url))
        {
            reader.Fail<string>($"url {ImageUrl.Rule}");
        }

        var altText = reader.OptionalText("alt_text", MaxAltTextLength);
        return reader.Error is null ? (new NewCarImage(url!, altText, reader.IsTruthy("is_primary")), null) : (null, reader.Error);
    }

    /// <summary>A branch id: a UUID in text. Whether it is the company's branch is checked when written.</summary>
    private static string? BranchId(BodyReader reader, JsonElement body) =>
        body.GetProperty("home_branch_id") is { ValueKind: JsonValueKind.String } value
            && value.GetString() is { Length: 36 } id && Guid.TryParse(id, out _)
            ? id.ToLowerInvariant()
            : reader.Fail<string>(HomeBranchMessage);

    private static int? Count(BodyReader reader, string key) =>
        reader.IsTruthy(key) ? reader.WholeNumber(key, 1, MaxCount) : null;

    /// <summary>
    /// <c>features</c> as a list of text, or null when it is missing, null or false (Express keeps
    /// the column then). Express stores whatever is sent; anything but a list of short text is refused here.
    /// </summary>
    private static List<string>? Features(BodyReader reader, JsonElement body)
    {
        if (!body.TryGetProperty("features", out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.False)
        {
            return null;
        }

        const string message = "features must be a list of at most 50 texts of 1 to 100 characters";
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > MaxFeatures)
        {
            return reader.Fail<List<string>>(message);
        }

        var features = new List<string>(value.GetArrayLength());
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 and <= MaxFeatureLength } feature)
            {
                return reader.Fail<List<string>>(message);
            }

            features.Add(feature);
        }

        return features;
    }
}

/// <summary>Mirrors the car routes of <c>server/src/routes/admin.routes.js</c>.</summary>
public interface IAdminCarRepository
{
    /// <summary>The car with its images, or null.</summary>
    Task<AdminCar?> GetAsync(string tenantId, string id, CancellationToken cancellationToken);

    Task<CarWrite> CreateAsync(string tenantId, NewCar car, CancellationToken cancellationToken);

    Task<CarWrite> UpdateAsync(string tenantId, string id, CarChanges changes, CancellationToken cancellationToken);

    Task<bool> ExistsAsync(string tenantId, string id, CancellationToken cancellationToken);

    /// <summary>Sets <c>is_available = false</c>. False when there is no such car.</summary>
    Task<bool> DeactivateAsync(string tenantId, string id, CancellationToken cancellationToken);

    Task<CarAvailability?> ToggleAsync(string tenantId, string id, CancellationToken cancellationToken);

    /// <summary>Sets <c>is_available</c>. False when there is no such car.</summary>
    Task<bool> SetAvailableAsync(string tenantId, string id, bool available, CancellationToken cancellationToken);

    /// <summary>Adds the image last in the gallery. Null when there is no such car.</summary>
    Task<AdminCarImage?> AddImageAsync(string tenantId, string carId, NewCarImage image, CancellationToken cancellationToken);

    /// <summary>
    /// Adds uploaded images after the gallery, in one transaction; the first is primary when the
    /// car had none. Null when there is no such car.
    /// </summary>
    Task<IReadOnlyList<AdminCarImage>?> AddUploadedImagesAsync(string tenantId, string carId, IReadOnlyList<string> urls, CancellationToken cancellationToken);

    Task<bool> DeleteImageAsync(string tenantId, string carId, string imageId, CancellationToken cancellationToken);
}
