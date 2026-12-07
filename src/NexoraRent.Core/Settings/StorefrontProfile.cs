using System.Text.Json;

namespace NexoraRent.Core.Settings;

/// <summary>What a store shows about its company (ADR 25), read before the public profile is built.</summary>
/// <param name="TenantName">The company's name on the platform.</param>
/// <param name="BrandName">The name of the brand whose host the request came on; null without a host.</param>
/// <param name="Settings">The company's public settings only (<see cref="StorefrontProfile.Keys"/>), as stored JSON.</param>
public sealed record StorefrontSource(string TenantName, string? BrandName, IReadOnlyDictionary<string, string> Settings);

/// <summary>Reads what <see cref="StorefrontProfile"/> needs, for one company and brand.</summary>
public interface IStorefrontProfileRepository
{
    /// <summary>The company's name, its brand's name and its public settings; null for an unknown company.</summary>
    Task<StorefrontSource?> GetAsync(string tenantId, string? brandId, CancellationToken cancellationToken);
}

/// <summary>
/// A store's public profile (ADR 25): its name, tagline, about text, contact details, opening hours
/// and social links. Settings are free-form and some are internal, so only <see cref="Keys"/> are
/// ever read, and each value is checked: text is trimmed and capped, links must be <c>https:</c>,
/// an email needs an <c>@</c> and no spaces, a WhatsApp number 8 to 15 digits.
/// </summary>
public sealed record StorefrontProfile(
    string Name,
    string? Tagline,
    string? About,
    StorefrontContact Contact,
    StorefrontHours Hours,
    StorefrontSocial Social)
{
    public const string CompanyNameKey = "company_name";
    public const string TaglineKey = "storefront_tagline";
    public const string AboutKey = "storefront_about";

    public const int MaxTaglineLength = 160;
    public const int MaxAboutLength = 2_000;
    private const int MaxFieldLength = 200;

    /// <summary>The settings a store may show; every other setting stays private.</summary>
    public static IReadOnlyList<string> Keys { get; } =
    [
        CompanyNameKey, "company_phone", "company_email", "company_address", "company_city", "whatsapp",
        "working_hours_weekday", "working_hours_weekend", "facebook", "instagram", "tiktok", TaglineKey, AboutKey,
    ];

    /// <summary>
    /// The store's name is the company's <c>company_name</c> setting, which owners change on the
    /// settings page; else the name of the brand whose host the request came on; else the company's
    /// platform name. Brands have no settings of their own yet, so every brand of a company shows the
    /// same profile (ADR 25).
    /// </summary>
    public static StorefrontProfile From(StorefrontSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var settings = source.Settings;
        string? Text(string key, int max = MaxFieldLength) => TextOf(settings, key, max);

        return new StorefrontProfile(
            Name: Text(CompanyNameKey) ?? Clip(source.BrandName, MaxFieldLength) ?? Clip(source.TenantName, MaxFieldLength) ?? source.TenantName,
            Tagline: Text(TaglineKey, MaxTaglineLength),
            About: Text(AboutKey, MaxAboutLength),
            new StorefrontContact(
                Phone: Text("company_phone"),
                Email: Text("company_email") is { } email && email.Contains('@', StringComparison.Ordinal) && !email.Any(char.IsWhiteSpace) ? email : null,
                Address: Text("company_address"),
                City: Text("company_city"),
                WhatsApp: WhatsApp(Text("whatsapp"))),
            new StorefrontHours(Weekday: Text("working_hours_weekday"), Weekend: Text("working_hours_weekend")),
            new StorefrontSocial(
                Facebook: Https(Text("facebook")),
                Instagram: Https(Text("instagram")),
                TikTok: Https(Text("tiktok"))));
    }

    /// <summary>A setting stored as a JSON string, trimmed and capped; anything else is null.</summary>
    private static string? TextOf(IReadOnlyDictionary<string, string> settings, string key, int max)
    {
        if (!settings.TryGetValue(key, out var json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.String ? Clip(document.RootElement.GetString(), max) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Clip(string? value, int max)
    {
        var text = value?.Trim();
        return string.IsNullOrEmpty(text) ? null : text.Length <= max ? text : text[..max].TrimEnd();
    }

    /// <summary>An absolute <c>https:</c> URL, so a store can never link to <c>javascript:</c> or <c>data:</c>.</summary>
    private static string? Https(string? value) =>
        value is not null && Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? uri.ToString() : null;

    /// <summary>The digits of an international number, as wa.me links take them.</summary>
    private static string? WhatsApp(string? value)
    {
        var digits = value is null ? "" : new string(value.Where(char.IsAsciiDigit).ToArray());
        return digits.Length is >= 8 and <= 15 ? digits : null;
    }
}

/// <summary>How customers reach the store. <see cref="WhatsApp"/> is digits only.</summary>
public sealed record StorefrontContact(string? Phone, string? Email, string? Address, string? City, string? WhatsApp);

/// <summary>Opening hours as the company wrote them, for weekdays and weekends.</summary>
public sealed record StorefrontHours(string? Weekday, string? Weekend);

/// <summary>The company's social pages, <c>https:</c> only.</summary>
public sealed record StorefrontSocial(string? Facebook, string? Instagram, string? TikTok);
