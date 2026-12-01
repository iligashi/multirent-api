using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace NexoraRent.Api.Auth;

/// <summary>
/// Whether a request really came through the Next.js edge, which passes the storefront host in
/// <c>X-Nexora-Host</c> (docs/adr/0005-tenant-resolution.md). The Railway URL is public, so the
/// host header is believed only together with <c>X-Nexora-Edge-Key</c>, a secret shared by the
/// edge and this API (<c>STOREFRONT_EDGE_KEY</c>).
/// <para>
/// <c>STOREFRONT_REQUIRE_HOST=true</c> closes the transitional path: without it, a storefront
/// request with no host belongs to the initial tenant, as before host resolution existed. Turn it
/// on once the edge sends the host on every request.
/// </para>
/// </summary>
internal sealed partial class StorefrontEdge
{
    public const string HostHeader = "X-Nexora-Host";
    public const string KeyHeader = "X-Nexora-Edge-Key";
    private const int MinimumLength = 32;

    private readonly byte[]? keyHash;

    private StorefrontEdge(string? key, bool requireHost)
    {
        keyHash = string.IsNullOrEmpty(key) ? null : SHA256.HashData(Encoding.UTF8.GetBytes(key));
        RequireHost = requireHost;
    }

    /// <summary>A storefront request without a trusted host is refused instead of falling back.</summary>
    public bool RequireHost { get; }

    public static StorefrontEdge Load(IConfiguration configuration)
    {
        var key = configuration["STOREFRONT_EDGE_KEY"] ?? configuration["Storefront:EdgeKey"];
        var requireHost = (configuration["STOREFRONT_REQUIRE_HOST"] ?? configuration["Storefront:RequireHost"] ?? "false") switch
        {
            "true" => true,
            "false" => false,
            var other => throw new InvalidOperationException($"STOREFRONT_REQUIRE_HOST must be true or false, not '{other}'."),
        };

        // A weak key is refused in every environment: it would make the host header forgeable.
        if (!string.IsNullOrEmpty(key) && (key.Length < MinimumLength || Placeholder().IsMatch(key)))
        {
            throw new InvalidOperationException($"STOREFRONT_EDGE_KEY must be at least {MinimumLength} characters and not a placeholder.");
        }

        if (requireHost && string.IsNullOrEmpty(key))
        {
            throw new InvalidOperationException("STOREFRONT_REQUIRE_HOST needs STOREFRONT_EDGE_KEY.");
        }

        return new StorefrontEdge(key, requireHost);
    }

    /// <summary>True when the presented key equals the configured one; constant time, and always false without a key.</summary>
    public bool Trusts(string? presented) =>
        keyHash is not null && !string.IsNullOrEmpty(presented)
        && CryptographicOperations.FixedTimeEquals(keyHash, SHA256.HashData(Encoding.UTF8.GetBytes(presented)));

    [GeneratedRegex("change.?me|your_|example|placeholder", RegexOptions.IgnoreCase)]
    private static partial Regex Placeholder();
}
