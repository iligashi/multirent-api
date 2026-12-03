using System.Globalization;
using NexoraRent.Infrastructure.Data;
using NexoraRent.Infrastructure.Uploads;

namespace NexoraRent.Api.Http;

/// <summary>
/// Lets this API read the same flat environment variables as the Express API
/// (DB_HOST, JWT_SECRET, CLIENT_URL, ...) so both services can run from one
/// shared Railway configuration while routes are migrated.
/// </summary>
internal static class LegacyEnvironment
{
    public static void ApplyDatabase(IConfiguration configuration, DatabaseOptions options)
    {
        options.Host = configuration["DB_HOST"] ?? options.Host;
        options.Name = configuration["DB_NAME"] ?? options.Name;
        options.User = configuration["DB_USER"] ?? options.User;
        options.Password = configuration["DB_PASSWORD"] ?? options.Password;

        if (uint.TryParse(configuration["DB_PORT"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var port))
        {
            options.Port = port;
        }
    }

    /// <summary>
    /// OBJECT_STORAGE_* as in Express's <c>config.js</c>. Like Express, object storage is used in
    /// production and a local folder otherwise; IMAGE_STORAGE (<c>object</c> or <c>local</c>) overrides
    /// that. UPLOADS_DIR is the local folder (default <c>uploads</c> in the content root); the
    /// nexorarent dev script points it at that repo's <c>uploads/</c>, which Next.js forwards
    /// <c>/uploads</c> to.
    /// </summary>
    public static void ApplyImageStorage(IConfiguration configuration, IHostEnvironment environment, ImageStorageOptions options)
    {
        options.UseObjectStorage = configuration["IMAGE_STORAGE"] switch
        {
            null or "" => environment.IsProduction(),
            "object" => true,
            "local" => false,
            var other => throw new InvalidOperationException($"IMAGE_STORAGE must be object or local, not '{other}'."),
        };
        options.Bucket = configuration["OBJECT_STORAGE_BUCKET"] ?? options.Bucket;
        options.Region = configuration["OBJECT_STORAGE_REGION"] ?? options.Region;
        options.Endpoint = configuration["OBJECT_STORAGE_ENDPOINT"] ?? options.Endpoint;
        options.PublicUrl = configuration["OBJECT_STORAGE_PUBLIC_URL"] ?? options.PublicUrl;
        options.ForcePathStyle = (configuration["OBJECT_STORAGE_FORCE_PATH_STYLE"] ?? (options.ForcePathStyle ? "true" : "false")) switch
        {
            "true" => true,
            "false" => false,
            var other => throw new InvalidOperationException($"OBJECT_STORAGE_FORCE_PATH_STYLE must be true or false, not '{other}'."),
        };
        options.LocalDirectory = Path.GetFullPath(configuration["UPLOADS_DIR"] ?? options.LocalDirectory, environment.ContentRootPath);
    }

    /// <summary>
    /// DOCUMENT_STORAGE_BUCKET, the private bucket for document scans (ADR 15), used whenever images
    /// use object storage; DOCUMENT_STORAGE_DIR is the local folder otherwise (default
    /// <c>private-documents</c> in the content root), which nothing serves.
    /// </summary>
    public static void ApplyDocumentStorage(IConfiguration configuration, IHostEnvironment environment, DocumentStorageOptions options)
    {
        options.Bucket = configuration["DOCUMENT_STORAGE_BUCKET"] ?? options.Bucket;
        options.LocalDirectory = Path.GetFullPath(configuration["DOCUMENT_STORAGE_DIR"] ?? options.LocalDirectory, environment.ContentRootPath);
    }

    public static string? JwtSecret(IConfiguration configuration) =>
        configuration["JWT_SECRET"] ?? configuration["Jwt:Secret"];

    public static string? JwtRefreshSecret(IConfiguration configuration) =>
        configuration["JWT_REFRESH_SECRET"] ?? configuration["Jwt:RefreshSecret"];

    /// <summary>COOKIE_SAME_SITE (lax, strict or none), default lax, like <c>refreshCookieOptions</c> in Express.</summary>
    public static SameSiteMode CookieSameSite(IConfiguration configuration) =>
        (configuration["COOKIE_SAME_SITE"] ?? "lax") switch
        {
            "lax" => SameSiteMode.Lax,
            "strict" => SameSiteMode.Strict,
            "none" => SameSiteMode.None,
            var other => throw new InvalidOperationException($"COOKIE_SAME_SITE must be lax, strict or none, not '{other}'."),
        };

    public static IReadOnlyList<string> ClientOrigins(IConfiguration configuration) =>
        (configuration["CLIENT_URL"] ?? configuration["Cors:ClientUrl"] ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
