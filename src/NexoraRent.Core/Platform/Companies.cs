using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NexoraRent.Core.Users;
using NexoraRent.Core.Validation;

namespace NexoraRent.Core.Platform;

/// <summary>Tenant and brand slugs, which are also storefront subdomains (ADR 5).</summary>
public static class TenantSlugs
{
    public const int MaxLength = 63;

    /// <summary>Every new company's first storefront is <c>{slug}.nexorarent.com</c> (ADR 5).</summary>
    public const string PlatformDomain = "nexorarent.com";

    /// <summary>Subdomains that can never be a tenant or brand slug.</summary>
    public static IReadOnlySet<string> Reserved { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "app", "api", "www", "admin", "platform", "status", "mail", "smtp", "static", "assets",
        "cdn", "help", "support", "docs", "blog", "dev", "staging", "test", "localhost",
    };

    /// <summary>
    /// Lowercase ASCII letters, digits and single hyphens, neither first nor last, at most 63
    /// characters and not reserved. No "--", so no punycode (<c>xn--</c>) look-alikes.
    /// </summary>
    public static bool IsValid(string slug)
    {
        if (slug.Length is 0 or > MaxLength || slug[0] == '-' || slug[^1] == '-' || slug.Contains("--", StringComparison.Ordinal))
        {
            return false;
        }

        return slug.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-') && !Reserved.Contains(slug);
    }

    public static string PlatformHost(string slug) => $"{slug}.{PlatformDomain}";
}

/// <summary>
/// Owner invitations (ADR 9): the token is shown once and only its SHA-256 hash is stored; it
/// expires after <see cref="Lifetime"/> and can be accepted once.
/// </summary>
public static class OwnerInvitationTokens
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);

    public static string Create() => Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    public static string Hash(string token) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

public static class TenantStatuses
{
    public const string Trial = "trial";
    public const string Active = "active";
    public const string Suspended = "suspended";
    public const string Closed = "closed";

    /// <summary>The statuses that are served: staff sign in, the stores are open (ADR 5).</summary>
    public static IReadOnlyList<string> Open { get; } = [Trial, Active];
}

/// <summary>A lifecycle step of ADR 9: the statuses it starts from, the status it sets, and its audit action.</summary>
public sealed record TenantTransition(string Action, IReadOnlyList<string> From, string To, string Permission)
{
    public static readonly TenantTransition Activate = new("tenant.activate", [TenantStatuses.Trial], TenantStatuses.Active, PlatformPermissions.TenantsStatus);

    public static readonly TenantTransition Suspend = new("tenant.suspend", TenantStatuses.Open, TenantStatuses.Suspended, PlatformPermissions.TenantsStatus);

    public static readonly TenantTransition Reopen = new("tenant.reopen", [TenantStatuses.Suspended], TenantStatuses.Active, PlatformPermissions.TenantsStatus);

    /// <summary>Final: a closed company is never served again.</summary>
    public static readonly TenantTransition Close =
        new("tenant.close", ["provisioning", TenantStatuses.Trial, TenantStatuses.Active, TenantStatuses.Suspended], TenantStatuses.Closed, PlatformPermissions.TenantsClose);
}

public sealed record NewCompany(string Name, string Slug, string OwnerEmail, string LegalName, string Currency, string? Country);

public sealed record CompanyBrand(string Id, string Slug, string Name, string Status);

public sealed record CompanyOwnerInvitation(string Email, DateTime ExpiresAt);

public sealed record CompanySummary(
    string Id,
    string Slug,
    string Name,
    string Status,
    DateTime CreatedAt,
    IReadOnlyList<CompanyBrand> Brands,
    IReadOnlyList<string> Domains,
    IReadOnlyList<string> Owners,
    CompanyOwnerInvitation? PendingOwnerInvitation);

/// <summary>Who did a platform action and why, for its <c>platform_audit_events</c> row.</summary>
public sealed record PlatformActor(string UserId, string? RequestId);

public enum CompanyCreateStatus { Created, SlugTaken, OwnerIsPlatformStaff }

public sealed record CompanyCreate(CompanyCreateStatus Status, string? TenantId = null);

public enum CompanyChangeStatus { Changed, NotFound, WrongStatus, SlugMismatch, OwnerIsPlatformStaff }

public sealed record CompanyChange(CompanyChangeStatus Status, string? CurrentStatus = null);

public enum InvitationAcceptStatus
{
    Accepted,
    Invalid,
    WrongPassword,
    DetailsRequired,
    PlatformStaff,

    /// <summary>
    /// The invitation is limited to some branches and the account is already an active member: the
    /// limit would either be lost or narrow their existing access, so neither happens (ADR 23).
    /// </summary>
    AlreadyMember,
}

public sealed record InvitationAccept(InvitationAcceptStatus Status, string? TenantId = null, string? TenantSlug = null, string? TenantName = null);

public sealed record AcceptInvitationInput(string Token, string Password, string? FirstName, string? LastName);

public interface IPlatformCompanyRepository
{
    Task<IReadOnlyList<CompanySummary>> ListAsync(CancellationToken cancellationToken);

    /// <summary>The tenant in trial, its legal entity, brand, verified platform domain and owner invitation, and the audit row: all or nothing.</summary>
    Task<CompanyCreate> CreateAsync(PlatformActor actor, NewCompany company, string invitationTokenHash, CancellationToken cancellationToken);

    /// <summary>Revokes the company's open owner invitations and creates a new one, with its audit row.</summary>
    Task<CompanyChange> InviteOwnerAsync(PlatformActor actor, string tenantId, string email, string invitationTokenHash, CancellationToken cancellationToken);

    /// <summary>
    /// Moves the company along <paramref name="transition"/> with its audit row. <paramref name="confirmSlug"/>,
    /// when given, must equal the company's slug.
    /// </summary>
    Task<CompanyChange> ChangeStatusAsync(
        PlatformActor actor, string tenantId, TenantTransition transition, string reason, string? confirmSlug, CancellationToken cancellationToken);

    /// <summary>
    /// Accepts an open owner invitation of an open company: the user is created when the email has
    /// none (then the names are needed), or must prove the account's password; the membership is
    /// made active with the invitation's role. A new account needs both names and a password of at
    /// least <see cref="CompanyRequest.MinNewPasswordLength"/> characters. Single use.
    /// </summary>
    Task<InvitationAccept> AcceptInvitationAsync(
        string invitationTokenHash, AcceptInvitationInput input, IPasswordHasher passwords, string requestId, CancellationToken cancellationToken);
}

/// <summary>The bodies of the platform company routes.</summary>
public static class CompanyRequest
{
    public const string SlugMessage =
        "slug must be 1-63 lowercase letters, digits and single hyphens, not starting or ending with a hyphen, and not a reserved name";

    /// <summary>As for a customer's new account (<c>registerSchema</c>).</summary>
    public const int MinNewPasswordLength = 12;

    private const int MaxPasswordLength = 72;

    private static readonly StringRules Name = new() { Trim = true, MinLength = 1, MaxLength = 200 };
    private static readonly StringRules Email = new() { Trim = true, MaxLength = 255, Format = StringFormat.Email };
    private static readonly StringRules Reason = new() { Trim = true, MinLength = 3, MaxLength = 500 };
    private static readonly StringRules PersonName = new() { Required = false, Trim = true, MinLength = 1, MaxLength = 100 };

    public static (NewCompany? Company, IReadOnlyList<ValidationIssue> Issues) ReadNew(JsonElement body)
    {
        var v = new JsonValidator();

        var name = v.ReadString(body, "name", Name);
        var slug = v.ReadString(body, "slug", new StringRules { Trim = true, Refine = TenantSlugs.IsValid, RefineMessage = SlugMessage });
        var ownerEmail = v.ReadString(body, "owner_email", Email);
        var legalName = v.ReadString(body, "legal_name", Name with { Required = false });
        var currency = v.ReadString(body, "currency", new StringRules
        {
            Required = false, Trim = true, Refine = code => code.Length == 3 && code.All(char.IsAsciiLetter), RefineMessage = "currency must be a 3-letter code",
        });
        var country = v.ReadString(body, "country", new StringRules
        {
            Required = false, Trim = true, Refine = code => code.Length == 2 && code.All(char.IsAsciiLetter), RefineMessage = "country must be a 2-letter code",
        });

        return v.IsValid
            ? (new NewCompany(
                name!,
                slug!,
                ownerEmail!.ToLowerInvariant(),
                string.IsNullOrEmpty(legalName) ? name! : legalName,
                currency?.ToUpperInvariant() ?? "EUR",
                country?.ToUpperInvariant()), v.Issues)
            : (null, v.Issues);
    }

    public static (string? Email, IReadOnlyList<ValidationIssue> Issues) ReadInvitation(JsonElement body)
    {
        var v = new JsonValidator();
        var email = v.ReadString(body, "email", Email);
        return v.IsValid ? (email!.ToLowerInvariant(), v.Issues) : (null, v.Issues);
    }

    /// <summary>A status change: a written reason, and for closing the slug typed again.</summary>
    public static (string? Reason, string? ConfirmSlug, IReadOnlyList<ValidationIssue> Issues) ReadStatusChange(JsonElement body, bool confirmSlug)
    {
        var v = new JsonValidator();
        var reason = v.ReadString(body, "reason", Reason);
        var slug = confirmSlug ? v.ReadString(body, "confirm_slug", new StringRules { Trim = true, MinLength = 1, MaxLength = TenantSlugs.MaxLength }) : null;
        return v.IsValid ? (reason, slug, v.Issues) : (null, null, v.Issues);
    }

    public static (AcceptInvitationInput? Input, IReadOnlyList<ValidationIssue> Issues) ReadAccept(JsonElement body)
    {
        var v = new JsonValidator();
        var token = v.ReadString(body, "token", new StringRules { MinLength = 1, MaxLength = 200 });

        // At most bcrypt's 72. An existing account's password is checked as it is; a new account's
        // length rule is applied by the repository, which knows whether the account exists.
        var password = v.ReadString(body, "password", new StringRules { MinLength = 1, MaxLength = MaxPasswordLength });
        var firstName = v.ReadString(body, "first_name", PersonName);
        var lastName = v.ReadString(body, "last_name", PersonName);

        return v.IsValid ? (new AcceptInvitationInput(token!, password!, firstName, lastName), v.Issues) : (null, v.Issues);
    }
}
