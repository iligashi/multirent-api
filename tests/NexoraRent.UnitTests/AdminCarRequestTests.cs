using System.Text.Json;
using NexoraRent.Core;
using NexoraRent.Core.Cars;

namespace NexoraRent.UnitTests;

public class AdminCarRequestTests
{
    // What the admin CarForm sends for a new car with the optional fields left empty.
    private const string FormBody = """
        {"brand":"Škoda","model":"Octavia RS","year":2024,"category":"sedan","fuel":"petrol","transmission":"manual",
         "seats":5,"doors":4,"horsepower":"","engine_cc":"","color":"","license_plate":"","mileage":0,
         "price_per_day":"45.50","price_per_week":null,"deposit":0,"description":"","features":["GPS","Bluetooth"],"is_featured":false}
        """;

    [Fact]
    public void A_car_from_the_admin_form_reads_empty_fields_as_none()
    {
        var (car, error) = AdminCarRequest.ReadNew(Parse(FormBody));

        Assert.Null(error);
        Assert.NotNull(car);
        Assert.Equal(("Škoda", "Octavia RS", 2024, "sedan"), (car.Brand, car.Model, car.Year, car.Category));
        Assert.Null(car.Horsepower);
        Assert.Null(car.EngineCc);
        Assert.Null(car.Color);
        Assert.Null(car.LicensePlate); // not "", which a second car would collide with on the unique key
        Assert.Equal(45.50m, car.PricePerDay);
        Assert.Null(car.PricePerWeek);
        Assert.Equal(["GPS", "Bluetooth"], car.Features);
        Assert.False(car.IsFeatured);
    }

    [Fact]
    public void Missing_counts_and_money_take_the_express_defaults()
    {
        var (car, error) = AdminCarRequest.ReadNew(Parse(
            """{"brand":"Fiat","model":"500","year":"2020","category":"economy","fuel":"petrol","transmission":"manual","price_per_day":20,"seats":0}"""));

        Assert.Null(error);
        Assert.Equal((5, 4, 0, 0m), (car!.Seats, car.Doors, car.Mileage, car.Deposit));
        Assert.Equal(2020, car.Year);
        Assert.Empty(car.Features);
    }

    [Theory]
    [InlineData("Škoda", "Octavia RS", 2024, "-koda-octavia-rs-2024")]
    [InlineData("BMW", "X5 (G05)", 2021, "bmw-x5-g05-2021")]
    [InlineData("Mercedes-Benz", "C 200", 2019, "mercedes-benz-c-200-2019")]
    public void The_slug_is_built_as_express_builds_it(string brand, string model, int year, string slug) =>
        Assert.Equal(slug, CarSlug.From(brand, model, year));

    [Theory]
    [InlineData("brand", "\"\"", "brand must be text")]
    [InlineData("year", "1800", "year must be from 1900")]
    [InlineData("category", "\"truck\"", "category must be one of")]
    [InlineData("price_per_day", "0", "price_per_day must be a number above 0")]
    [InlineData("license_plate", "\"ABCDEFGHIJKLMNOPQRSTU\"", "license_plate must be text of at most 20")]
    [InlineData("vin", "\"123456789012345678\"", "vin must be text of at most 17")]
    [InlineData("features", "\"GPS\"", "features must be a list")]
    [InlineData("features", "[1]", "features must be a list")]
    [InlineData("is_featured", "\"yes\"", "is_featured must be true or false")]
    [InlineData("seats", "-1", "seats must be from 1")]
    public void Bad_cars_are_rejected(string field, string value, string message)
    {
        var body = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(FormBody)!;
        body[field] = Parse(value);

        var (car, error) = AdminCarRequest.ReadNew(JsonSerializer.SerializeToElement(body));

        Assert.Null(car);
        Assert.StartsWith(message, error, StringComparison.Ordinal);
    }

    [Fact]
    public void Changes_skip_missing_null_and_empty_fields_like_coalesce()
    {
        var (changes, error) = AdminCarRequest.ReadChanges(Parse(
            """{"brand":"Skoda","license_plate":"","color":null,"price_per_day":"50","features":[],"is_featured":false,"vin":"IGNORED"}"""));

        Assert.Null(error);
        Assert.Equal(
            [("brand", (object)"Skoda"), ("price_per_day", 50m), ("features", "[]"), ("is_featured", false)],
            changes!.Columns());
    }

    [Fact]
    public void An_empty_change_is_allowed_and_changes_nothing()
    {
        var (changes, error) = AdminCarRequest.ReadChanges(Parse("{}"));

        Assert.Null(error);
        Assert.Empty(changes!.Columns());
    }

    [Theory]
    [InlineData("""{"year":"soon"}""", "year must be a whole number")]
    [InlineData("""{"fuel":"coal"}""", "fuel must be one of")]
    [InlineData("""{"deposit":-1}""", "deposit must be a number from 0")]
    public void Bad_changes_are_rejected(string body, string message) =>
        Assert.StartsWith(message, AdminCarRequest.ReadChanges(Parse(body)).Error, StringComparison.Ordinal);

    [Fact]
    public void An_image_needs_a_url()
    {
        Assert.Equal(AdminCarRequest.UrlRequiredMessage, AdminCarRequest.ReadImage(Parse("{}")).Error);
        Assert.Equal(AdminCarRequest.UrlRequiredMessage, AdminCarRequest.ReadImage(Parse("""{"url":""}""")).Error);

        var (image, error) = AdminCarRequest.ReadImage(Parse("""{"url":"https://cdn.example.com/a.webp","alt_text":"","is_primary":1}"""));
        Assert.Null(error);
        Assert.Equal(new NewCarImage("https://cdn.example.com/a.webp", null, true), image);
    }

    [Theory]
    [InlineData("https://cdn.example.com/cars/a.webp", true)]
    [InlineData("http://localhost:4000/uploads/a.webp", true)]
    [InlineData("/uploads/a.webp", true)]
    [InlineData("//evil.example.com/a.webp", false)]
    [InlineData("/\\evil.example.com", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("data:image/png;base64,AAAA", false)]
    [InlineData("ftp://example.com/a.webp", false)]
    [InlineData("https://example.com/a b.webp", false)]
    [InlineData("uploads/a.webp", false)]
    public void Image_urls_must_be_http_or_a_site_path(string url, bool allowed) =>
        Assert.Equal(allowed, ImageUrl.IsAllowed(url));

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();
}
