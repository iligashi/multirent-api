using NexoraRent.Core.Settings;

namespace NexoraRent.UnitTests;

/// <summary>A store's public profile (ADR 25): only public settings, each value checked.</summary>
public class StorefrontProfileTests
{
    private static StorefrontProfile Profile(Dictionary<string, string> settings, string? brand = "Brand", string tenant = "Tenant") =>
        StorefrontProfile.From(new StorefrontSource(tenant, brand, settings));

    [Fact]
    public void The_name_is_the_company_setting_then_the_brand_then_the_platform_name()
    {
        Assert.Equal("Arta Rent", Profile(new() { ["company_name"] = "\"  Arta Rent \"" }).Name);
        Assert.Equal("Brand", Profile([]).Name);
        Assert.Equal("Tenant", Profile([], brand: null).Name);
        Assert.Equal("Brand", Profile(new() { ["company_name"] = "\"   \"" }).Name);
    }

    [Fact]
    public void Contact_details_hours_and_text_come_from_the_settings()
    {
        var profile = Profile(new()
        {
            ["company_phone"] = "\"+383 44 555 666\"",
            ["company_email"] = "\"hello@arta.example\"",
            ["company_address"] = "\"Rruga e Qendrës 1\"",
            ["company_city"] = "\"Peja\"",
            ["whatsapp"] = "\"+383 (44) 555-666\"",
            ["working_hours_weekday"] = "\"08:00 - 20:00\"",
            ["working_hours_weekend"] = "\"10:00 - 16:00\"",
            ["storefront_tagline"] = "\"Cars for the mountains\"",
            ["storefront_about"] = "\"A family company since 2015.\"",
        });

        Assert.Equal(new StorefrontContact("+383 44 555 666", "hello@arta.example", "Rruga e Qendrës 1", "Peja", "38344555666"), profile.Contact);
        Assert.Equal(new StorefrontHours("08:00 - 20:00", "10:00 - 16:00"), profile.Hours);
        Assert.Equal("Cars for the mountains", profile.Tagline);
        Assert.Equal("A family company since 2015.", profile.About);
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html,hi")]
    [InlineData("http://facebook.com/arta")]
    [InlineData("facebook.com/arta")]
    public void Social_links_must_be_https(string link)
    {
        Assert.Null(Profile(new() { ["facebook"] = $"\"{link}\"" }).Social.Facebook);
        Assert.Equal("https://facebook.com/arta", Profile(new() { ["facebook"] = "\"https://facebook.com/arta\"" }).Social.Facebook);
    }

    [Theory]
    [InlineData("\"not an email\"")]
    [InlineData("\"no-at-sign\"")]
    [InlineData("42")]
    [InlineData("{\"email\":\"a@b.c\"}")]
    [InlineData("not json")]
    public void Values_that_are_not_valid_text_are_left_out(string json) =>
        Assert.Null(Profile(new() { ["company_email"] = json }).Contact.Email);

    [Theory]
    [InlineData("\"1234567\"")]
    [InlineData("\"1234567890123456\"")]
    [InlineData("\"call us\"")]
    public void A_whatsapp_number_needs_8_to_15_digits(string json) =>
        Assert.Null(Profile(new() { ["whatsapp"] = json }).Contact.WhatsApp);

    [Fact]
    public void Long_text_is_capped()
    {
        var profile = Profile(new()
        {
            ["storefront_tagline"] = $"\"{new string('t', 500)}\"",
            ["storefront_about"] = $"\"{new string('a', 5_000)}\"",
        });

        Assert.Equal(StorefrontProfile.MaxTaglineLength, profile.Tagline!.Length);
        Assert.Equal(StorefrontProfile.MaxAboutLength, profile.About!.Length);
    }

    [Fact]
    public void Only_public_settings_are_read()
    {
        Assert.DoesNotContain("turnaround_minutes", StorefrontProfile.Keys);
        Assert.DoesNotContain("document_scans_enabled", StorefrontProfile.Keys);
        Assert.Contains("company_name", StorefrontProfile.Keys);
        Assert.Contains("storefront_about", StorefrontProfile.Keys);
    }
}
