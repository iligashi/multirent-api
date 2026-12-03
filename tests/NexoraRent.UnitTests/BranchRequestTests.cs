using System.Text.Json;
using NexoraRent.Core.Catalog;

namespace NexoraRent.UnitTests;

/// <summary>The body of <c>POST</c> and <c>PUT /admin/branches</c> (ADR 14).</summary>
public class BranchRequestTests
{
    [Fact]
    public void A_new_branch_is_trimmed_rounded_and_open_unless_told_otherwise()
    {
        var (fields, error) = BranchRequest.Read(Parse(
            """{"name":"  Airport ","address":"","city":" Pristina ","lat":"42.572777777","lng":21.0358}"""), isCreate: true);

        Assert.Null(error);
        Assert.Equal(new BranchFields("Airport", null, "Pristina", 42.5727778m, 21.0358m, true), fields);
    }

    [Fact]
    public void Zero_is_a_coordinate_and_blank_is_none()
    {
        Assert.Equal((0m, 0m), Coordinates("""{"name":"Null Island","lat":0,"lng":"0"}"""));
        Assert.Equal((null, null), Coordinates("""{"name":"Downtown","lat":"","lng":null}"""));

        static (decimal?, decimal?) Coordinates(string body)
        {
            var (fields, _) = BranchRequest.Read(Parse(body), isCreate: true);
            return (fields!.Lat, fields.Lng);
        }
    }

    [Fact]
    public void A_replace_must_say_whether_the_branch_is_open()
    {
        Assert.Equal("is_active must be true or false", BranchRequest.Read(Parse("""{"name":"Airport"}"""), isCreate: false).Error);
        Assert.False(BranchRequest.Read(Parse("""{"name":"Airport","is_active":false}"""), isCreate: false).Fields!.IsActive);
        Assert.False(BranchRequest.Read(Parse("""{"name":"Airport","is_active":false}"""), isCreate: true).Fields!.IsActive);
    }

    [Theory]
    [InlineData("{}", "name must be text of 1 to 200 characters")]
    [InlineData("""{"name":"   "}""", "name must be text of 1 to 200 characters")]
    [InlineData("""{"name":["Airport"]}""", "name must be text of 1 to 200 characters")]
    [InlineData("""{"name":"Airport","city":42}""", "city must be text of at most 100 characters")]
    [InlineData("""{"name":"Airport","lat":90.5,"lng":0}""", "lat must be a number from -90 to 90")]
    [InlineData("""{"name":"Airport","lat":0,"lng":-181}""", "lng must be a number from -180 to 180")]
    [InlineData("""{"name":"Airport","lat":"north","lng":0}""", "lat must be a number from -90 to 90")]
    [InlineData("""{"name":"Airport","lat":42}""", BranchRequest.CoordinatesMessage)]
    [InlineData("""{"name":"Airport","is_active":"yes"}""", "is_active must be true or false")]
    public void Bad_branches_are_rejected(string body, string message)
    {
        var (fields, error) = BranchRequest.Read(Parse(body), isCreate: true);

        Assert.Null(fields);
        Assert.Equal(message, error);
    }

    [Fact]
    public void Names_and_cities_longer_than_their_columns_are_rejected()
    {
        var longName = JsonSerializer.Serialize(new { name = new string('a', 201) });
        var longCity = JsonSerializer.Serialize(new { name = "Airport", city = new string('a', 101) });

        Assert.Equal("name must be text of 1 to 200 characters", BranchRequest.Read(Parse(longName), isCreate: true).Error);
        Assert.Equal("city must be text of at most 100 characters", BranchRequest.Read(Parse(longCity), isCreate: true).Error);
    }

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement;
}
