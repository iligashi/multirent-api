namespace NexoraRent.Core.Users;

/// <summary>
/// A tenant's customer logins and profiles (<c>customer_accounts</c>, docs/adr/0004-staff-identity-and-customer-accounts.md).
/// Every method is scoped to one tenant: the same email can be a different customer elsewhere.
/// Returned users have <see cref="SubjectType.Customer"/>, the tenant, and role <c>customer</c>.
/// </summary>
public interface ICustomerAccountRepository
{
    Task<User?> GetByIdAsync(string tenantId, string id, CancellationToken cancellationToken);

    Task<UserCredentials?> GetCredentialsByEmailAsync(string tenantId, string email, CancellationToken cancellationToken);

    /// <summary>The new account, or null when the email already has one in this tenant.</summary>
    Task<User?> CreateAsync(string tenantId, NewUser customer, CancellationToken cancellationToken);

    Task<User?> UpdateProfileAsync(string tenantId, string id, ProfileChanges changes, CancellationToken cancellationToken);

    Task<LoyaltySummary?> GetLoyaltyAsync(string tenantId, string id, CancellationToken cancellationToken);

    /// <summary>
    /// Cutover only: a customer the previous release signed up in <c>users</c> after the last backfill
    /// becomes an account of <paramref name="tenantId"/> (the tenant that owns the existing data) with
    /// the same id and password. True when there was one to take over.
    /// </summary>
    Task<bool> TakeOverLegacyCustomerAsync(string tenantId, string email, CancellationToken cancellationToken);
}
