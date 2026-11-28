using System.Text.Json;
using NexoraRent.Core.AdminOverview;
using NexoraRent.Core.Messages;
using NexoraRent.Core.Settings;

namespace NexoraRent.UnitTests;

public class ContactAndSettingsRequestTests
{
    [Fact]
    public void A_contact_message_empties_optional_text()
    {
        var (message, issues) = ContactRequest.Read(Parse("""{"name":"Arta","email":"arta@example.test","phone":"","subject":"","message":"Hello"}"""));

        Assert.Empty(issues);
        Assert.Equal(new NewContactMessage("Arta", "arta@example.test", null, null, "Hello"), message);
    }

    [Fact]
    public void Contact_issues_use_the_zod_messages_and_the_column_limits()
    {
        var (message, issues) = ContactRequest.Read(Parse($$"""{"name":"","email":"nope","phone":"{{new string('1', 31)}}","message":7}"""));

        Assert.Null(message);
        Assert.Equal(
            [
                new("name", "Too small: expected string to have >=1 characters"),
                new("email", "Invalid email address"),
                new("phone", "Too big: expected string to have <=30 characters"),
                new("message", "Invalid input: expected string, received number"),
            ],
            issues);
    }

    [Fact]
    public void A_contact_message_is_measured_in_bytes_like_its_text_column()
    {
        var fits = ContactRequest.Read(Parse($$"""{"name":"A","email":"a@example.test","message":"{{new string('a', 65_535)}}"}"""));
        Assert.Empty(fits.Issues);

        // 20,000 car emoji are 40,000 UTF-16 characters but 80,000 UTF-8 bytes.
        var emoji = string.Concat(Enumerable.Repeat(char.ConvertFromUtf32(0x1F697), 20_000));
        var (message, issues) = ContactRequest.Read(Parse($$"""{"name":"A","email":"a@example.test","message":"{{emoji}}"}"""));
        Assert.Null(message);
        Assert.Equal([new("message", "Too big: expected string to have <=65535 bytes")], issues);
    }

    [Fact]
    public void Settings_are_stored_as_javascript_would_stringify_them()
    {
        var (settings, error) = SettingsRequest.Read(Parse("""{"text":"Drenas ë <b>","number":12.50,"whole":3.0,"zero":-0,"tiny":1e-6,"huge":1E20,"list":[1, {"a" : null}],"flag":false}"""));

        Assert.Null(error);
        Assert.Equal(
            [
                new("text", "\"Drenas ë <b>\""),
                new("number", "12.5"),
                new("whole", "3"),
                new("zero", "0"),
                new("tiny", "0.000001"),
                new("huge", "100000000000000000000"),
                new("list", """[1,{"a":null}]"""),
                new("flag", "false"),
            ],
            settings);
    }

    [Fact]
    public void Settings_keys_and_values_are_bounded()
    {
        Assert.StartsWith("Setting keys must be 1 to 100", SettingsRequest.Read(Parse("""{"":1}""")).Error, StringComparison.Ordinal);
        Assert.StartsWith("Setting keys must be 1 to 100", SettingsRequest.Read(Parse($$"""{"{{new string('k', 101)}}":1}""")).Error, StringComparison.Ordinal);
        Assert.StartsWith("big must be at most", SettingsRequest.Read(Parse($$"""{"big":"{{new string('x', 70_000)}}"}""")).Error, StringComparison.Ordinal);

        var many = "{" + string.Join(",", Enumerable.Range(0, 101).Select(i => $"\"k{i}\":1")) + "}";
        Assert.StartsWith("At most 100 settings", SettingsRequest.Read(Parse(many)).Error, StringComparison.Ordinal);
        Assert.Empty(SettingsRequest.Read(Parse("{}")).Settings!);
    }

    [Theory]
    [InlineData("7d", "7 DAY")]
    [InlineData("30d", "30 DAY")]
    [InlineData("90d", "90 DAY")]
    [InlineData("12m", "12 MONTH")]
    [InlineData("1 DAY); DROP TABLE users; --", "12 MONTH")]
    [InlineData(null, "12 MONTH")]
    public void Revenue_periods_only_ever_become_constant_intervals(string? period, string interval)
    {
        Assert.Equal(interval, RevenuePeriods.Interval(period));
        Assert.True(RevenuePeriods.IsInterval(interval));
    }

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();
}
