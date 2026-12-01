using System.Text.Json;
using NexoraRent.Core.Platform;

namespace NexoraRent.UnitTests;

/// <summary>Company management rules of docs/adr/0009-platform-administration-and-support-access.md.</summary>
public class PlatformCompaniesTests
{
    [Theory]
    [InlineData("drenas", true)]
    [InlineData("rent-a-car-2", true)]
    [InlineData("a", true)]
    [InlineData("", false)]
    [InlineData("Drenas", false)]
    [InlineData("-drenas", false)]
    [InlineData("drenas-", false)]
    [InlineData("two--hyphens", false)]
    [InlineData("xn--80ak6aa92e", false)]
    [InlineData("drenas.com", false)]
    [InlineData("ëlite", false)]
    [InlineData("admin", false)]
    [InlineData("platform", false)]
    public void Slugs_are_subdomain_safe_and_not_reserved(string slug, bool valid) =>
        Assert.Equal(valid, TenantSlugs.IsValid(slug));

    [Fact]
    public void A_slug_is_at_most_63_characters()
    {
        Assert.True(TenantSlugs.IsValid(new string('a', 63)));
        Assert.False(TenantSlugs.IsValid(new string('a', 64)));
    }

    [Fact]
    public void Invitation_tokens_are_random_url_safe_and_stored_only_as_their_hash()
    {
        var token = OwnerInvitationTokens.Create();
        Assert.NotEqual(token, OwnerInvitationTokens.Create());
        Assert.Equal(43, token.Length);
        Assert.DoesNotContain(token, c => c is '+' or '/' or '=');

        var hash = OwnerInvitationTokens.Hash(token);
        Assert.Matches("^[0-9a-f]{64}$", hash);
        Assert.Equal(hash, OwnerInvitationTokens.Hash(token));
    }

    [Fact]
    public void A_new_company_defaults_its_legal_name_and_currency_and_lowercases_the_owner()
    {
        var (company, issues) = CompanyRequest.ReadNew(JsonElement.Parse("""{"name":" Drenas Rent ","slug":"drenas","owner_email":"Owner@Example.TEST"}"""));
        Assert.Empty(issues);
        Assert.Equal(new NewCompany("Drenas Rent", "drenas", "owner@example.test", "Drenas Rent", "EUR", null), company);
    }

    [Theory]
    [InlineData("""{"slug":"drenas","owner_email":"a@b.co"}""")]
    [InlineData("""{"name":"X","slug":"admin","owner_email":"a@b.co"}""")]
    [InlineData("""{"name":"X","slug":"drenas","owner_email":"not an email"}""")]
    [InlineData("""{"name":"X","slug":"drenas","owner_email":"a@b.co","currency":"EURO"}""")]
    [InlineData("""{"name":"X","slug":"drenas","owner_email":"a@b.co","country":"D1"}""")]
    public void A_new_company_needs_a_name_a_valid_slug_and_an_owner_email(string json) =>
        Assert.Null(CompanyRequest.ReadNew(JsonElement.Parse(json)).Company);

    [Fact]
    public void Status_changes_need_a_reason_and_closing_needs_the_slug()
    {
        Assert.Null(CompanyRequest.ReadStatusChange(JsonElement.Parse("{}"), confirmSlug: false).Reason);
        Assert.Null(CompanyRequest.ReadStatusChange(JsonElement.Parse("""{"reason":"  "}"""), confirmSlug: false).Reason);
        Assert.Null(CompanyRequest.ReadStatusChange(JsonElement.Parse("""{"reason":"Unpaid"}"""), confirmSlug: true).Reason);
        Assert.Equal(("Unpaid", "drenas"), CompanyRequest.ReadStatusChange(JsonElement.Parse("""{"reason":"Unpaid","confirm_slug":"drenas"}"""), confirmSlug: true) is var r
            ? (r.Reason, r.ConfirmSlug) : default);
    }

    [Fact]
    public void The_lifecycle_follows_the_adr()
    {
        Assert.Equal([TenantStatuses.Trial], TenantTransition.Activate.From);
        Assert.Equal([TenantStatuses.Trial, TenantStatuses.Active], TenantTransition.Suspend.From);
        Assert.Equal([TenantStatuses.Suspended], TenantTransition.Reopen.From);
        Assert.DoesNotContain(TenantStatuses.Closed, TenantTransition.Close.From);
        Assert.Equal(TenantStatuses.Closed, TenantTransition.Close.To);

        // Only the owner may close; status changes are P1 security's too.
        Assert.Equal(PlatformPermissions.TenantsClose, TenantTransition.Close.Permission);
        Assert.All([TenantTransition.Activate, TenantTransition.Suspend, TenantTransition.Reopen],
            transition => Assert.Equal(PlatformPermissions.TenantsStatus, transition.Permission));
    }
}
