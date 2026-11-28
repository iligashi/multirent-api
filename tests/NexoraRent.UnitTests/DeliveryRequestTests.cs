using System.Text.Json;
using NexoraRent.Core.Deliveries;

namespace NexoraRent.UnitTests;

public class DeliveryRequestTests
{
    [Fact]
    public void A_new_delivery_rounds_coordinates_and_empties_optional_values()
    {
        var (delivery, error) = DeliveryRequest.ReadNew(Parse(
            """{"reservation_id":"r1","driver_id":"d1","type":"return_pickup","destination_lat":"42.123456789","destination_lng":0,"destination_address":"","notes":"Gate 2"}"""));

        Assert.Null(error);
        Assert.Equal(new NewDelivery("r1", "d1", "return_pickup", 42.1234568m, null, null, "Gate 2"), delivery);
    }

    [Theory]
    [InlineData("{}", DeliveryRequest.RequiredMessage)]
    [InlineData("""{"reservation_id":"r1","driver_id":"d1"}""", DeliveryRequest.RequiredMessage)]
    [InlineData("""{"reservation_id":"r1","driver_id":"d1","type":"courier"}""", "type must be one of")]
    [InlineData("""{"reservation_id":"r1","driver_id":"d1","type":"delivery","destination_lat":91}""", "destination_lat must be a number from -90 to 90")]
    [InlineData("""{"reservation_id":"r1","driver_id":"d1","type":"delivery","destination_lng":"east"}""", "destination_lng must be a number")]
    [InlineData("""{"reservation_id":["r1"],"driver_id":"d1","type":"delivery"}""", "reservation_id must be text")]
    public void Bad_deliveries_are_rejected(string body, string message)
    {
        var (delivery, error) = DeliveryRequest.ReadNew(Parse(body));

        Assert.Null(delivery);
        Assert.StartsWith(message, error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"status":"en_route"}""", "en_route")]
    [InlineData("""{"status":"lost"}""", null)]
    [InlineData("""{"status":["completed"]}""", null)]
    [InlineData("{}", null)]
    public void Only_known_statuses_are_read(string body, string? expected) =>
        Assert.Equal(expected, DeliveryRequest.ReadStatus(Parse(body)));

    [Fact]
    public void A_location_needs_non_zero_coordinates_in_range()
    {
        Assert.Equal(new NewDriverLocation(42.5m, 21.25m, 35.5m, null), DeliveryRequest.ReadLocation(Parse("""{"lat":"42.5","lng":21.25,"speed":35.5,"heading":0}""")).Location);
        Assert.Equal(DeliveryRequest.LocationRequiredMessage, DeliveryRequest.ReadLocation(Parse("""{"lat":0,"lng":21}""")).Error);
        Assert.StartsWith("lng must be a number from -180 to 180", DeliveryRequest.ReadLocation(Parse("""{"lat":42,"lng":181}""")).Error, StringComparison.Ordinal);
        Assert.StartsWith("heading must be a number from 0 to 360", DeliveryRequest.ReadLocation(Parse("""{"lat":42,"lng":21,"heading":400}""")).Error, StringComparison.Ordinal);
        Assert.StartsWith("speed must be a number from 0", DeliveryRequest.ReadLocation(Parse("""{"lat":42,"lng":21,"speed":-3}""")).Error, StringComparison.Ordinal);
    }

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();
}
