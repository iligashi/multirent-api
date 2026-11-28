using System.Text.Json;
using NexoraRent.Core.Maintenance;

namespace NexoraRent.UnitTests;

public class MaintenanceRequestTests
{
    [Fact]
    public void A_new_type_treats_zero_intervals_and_empty_text_as_none()
    {
        var (type, error) = MaintenanceRequest.ReadNewType(Parse("""{"name":"Oil","description":"","interval_days":"90","interval_km":0}"""));

        Assert.Null(error);
        Assert.Equal(new NewMaintenanceType("Oil", null, 90, null), type);
    }

    [Fact]
    public void A_zero_interval_sent_as_text_is_no_interval_too()
    {
        var (type, error) = MaintenanceRequest.ReadNewType(Parse("""{"name":"Oil","interval_days":"0","interval_km":"0"}"""));

        Assert.Null(error);
        Assert.Equal(new NewMaintenanceType("Oil", null, null, null), type);
    }

    [Theory]
    [InlineData("{}", MaintenanceRequest.TypeNameRequiredMessage)]
    [InlineData("""{"name":""}""", MaintenanceRequest.TypeNameRequiredMessage)]
    [InlineData("""{"name":7}""", "name must be text")]
    [InlineData("""{"name":"Oil","interval_days":"often"}""", "interval_days must be a whole number")]
    [InlineData("""{"name":"Oil","interval_km":-5}""", "interval_km must be from 0")]
    public void Bad_types_are_rejected(string body, string message)
    {
        var (type, error) = MaintenanceRequest.ReadNewType(Parse(body));

        Assert.Null(type);
        Assert.StartsWith(message, error, StringComparison.Ordinal);
    }

    [Fact]
    public void Type_changes_can_clear_intervals_but_not_the_name()
    {
        var (changes, error) = MaintenanceRequest.ReadTypeChanges(Parse("""{"interval_days":null,"description":""}"""));
        Assert.Null(error);
        Assert.Equal(new MaintenanceTypeChanges { IntervalDays = (int?)null, Description = "" }, changes);

        Assert.StartsWith("name must be text", MaintenanceRequest.ReadTypeChanges(Parse("""{"name":null}""")).Error, StringComparison.Ordinal);
        Assert.Equal(MaintenanceRequest.NoFieldsMessage, MaintenanceRequest.ReadTypeChanges(Parse("{}")).Error);
    }

    [Fact]
    public void A_new_record_reads_its_date_and_empties_optional_text()
    {
        var (record, error) = MaintenanceRequest.ReadNewRecord(Parse("""{"car_id":"c1","maintenance_type_id":"t1","scheduled_date":"2026-12-01","vendor":""}"""));

        Assert.Null(error);
        Assert.Equal(new NewMaintenanceRecord("c1", "t1", new DateOnly(2026, 12, 1), null, null), record);
    }

    [Theory]
    [InlineData("""{"car_id":"c1","scheduled_date":"2026-12-01"}""", MaintenanceRequest.RecordRequiredMessage)]
    [InlineData("""{"car_id":"c1","maintenance_type_id":"t1","scheduled_date":"tomorrow"}""", "scheduled_date must be a date")]
    [InlineData("""{"car_id":"c1","maintenance_type_id":1,"scheduled_date":"2026-12-01"}""", "maintenance_type_id must be text")]
    public void Bad_records_are_rejected(string body, string message)
    {
        var (record, error) = MaintenanceRequest.ReadNewRecord(Parse(body));

        Assert.Null(record);
        Assert.StartsWith(message, error, StringComparison.Ordinal);
    }

    [Fact]
    public void Record_changes_accept_numeric_text_and_null_clears()
    {
        var (changes, error) = MaintenanceRequest.ReadRecordChanges(Parse("""{"cost":"45.5","mileage_at_service":"12000","vendor":null,"status":"in_progress"}"""));

        Assert.Null(error);
        Assert.Equal(new MaintenanceRecordChanges { Cost = 45.5m, MileageAtService = 12000, Vendor = (string?)null, Status = "in_progress" }, changes);
    }

    [Theory]
    [InlineData("{}", MaintenanceRequest.NoFieldsMessage)]
    [InlineData("""{"status":"done"}""", "status must be one of")]
    [InlineData("""{"cost":-1}""", "cost must be a number from 0")]
    [InlineData("""{"mileage_at_service":1.5}""", "mileage_at_service must be a whole number")]
    [InlineData("""{"car_id":null}""", "car_id must be text")]
    public void Bad_record_changes_are_rejected(string body, string message)
    {
        var (changes, error) = MaintenanceRequest.ReadRecordChanges(Parse(body));

        Assert.Null(changes);
        Assert.StartsWith(message, error, StringComparison.Ordinal);
    }

    [Fact]
    public void A_completion_needs_nothing_and_checks_what_it_gets()
    {
        Assert.Equal(new MaintenanceCompletion(default, default), MaintenanceRequest.ReadCompletion(Parse("{}")).Completion);
        Assert.Equal(new MaintenanceCompletion(120m, (int?)null), MaintenanceRequest.ReadCompletion(Parse("""{"cost":120,"mileage_at_service":null}""")).Completion);
        Assert.StartsWith("cost must be a number", MaintenanceRequest.ReadCompletion(Parse("""{"cost":"free"}""")).Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Text_columns_are_measured_in_bytes()
    {
        var emoji = string.Concat(Enumerable.Repeat(char.ConvertFromUtf32(0x1F697), 20_000));
        var (record, error) = MaintenanceRequest.ReadNewRecord(Parse($$"""{"car_id":"c1","maintenance_type_id":"t1","scheduled_date":"2026-12-01","notes":"{{emoji}}"}"""));

        Assert.Null(record);
        Assert.Equal("notes must be text of at most 65535 bytes", error);
    }

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();
}
