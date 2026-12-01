namespace NexoraRent.Core.Tenancy;

/// <summary>The tenant and brand a storefront host belongs to (docs/adr/0005-tenant-resolution.md).</summary>
public sealed record StorefrontTenant(string TenantId, string BrandId);

public interface IStorefrontRepository
{
    /// <summary>
    /// The storefront of a normalized host: a verified <c>tenant_domains</c> row whose tenant is
    /// trial or active and whose brand is active; null otherwise.
    /// </summary>
    Task<StorefrontTenant?> FindByHostAsync(string host, CancellationToken cancellationToken);
}

public static class StorefrontHost
{
    private const int MaxLength = 253;

    /// <summary>
    /// A host as <c>tenant_domains.host</c> stores it: lower case, without port or trailing dot.
    /// Null for anything that is not a plain DNS name (IP literals, user info, paths, odd characters).
    /// </summary>
    public static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var host = value.Trim().ToLowerInvariant();
        var colon = host.IndexOf(':', StringComparison.Ordinal);
        if (colon >= 0)
        {
            var port = host[(colon + 1)..];
            if (port.Length is 0 or > 5 || !port.All(char.IsAsciiDigit))
            {
                return null;
            }

            host = host[..colon];
        }

        host = host.TrimEnd('.');
        if (host.Length is 0 or > MaxLength)
        {
            return null;
        }

        foreach (var label in host.Split('.'))
        {
            if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-'
                || !label.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-'))
            {
                return null;
            }
        }

        return host;
    }
}
