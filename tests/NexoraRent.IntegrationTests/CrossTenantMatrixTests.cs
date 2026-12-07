using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using NexoraRent.Api.Auth;

namespace NexoraRent.IntegrationTests;

/// <summary>
/// The cross-tenant test matrix (docs/adr/0002-pool-tenancy.md, layer 4): every route, aimed by
/// one company at another company's rows. Two companies with a row in every tenant-owned table
/// (<see cref="TenantWorld"/>) probe each other as staff, as a store and as a customer, and the
/// initial tenant's store (reached without a host) probes one of them.
/// <list type="bullet">
/// <item>A route that takes another tenant's id answers 404.</item>
/// <item>A write that names another tenant's row in its body or query is refused (4xx).</item>
/// <item>A list succeeds, and no response ever holds another tenant's ids or texts. A list for
/// another tenant's car or delivery is empty, as for an unknown one.</item>
/// <item>The other tenant's rows are exactly as they were afterwards.</item>
/// </list>
/// <see cref="Every_route_is_in_the_matrix_or_exempt_with_a_reason"/> fails for a route mapped
/// without a probe, so a new route cannot skip the matrix.
/// </summary>
public class CrossTenantMatrixTests(ApiFixture api)
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public void Every_route_is_in_the_matrix_or_exempt_with_a_reason()
    {
        var mapped = api.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .SelectMany(endpoint => (endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? [])
                .Select(method => $"{method} {Normalize(endpoint.RoutePattern.RawText)}"))
            .Where(route => route.Contains(" /api/", StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);
        var covered = CrossTenantMatrix.Probes.Select(probe => probe.Route).Concat(CrossTenantMatrix.Exempt.Keys).ToHashSet(StringComparer.Ordinal);

        Assert.Empty(mapped.Except(covered).Order(StringComparer.Ordinal));
        Assert.Empty(covered.Except(mapped).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Two_companies_cannot_reach_each_others_rows()
    {
        await using var first = await TenantWorld.CreateAsync(api);
        await using var second = await TenantWorld.CreateAsync(api);

        var failures = new List<string>();
        failures.AddRange(await ProbeAsync(first.Ids, second, CrossTenantMatrix.Probes));
        failures.AddRange(await ProbeAsync(second.Ids, first, CrossTenantMatrix.Probes));

        Assert.True(failures.Count == 0, string.Join('\n', failures));
    }

    [Fact]
    public async Task The_initial_tenants_store_cannot_reach_another_companys_rows()
    {
        await using var other = await TenantWorld.CreateAsync(api);
        var initial = new TenantIds
        {
            Tenant = TestData.TenantId,
            Customer = TestData.CustomerId,
            Car = TestData.GolfId,
            Location = TestData.DrenasId,
            Extra = TestData.GpsId,
        };

        // Storefront routes only: the initial tenant's staff go through the same membership check
        // as any other, and its rows are shared with the other tests, so nothing is written to it.
        var probes = CrossTenantMatrix.Probes.Where(probe => probe.Actor != Actor.Staff && !probe.WritesOwnTenant);
        var failures = await ProbeAsync(initial, other, probes);

        Assert.True(failures.Count == 0, string.Join('\n', failures));
    }

    /// <summary>
    /// Totals, counts and averages hold no ids or texts to scan for, so every list and summary of a
    /// company must read exactly the same before and after another company with current bookings,
    /// revenue, expenses, customers and reviews exists.
    /// </summary>
    [Fact]
    public async Task A_companys_totals_do_not_count_another_companys_rows()
    {
        await using var company = await TenantWorld.CreateAsync(api);
        var before = await ListsAsync(company.Ids);

        Dictionary<string, string> after;
        await using (await TenantWorld.CreateAsync(api))
        {
            after = await ListsAsync(company.Ids);
        }

        var changed = before.Keys.Where(key => before[key] != after[key])
            .Select(key => $"{key}:\n  before {Excerpt(before[key])}\n  after  {Excerpt(after[key])}").ToList();
        Assert.True(changed.Count == 0, string.Join('\n', changed));
    }

    /// <summary>The body of every list and summary probe, as <paramref name="own"/> sees it.</summary>
    private async Task<Dictionary<string, string>> ListsAsync(TenantIds own)
    {
        var bodies = new Dictionary<string, string>(StringComparer.Ordinal);
        using var client = api.CreateClient();
        foreach (var probe in CrossTenantMatrix.Probes.Where(probe => probe.Expect == Expect.Listed && !probe.WritesOwnTenant))
        {
            // Aimed at its own rows: the lists of another tenant's car or delivery would be empty either way.
            using var request = Request(probe, own, own);
            using var response = await client.SendAsync(request, Cancel);
            bodies[$"{probe.Route} as {probe.Actor} ({request.RequestUri})"] = $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync(Cancel)}";
        }

        return bodies;
    }

    /// <summary>Runs <paramref name="probes"/> as <paramref name="own"/> against <paramref name="target"/>'s rows.</summary>
    private async Task<List<string>> ProbeAsync(TenantIds own, TenantWorld target, IEnumerable<Probe> probes)
    {
        var foreign = target.Ids;
        var hidden = (await target.IdsAsync()).Append(foreign.Marker).ToList();
        var before = await target.SnapshotAsync();
        var failures = new List<string>();
        using var client = api.CreateClient();

        foreach (var probe in probes)
        {
            using var request = Request(probe, own, foreign);
            using var response = await client.SendAsync(request, Cancel);
            var body = await response.Content.ReadAsStringAsync(Cancel);
            var label = $"{probe.Route} as {probe.Actor} ({request.RequestUri}): {(int)response.StatusCode}";

            if (!probe.Expect.Accepts(response.StatusCode))
            {
                failures.Add($"{label}, expected {probe.Expect.Describe()}. {Excerpt(body)}");
            }

            if (hidden.FirstOrDefault(value => body.Contains(value, StringComparison.OrdinalIgnoreCase)) is { } leaked)
            {
                failures.Add($"{label} shows the other tenant's {leaked}");
            }
        }

        if (await target.SnapshotAsync() != before)
        {
            failures.Add($"The other tenant's rows changed while {own.Tenant} probed them");
        }

        return failures;
    }

    private static HttpRequestMessage Request(Probe probe, TenantIds own, TenantIds foreign)
    {
        var request = new HttpRequestMessage(new HttpMethod(probe.Method), probe.Path(own, foreign));
        if (probe.Body?.Invoke(own, foreign) is { } body)
        {
            request.Content = body;
        }

        if (probe.Actor != Actor.Staff && own.Host is not null)
        {
            request.Headers.Add(StorefrontEdge.HostHeader, own.Host);
            request.Headers.Add(StorefrontEdge.KeyHeader, ApiFixture.StorefrontEdgeKey);
        }

        var token = probe.Actor switch
        {
            Actor.Staff => TestData.AccessToken(own.Owner),
            Actor.Customer => TestData.CustomerToken(own.Customer, tenantId: own.Tenant),
            Actor.ForeignCustomer => TestData.CustomerToken(foreign.Customer, tenantId: foreign.Tenant),
            _ => null,
        };
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return request;
    }

    /// <summary>The route as the matrix names it: no trailing slash, no parameter constraints.</summary>
    private static string Normalize(string? route) =>
        System.Text.RegularExpressions.Regex.Replace((route ?? "").TrimEnd('/'), @"\{([^}:]+):[^}]*\}", "{$1}");

    private static string Excerpt(string body) => body.Length <= 300 ? body : body[..300] + "...";
}

internal enum Actor
{
    /// <summary>The company's owner, in the admin area.</summary>
    Staff,

    /// <summary>A visitor of the company's store.</summary>
    Storefront,

    /// <summary>A signed-in customer of the company's store.</summary>
    Customer,

    /// <summary>The other company's customer, with their own token, in this company's store.</summary>
    ForeignCustomer,
}

internal sealed record Expect(string Name, Func<HttpStatusCode, bool> Accepts)
{
    public static readonly Expect Listed = new("a success", status => (int)status is >= 200 and < 300);
    public static readonly Expect Hidden = new("404", status => status == HttpStatusCode.NotFound);
    public static readonly Expect Refused = new("a 4xx", status => (int)status is >= 400 and < 500);

    /// <summary>Success or 404: a delete that answers the same whether or not the row exists (the snapshot proves it was not deleted).</summary>
    public static readonly Expect Idempotent = new("a success or 404", status => (int)status is >= 200 and < 300 || status == HttpStatusCode.NotFound);

    public string Describe() => Name;
}

/// <summary>
/// One request of the matrix. <see cref="Path"/> and <see cref="Body"/> get the prober's own ids
/// and the other tenant's. <see cref="WritesOwnTenant"/>: it can succeed and change the prober's
/// own rows, so it never runs as the initial tenant.
/// </summary>
internal sealed record Probe(string Route, Actor Actor, Expect Expect, Func<TenantIds, TenantIds, string> Path, Func<TenantIds, TenantIds, HttpContent?>? Body = null)
{
    public bool WritesOwnTenant { get; init; }

    public string Method => Route[..Route.IndexOf(' ', StringComparison.Ordinal)];
}

internal static class CrossTenantMatrix
{
    private const string V1 = "/api/v1";

    /// <summary>Routes with no probe, each with the reason none is needed.</summary>
    public static readonly IReadOnlyDictionary<string, string> Exempt = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["GET /api/health"] = "Reads no tenant data.",
        ["POST /api/v1/admin/cars/bulk/availability"] = "Answers each id it was sent, so the other company's ids are echoed back; BulkActionsApiTests shows them not found and their rows unchanged.",
        ["POST /api/v1/admin/reviews/bulk/approval"] = "As for the bulk car route: BulkActionsApiTests.",
        ["POST /api/v1/admin/messages/bulk/read"] = "As for the bulk car route: BulkActionsApiTests.",
        ["POST /api/v1/admin/reservations/bulk/status"] = "As for the bulk car route: BulkActionsApiTests.",
        ["POST /api/v1/contact"] = "Adds a message to the caller's own store; the body names no row.",
        ["POST /api/v1/auth/refresh"] = "A session is renewed only in its own tenant's store: StorefrontHostApiTests.Signing_up_in_or_renewing_a_session_follows_the_same_host_rules.",
        ["POST /api/v1/auth/logout"] = "Ends only the session in the caller's own cookie.",
        ["POST /api/v1/auth/staff/login"] = "Staff identities are global (ADR 4); the tenant comes from a membership on every request.",
        ["POST /api/v1/auth/staff/refresh"] = "Staff sessions carry no tenant (ADR 4); the tenant comes from a membership on every request.",
        ["POST /api/v1/auth/staff/logout"] = "Ends only the session in the caller's own cookie.",
        ["POST /api/v1/admin/staff/invitations"] = "Writes an invitation to the caller's own company only; membership is checked in that company alone (ADR 17). StaffApiTests.",
        ["POST /api/v1/admin/team/invitations"] = "Writes an invitation to the caller's own company only, into branches checked against that company's (ADR 23). BranchTeamApiTests.",
        ["POST /api/v1/auth/staff/login/mfa"] = "The second sign-in step of a global staff identity (ADR 10); no tenant. StaffMfaApiTests.",
        ["GET /api/v1/auth/staff/mfa"] = "The caller's own two-factor settings, which belong to their identity, not a tenant (ADR 10).",
        ["POST /api/v1/auth/staff/mfa/setup"] = "The caller's own two-factor settings (ADR 10).",
        ["POST /api/v1/auth/staff/mfa/enable"] = "The caller's own two-factor settings (ADR 10).",
        ["POST /api/v1/auth/staff/mfa/recovery-codes"] = "The caller's own two-factor settings (ADR 10).",
        ["POST /api/v1/auth/staff/mfa/disable"] = "The caller's own two-factor settings (ADR 10).",
        ["POST /api/v1/auth/staff/reauthenticate"] = "Checks the caller's own password and issues their own access token (ADR 19). RecentSignInApiTests.",
        ["POST /api/v1/auth/logout-all"] = "Ends only the caller's own sessions.",
        ["PUT /api/v1/auth/me"] = "Changes only the caller's own account.",
        ["GET /api/v1/auth/staff/access"] = "Lists only the caller's own memberships and platform roles: StaffAccessApiTests.",
        ["POST /api/v1/admin/blog"] = "Creates a post of the caller's tenant; the body names no row.",
        ["POST /api/v1/admin/branches"] = "Creates a branch of the caller's tenant; the body names no row.",
        ["POST /api/v1/admin/maintenance/types"] = "Creates a type of the caller's tenant; the body names no row.",
        ["POST /api/v1/admin/loyalty/rewards"] = "Creates a reward of the caller's tenant; the body names no row.",
        ["PUT /api/v1/admin/settings"] = "Saves the caller's tenant's settings; the body names no row.",
        ["POST /api/v1/upload"] = "Stores a file; no tenant rows.",
        ["GET /api/v1/platform/me"] = "Reads the caller's own platform roles; no tenant data. Who may call it: PlatformAccessApiTests.",
        ["GET /api/v1/platform/companies"] = "Platform route: runs in no tenant and names the company in its path, by design (ADR 9). Who may call it: PlatformCompanyApiTests.",
        ["POST /api/v1/platform/companies"] = "Platform route: runs in no tenant and names the company in its path, by design (ADR 9). Who may call it: PlatformCompanyApiTests.",
        ["POST /api/v1/platform/companies/{id}/owner-invitation"] = "Platform route: runs in no tenant and names the company in its path, by design (ADR 9). Who may call it: PlatformCompanyApiTests.",
        ["POST /api/v1/platform/companies/{id}/activate"] = "Platform route: runs in no tenant and names the company in its path, by design (ADR 9). Who may call it: PlatformCompanyApiTests.",
        ["POST /api/v1/platform/companies/{id}/suspend"] = "Platform route: runs in no tenant and names the company in its path, by design (ADR 9). Who may call it: PlatformCompanyApiTests.",
        ["POST /api/v1/platform/companies/{id}/reopen"] = "Platform route: runs in no tenant and names the company in its path, by design (ADR 9). Who may call it: PlatformCompanyApiTests.",
        ["POST /api/v1/platform/companies/{id}/close"] = "Platform route: runs in no tenant and names the company in its path, by design (ADR 9). Who may call it: PlatformCompanyApiTests.",
        ["POST /api/v1/platform/companies/{id}/support-sessions"] = "Platform route: opens a session for the company in its path, by design (ADR 9). Who may call it: SupportSessionApiTests.",
        ["GET /api/v1/platform/support-sessions"] = "Lists only the caller's own open sessions. SupportSessionApiTests.",
        ["GET /api/v1/platform/audit"] = "Platform route: the audit log of every company, by design (ADR 9), for platform.audit.read only. PlatformAuditApiTests.",
        ["GET /api/v1/platform/audit/filters"] = "Platform route: the actions and people in the audit log, for platform.audit.read only. PlatformAuditApiTests.",
        ["POST /api/v1/platform/support-sessions/{id}/end"] = "Ends only the caller's own session. SupportSessionApiTests.",
        ["GET /api/v1/platform/staff"] = "Platform route: who holds a platform role; no tenant data, for platform.staff.grant only. PlatformStaffApiTests.",
        ["POST /api/v1/platform/staff"] = "Platform route: grants a platform role, which opens no tenant route (ADR 9). PlatformStaffApiTests.",
        ["POST /api/v1/platform/staff/{userId}/revoke"] = "Platform route: revokes a platform role and ends the support sessions it allowed. PlatformStaffApiTests.",
        ["POST /api/v1/auth/staff/invitations/accept"] = "Joins the tenant of the invitation whose token is in the body; the token is the proof. PlatformCompanyApiTests.",
        ["GET /api/v1/admin/billing/standing"] = "The caller's own company's billing standing; names no row (ADR 21).",
        ["GET /api/v1/admin/billing"] = "The caller's own company's subscription and invoices; names no row (ADR 21). BillingApiTests.",
        ["PUT /api/v1/admin/billing/card"] = "Changes only the caller's own company's subscription; the body names no row (ADR 21). BillingApiTests.",
        ["POST /api/v1/admin/billing/cancel"] = "Changes only the caller's own company's subscription; names no row (ADR 21). BillingApiTests.",
        ["POST /api/v1/admin/billing/resume"] = "Changes only the caller's own company's subscription; names no row (ADR 21). BillingApiTests.",
        ["GET /api/v1/platform/companies/{id}/billing"] = "Platform route: runs in no tenant and names the company in its path, by design (ADR 9, 21). Who may call it: BillingApiTests.",
        ["GET /api/v1/platform/companies/{id}/billing/invoices/{invoiceId}/pdf"] = "Platform route: runs in no tenant and names the company in its path, by design (ADR 9, 22); another company's invoice is 404. BillingApiTests.",
        ["PUT /api/v1/platform/companies/{id}/billing/complimentary"] = "Platform route: runs in no tenant and names the company in its path, by design (ADR 9, 21). Who may call it: BillingApiTests.",
    };

    public static readonly IReadOnlyList<Probe> Probes =
    [
        // The store.
        Read("GET /api/v1/cars", Actor.Storefront),
        Read("GET /api/v1/cars/featured", Actor.Storefront),
        Hide("GET /api/v1/cars/{slug}", Actor.Storefront, (o, f) => $"{V1}/cars/{f.CarSlug}"),
        Hide("GET /api/v1/cars/{id}/availability", Actor.Storefront,
            (o, f) => $"{V1}/cars/{f.Car}/availability?pickup_date=2033-01-01T10:00:00&dropoff_date=2033-01-03T10:00:00"),
        Read("GET /api/v1/branches", Actor.Storefront),
        Read("GET /api/v1/locations", Actor.Storefront),
        Read("GET /api/v1/extras", Actor.Storefront),
        Read("GET /api/v1/storefront", Actor.Storefront),
        Read("GET /api/v1/blog", Actor.Storefront),
        Hide("GET /api/v1/blog/{slug}", Actor.Storefront, (o, f) => $"{V1}/blog/{f.BlogSlug}"),
        Refuse("POST /api/v1/reservations", Actor.Storefront, (o, f) => StoreBooking(f.Car, o.Location, o.Location)),
        Refuse("POST /api/v1/reservations", Actor.Storefront, (o, f) => StoreBooking(o.Car, f.Location, o.Location)),
        Refuse("POST /api/v1/reservations", Actor.Storefront, (o, f) => StoreBooking(o.Car, o.Location, f.Location)),
        Refuse("POST /api/v1/reservations", Actor.Storefront, (o, f) => StoreBooking(o.Car, o.Location, o.Location, f.Extra)),
        Refuse("POST /api/v1/reviews", Actor.Customer, (o, f) => Json($$"""{"reservation_id":"{{f.CompletedReservation}}","rating":5,"comment":"Matrix"}""")),
        Read("GET /api/v1/reservations/mine", Actor.Customer),
        Hide("GET /api/v1/reservations/{id}", Actor.Customer, (o, f) => $"{V1}/reservations/{f.Reservation}"),
        Hide("PUT /api/v1/reservations/{id}/cancel", Actor.Customer, (o, f) => $"{V1}/reservations/{f.Reservation}/cancel"),
        new("GET /api/v1/reservations/mine", Actor.ForeignCustomer, Expect.Refused, (o, f) => $"{V1}/reservations/mine"),
        new("GET /api/v1/reservations/{id}", Actor.ForeignCustomer, Expect.Refused, (o, f) => $"{V1}/reservations/{f.Reservation}"),

        // Customer accounts.
        new("POST /api/v1/auth/login", Actor.Storefront, Expect.Refused, (o, f) => $"{V1}/auth/login",
            (o, f) => Json($$"""{"email":"{{f.CustomerEmail}}","password":"{{TenantWorld.Password}}"}""")),
        // The other tenant's email is free here: a new, separate customer of this store.
        new("POST /api/v1/auth/register", Actor.Storefront, Expect.Listed, (o, f) => $"{V1}/auth/register",
            (o, f) => Json($$"""{"email":"{{f.CustomerEmail}}","password":"{{TenantWorld.Password}}","first_name":"Same","last_name":"Email"}"""))
        {
            WritesOwnTenant = true,
        },
        Read("GET /api/v1/auth/me", Actor.Customer),
        Read("GET /api/v1/auth/me/loyalty", Actor.Customer),
        new("GET /api/v1/auth/me/loyalty", Actor.ForeignCustomer, Expect.Refused, (o, f) => $"{V1}/auth/me/loyalty"),

        // Admin: reviews.
        Read("GET /api/v1/admin/reviews", Actor.Staff),
        Read("GET /api/v1/admin/cars", Actor.Staff),
        Read("GET /api/v1/admin/branches", Actor.Staff),
        Hide("PUT /api/v1/admin/branches/{id}", Actor.Staff, (o, f) => $"{V1}/admin/branches/{f.Location}", (o, f) => Json("""{"name":"Matrix","is_active":true}""")),
        Read("GET /api/v1/admin/locations", Actor.Staff),
        Read("GET /api/v1/admin/brands", Actor.Staff),
        Hide("PUT /api/v1/admin/brands/{brandId}/branches", Actor.Staff, (o, f) => $"{V1}/admin/brands/{f.Brand}/branches", (o, f) => Json($$"""{"branch_ids":["{{f.Location}}"]}""")),
        Refuse("PUT /api/v1/admin/brands/{brandId}/branches", Actor.Staff, (o, f) => Json($$"""{"branch_ids":["{{f.Location}}"]}"""), (o, f) => $"{V1}/admin/brands/{o.Brand}/branches", ownRows: true),
        Read("GET /api/v1/admin/staff", Actor.Staff),
        Hide("PUT /api/v1/admin/staff/{membershipId}/roles", Actor.Staff, (o, f) => $"{V1}/admin/staff/{f.Membership}/roles", (o, f) => Json("""{"role_keys":["reservation_agent"]}""")),
        Hide("PUT /api/v1/admin/staff/{membershipId}/status", Actor.Staff, (o, f) => $"{V1}/admin/staff/{f.Membership}/status", (o, f) => Json("""{"status":"suspended"}""")),
        Hide("PUT /api/v1/admin/staff/{membershipId}/branches", Actor.Staff, (o, f) => $"{V1}/admin/staff/{f.Membership}/branches", (o, f) => Json("""{"branch_ids":[]}""")),
        Hide("DELETE /api/v1/admin/staff/invitations/{invitationId}", Actor.Staff, (o, f) => $"{V1}/admin/staff/invitations/{f.Invitation}"),
        Read("GET /api/v1/admin/team", Actor.Staff),
        Hide("PUT /api/v1/admin/team/{membershipId}/roles", Actor.Staff, (o, f) => $"{V1}/admin/team/{f.Membership}/roles", (o, f) => Json("""{"role_keys":["reservation_agent"]}""")),
        Hide("PUT /api/v1/admin/team/{membershipId}/status", Actor.Staff, (o, f) => $"{V1}/admin/team/{f.Membership}/status", (o, f) => Json("""{"status":"suspended"}""")),
        Hide("PUT /api/v1/admin/team/{membershipId}/branches", Actor.Staff, (o, f) => $"{V1}/admin/team/{f.Membership}/branches", (o, f) => Json($$"""{"branch_ids":["{{o.Location}}"]}""")),
        Hide("DELETE /api/v1/admin/team/invitations/{invitationId}", Actor.Staff, (o, f) => $"{V1}/admin/team/invitations/{f.Invitation}"),
        Read("GET /api/v1/admin/extras", Actor.Staff),
        Hide("PUT /api/v1/admin/reviews/{id}/approve", Actor.Staff, (o, f) => $"{V1}/admin/reviews/{f.Review}/approve"),
        Hide("PUT /api/v1/admin/reviews/{id}/reject", Actor.Staff, (o, f) => $"{V1}/admin/reviews/{f.Review}/reject"),
        Hide("PUT /api/v1/admin/reviews/{id}/reply", Actor.Staff, (o, f) => $"{V1}/admin/reviews/{f.Review}/reply", (o, f) => Json("""{"admin_reply":"Matrix"}""")),
        Hide("DELETE /api/v1/admin/reviews/{id}", Actor.Staff, (o, f) => $"{V1}/admin/reviews/{f.Review}"),

        // Admin: pricing.
        Read("GET /api/v1/admin/pricing/rules", Actor.Staff),
        Refuse("POST /api/v1/admin/pricing/rules", Actor.Staff,
            (o, f) => Json($$"""{"name":"Matrix","type":"demand","multiplier":1.5,"conditions":{},"car_id":"{{f.Car}}"}""")),
        Hide("PUT /api/v1/admin/pricing/rules/{id}", Actor.Staff, (o, f) => $"{V1}/admin/pricing/rules/{f.Rule}", (o, f) => Json("""{"name":"Matrix"}""")),
        Refuse("PUT /api/v1/admin/pricing/rules/{id}", Actor.Staff, (o, f) => Json($$"""{"car_id":"{{f.Car}}"}"""), (o, f) => $"{V1}/admin/pricing/rules/{o.Rule}", ownRows: true),
        // Answers 200 whether or not the rule exists (Express); the delete is scoped to the tenant.
        new("DELETE /api/v1/admin/pricing/rules/{id}", Actor.Staff, Expect.Idempotent, (o, f) => $"{V1}/admin/pricing/rules/{f.Rule}"),
        Read("GET /api/v1/admin/pricing/demand", Actor.Staff),
        Hide("GET /api/v1/admin/pricing/calculate", Actor.Staff,
            (o, f) => $"{V1}/admin/pricing/calculate?car_id={f.Car}&pickup_date=2033-01-01&dropoff_date=2033-01-03"),
        Hide("GET /api/v1/admin/pricing/calculate", Actor.Staff,
            (o, f) => $"{V1}/admin/pricing/calculate?car_id={o.Car}&brand_id={f.Brand}&pickup_date=2033-01-01&dropoff_date=2033-01-03"),
        Hide("GET /api/v1/admin/pricing/cars/{carId}/brands", Actor.Staff, (o, f) => $"{V1}/admin/pricing/cars/{f.Car}/brands"),
        Hide("PUT /api/v1/admin/pricing/cars/{carId}/brands/{brandId}", Actor.Staff,
            (o, f) => $"{V1}/admin/pricing/cars/{f.Car}/brands/{f.Brand}", (o, f) => Json("""{"price_per_day":1}""")),
        Hide("PUT /api/v1/admin/pricing/cars/{carId}/brands/{brandId}", Actor.Staff,
            (o, f) => $"{V1}/admin/pricing/cars/{o.Car}/brands/{f.Brand}", (o, f) => Json("""{"price_per_day":1}""")),
        Hide("PUT /api/v1/admin/pricing/cars/{carId}/brands/{brandId}", Actor.Staff,
            (o, f) => $"{V1}/admin/pricing/cars/{f.Car}/brands/{o.Brand}", (o, f) => Json("""{"price_per_day":1}""")),
        Hide("DELETE /api/v1/admin/pricing/cars/{carId}/brands/{brandId}", Actor.Staff, (o, f) => $"{V1}/admin/pricing/cars/{f.Car}/brands/{f.Brand}"),
        Hide("DELETE /api/v1/admin/pricing/cars/{carId}/brands/{brandId}", Actor.Staff, (o, f) => $"{V1}/admin/pricing/cars/{o.Car}/brands/{f.Brand}"),

        // Admin: loyalty.
        Read("GET /api/v1/admin/loyalty/accounts", Actor.Staff),
        Hide("GET /api/v1/admin/loyalty/accounts/{id}", Actor.Staff, (o, f) => $"{V1}/admin/loyalty/accounts/{f.LoyaltyAccount}"),
        Hide("PUT /api/v1/admin/loyalty/accounts/{id}/adjust", Actor.Staff, (o, f) => $"{V1}/admin/loyalty/accounts/{f.LoyaltyAccount}/adjust", (o, f) => Json("""{"points":5}""")),
        Read("GET /api/v1/admin/loyalty/rewards", Actor.Staff),
        Hide("PUT /api/v1/admin/loyalty/rewards/{id}", Actor.Staff, (o, f) => $"{V1}/admin/loyalty/rewards/{f.Reward}", (o, f) => Json("""{"name":"Matrix"}""")),
        // Answers 200 whether or not the reward exists (Express); the delete is scoped to the tenant.
        new("DELETE /api/v1/admin/loyalty/rewards/{id}", Actor.Staff, Expect.Idempotent, (o, f) => $"{V1}/admin/loyalty/rewards/{f.Reward}"),
        Read("GET /api/v1/admin/loyalty/config", Actor.Staff),

        // Admin: notifications.
        Read("GET /api/v1/admin/notifications/templates", Actor.Staff),
        Hide("PUT /api/v1/admin/notifications/templates/{id}", Actor.Staff, (o, f) => $"{V1}/admin/notifications/templates/{f.Template}", (o, f) => Json("""{"is_active":false}""")),
        Read("GET /api/v1/admin/notifications/log", Actor.Staff),
        Refuse("POST /api/v1/admin/notifications/send", Actor.Staff,
            (o, f) => Json($$"""{"type":"booking_confirmation","recipient":"+38344000001","reservation_id":"{{f.Reservation}}"}""")),
        Read("GET /api/v1/admin/notifications/stats", Actor.Staff),

        // Admin: expenses.
        Read("GET /api/v1/admin/expenses", Actor.Staff),
        new("GET /api/v1/admin/expenses", Actor.Staff, Expect.Listed, (o, f) => $"{V1}/admin/expenses?car_id={f.Car}"),
        Refuse("POST /api/v1/admin/expenses", Actor.Staff,
            (o, f) => Json($$"""{"car_id":"{{f.Car}}","category":"fuel","amount":5,"expense_date":"2031-01-01"}""")),
        Read("GET /api/v1/admin/expenses/summary", Actor.Staff),
        // A car with no rows of the tenant, like an unknown one, has an empty list: nothing tells them apart.
        new("GET /api/v1/admin/expenses/car/{carId}", Actor.Staff, Expect.Listed, (o, f) => $"{V1}/admin/expenses/car/{f.Car}"),
        Hide("PUT /api/v1/admin/expenses/{id}", Actor.Staff, (o, f) => $"{V1}/admin/expenses/{f.Expense}", (o, f) => Json("""{"amount":6}""")),
        Refuse("PUT /api/v1/admin/expenses/{id}", Actor.Staff, (o, f) => Json($$"""{"car_id":"{{f.Car}}"}"""), (o, f) => $"{V1}/admin/expenses/{o.Expense}", ownRows: true),
        Hide("DELETE /api/v1/admin/expenses/{id}", Actor.Staff, (o, f) => $"{V1}/admin/expenses/{f.Expense}"),

        // Admin: maintenance.
        Read("GET /api/v1/admin/maintenance/types", Actor.Staff),
        Hide("PUT /api/v1/admin/maintenance/types/{id}", Actor.Staff, (o, f) => $"{V1}/admin/maintenance/types/{f.MaintenanceType}", (o, f) => Json("""{"name":"Matrix"}""")),
        Read("GET /api/v1/admin/maintenance/records", Actor.Staff),
        Refuse("POST /api/v1/admin/maintenance/records", Actor.Staff,
            (o, f) => Json($$"""{"car_id":"{{f.Car}}","maintenance_type_id":"{{o.MaintenanceType}}","scheduled_date":"2033-01-01"}""")),
        Refuse("POST /api/v1/admin/maintenance/records", Actor.Staff,
            (o, f) => Json($$"""{"car_id":"{{o.Car}}","maintenance_type_id":"{{f.MaintenanceType}}","scheduled_date":"2033-01-01"}""")),
        Read("GET /api/v1/admin/maintenance/alerts", Actor.Staff),
        new("GET /api/v1/admin/maintenance/car/{carId}", Actor.Staff, Expect.Listed, (o, f) => $"{V1}/admin/maintenance/car/{f.Car}"),
        Hide("PUT /api/v1/admin/maintenance/records/{id}", Actor.Staff, (o, f) => $"{V1}/admin/maintenance/records/{f.MaintenanceRecord}", (o, f) => Json("""{"notes":"Matrix"}""")),
        Refuse("PUT /api/v1/admin/maintenance/records/{id}", Actor.Staff,
            (o, f) => Json($$"""{"car_id":"{{f.Car}}"}"""), (o, f) => $"{V1}/admin/maintenance/records/{o.MaintenanceRecord}", ownRows: true),
        Refuse("PUT /api/v1/admin/maintenance/records/{id}", Actor.Staff,
            (o, f) => Json($$"""{"maintenance_type_id":"{{f.MaintenanceType}}"}"""), (o, f) => $"{V1}/admin/maintenance/records/{o.MaintenanceRecord}", ownRows: true),
        Hide("PUT /api/v1/admin/maintenance/records/{id}/complete", Actor.Staff, (o, f) => $"{V1}/admin/maintenance/records/{f.MaintenanceRecord}/complete", (o, f) => Json("{}")),

        // Admin: cars.
        Hide("GET /api/v1/admin/cars/{id}", Actor.Staff, (o, f) => $"{V1}/admin/cars/{f.Car}"),
        Hide("PUT /api/v1/admin/cars/{id}", Actor.Staff, (o, f) => $"{V1}/admin/cars/{f.Car}", (o, f) => Json("""{"color":"Red"}""")),
        Refuse("PUT /api/v1/admin/cars/{id}", Actor.Staff, (o, f) => Json($$"""{"home_branch_id":"{{f.Location}}"}"""), (o, f) => $"{V1}/admin/cars/{o.Car}", ownRows: true),
        Refuse("POST /api/v1/admin/cars", Actor.Staff, (o, f) => Json($$"""
            {"brand":"Matrix","model":"Refused","year":2030,"category":"economy","fuel":"petrol","transmission":"manual",
             "price_per_day":10,"home_branch_id":"{{f.Location}}"}
            """)),
        Hide("DELETE /api/v1/admin/cars/{id}", Actor.Staff, (o, f) => $"{V1}/admin/cars/{f.Car}"),
        Hide("PATCH /api/v1/admin/cars/{id}/toggle", Actor.Staff, (o, f) => $"{V1}/admin/cars/{f.Car}/toggle"),
        Hide("POST /api/v1/admin/cars/{id}/images/url", Actor.Staff, (o, f) => $"{V1}/admin/cars/{f.Car}/images/url", (o, f) => Json("""{"url":"/uploads/matrix.webp"}""")),
        Hide("POST /api/v1/admin/cars/{id}/images", Actor.Staff, (o, f) => $"{V1}/admin/cars/{f.Car}/images", (o, f) => Image()),
        Hide("DELETE /api/v1/admin/cars/{carId}/images/{imageId}", Actor.Staff, (o, f) => $"{V1}/admin/cars/{f.Car}/images/{f.Image}"),
        new("DELETE /api/v1/admin/cars/{carId}/images/{imageId}", Actor.Staff, Expect.Hidden, (o, f) => $"{V1}/admin/cars/{o.Car}/images/{f.Image}"),

        // Admin: blog.
        Read("GET /api/v1/admin/blog", Actor.Staff),
        Hide("PUT /api/v1/admin/blog/{id}", Actor.Staff, (o, f) => $"{V1}/admin/blog/{f.Blog}", (o, f) => Json("""{"title":"Matrix"}""")),
        Hide("DELETE /api/v1/admin/blog/{id}", Actor.Staff, (o, f) => $"{V1}/admin/blog/{f.Blog}"),

        // Admin: deliveries.
        Read("GET /api/v1/admin/deliveries", Actor.Staff),
        Refuse("POST /api/v1/admin/deliveries", Actor.Staff,
            (o, f) => Json($$"""{"reservation_id":"{{f.Reservation}}","driver_id":"{{o.Owner}}","type":"delivery"}""")),
        Refuse("POST /api/v1/admin/deliveries", Actor.Staff,
            (o, f) => Json($$"""{"reservation_id":"{{o.Reservation}}","driver_id":"{{f.Owner}}","type":"delivery"}""")),
        Read("GET /api/v1/admin/deliveries/drivers", Actor.Staff),
        Read("GET /api/v1/admin/deliveries/reservations", Actor.Staff),
        Hide("PUT /api/v1/admin/deliveries/{id}/status", Actor.Staff, (o, f) => $"{V1}/admin/deliveries/{f.Delivery}/status", (o, f) => Json("""{"status":"arrived"}""")),
        Hide("POST /api/v1/admin/deliveries/{id}/location", Actor.Staff, (o, f) => $"{V1}/admin/deliveries/{f.Delivery}/location", (o, f) => Json("""{"lat":42,"lng":21}""")),
        // Like an unknown delivery: an empty track.
        new("GET /api/v1/admin/deliveries/{id}/locations", Actor.Staff, Expect.Listed, (o, f) => $"{V1}/admin/deliveries/{f.Delivery}/locations"),
        new("GET /api/v1/admin/deliveries/{id}/location/latest", Actor.Staff, Expect.Listed, (o, f) => $"{V1}/admin/deliveries/{f.Delivery}/location/latest"),

        // Admin: reservations.
        Read("GET /api/v1/admin/reservations", Actor.Staff),
        new("GET /api/v1/admin/reservations", Actor.Staff, Expect.Listed, (o, f) => $"{V1}/admin/reservations?car_id={f.Car}"),
        Refuse("POST /api/v1/admin/reservations", Actor.Staff, (o, f) => AdminBooking(f.Car, o.Location, o.Location)),
        Refuse("POST /api/v1/admin/reservations", Actor.Staff, (o, f) => AdminBooking(o.Car, f.Location, o.Location)),
        Refuse("POST /api/v1/admin/reservations", Actor.Staff, (o, f) => AdminBooking(o.Car, o.Location, f.Location)),
        Refuse("POST /api/v1/admin/reservations", Actor.Staff, (o, f) => AdminBooking(o.Car, o.Location, o.Location, f.Extra)),
        Read("GET /api/v1/admin/reservations/calendar", Actor.Staff),
        Hide("PUT /api/v1/admin/reservations/{id}/status", Actor.Staff, (o, f) => $"{V1}/admin/reservations/{f.Reservation}/status", (o, f) => Json("""{"status":"active"}""")),
        Hide("PUT /api/v1/admin/reservations/{id}/extend", Actor.Staff, (o, f) => $"{V1}/admin/reservations/{f.Reservation}/extend", (o, f) => Json("""{"extra_days":1}""")),
        Hide("GET /api/v1/admin/reservations/{id}/invoice", Actor.Staff, (o, f) => $"{V1}/admin/reservations/{f.Reservation}/invoice"),
        Hide("GET /api/v1/admin/billing/invoices/{invoiceId}/pdf", Actor.Staff, (o, f) => $"{V1}/admin/billing/invoices/{f.BillingInvoice}/pdf"),

        // Admin: rental drivers (ADR 12).
        Hide("GET /api/v1/admin/reservations/{reservationId}/drivers", Actor.Staff, (o, f) => $"{V1}/admin/reservations/{f.Reservation}/drivers"),
        Hide("POST /api/v1/admin/reservations/{reservationId}/drivers", Actor.Staff, (o, f) => $"{V1}/admin/reservations/{f.Reservation}/drivers", (o, f) => DriverBody()),
        Hide("PUT /api/v1/admin/reservations/{reservationId}/drivers/{driverId}", Actor.Staff,
            (o, f) => $"{V1}/admin/reservations/{f.CompletedReservation}/drivers/{f.Driver}", (o, f) => DriverBody()),
        Hide("PUT /api/v1/admin/reservations/{reservationId}/drivers/{driverId}", Actor.Staff,
            (o, f) => $"{V1}/admin/reservations/{o.CompletedReservation}/drivers/{f.Driver}", (o, f) => DriverBody()),
        Hide("DELETE /api/v1/admin/reservations/{reservationId}/drivers/{driverId}", Actor.Staff,
            (o, f) => $"{V1}/admin/reservations/{o.CompletedReservation}/drivers/{f.Driver}"),
        Hide("DELETE /api/v1/admin/reservations/{reservationId}/drivers/{driverId}", Actor.Staff,
            (o, f) => $"{V1}/admin/reservations/{f.CompletedReservation}/drivers/{f.Driver}"),
        // Admin: document scans (ADR 15), by another company's rental or with its driver on one's own.
        Hide("GET /api/v1/admin/reservations/{reservationId}/drivers/{driverId}/scans", Actor.Staff,
            (o, f) => $"{V1}/admin/reservations/{f.CompletedReservation}/drivers/{f.Driver}/scans"),
        Hide("GET /api/v1/admin/reservations/{reservationId}/drivers/{driverId}/scans", Actor.Staff,
            (o, f) => $"{V1}/admin/reservations/{o.CompletedReservation}/drivers/{f.Driver}/scans"),
        Hide("GET /api/v1/admin/reservations/{reservationId}/drivers/{driverId}/scans/{scanId}/file", Actor.Staff,
            (o, f) => $"{V1}/admin/reservations/{f.CompletedReservation}/drivers/{f.Driver}/scans/{f.Scan}/file"),
        Hide("GET /api/v1/admin/reservations/{reservationId}/drivers/{driverId}/scans/{scanId}/file", Actor.Staff,
            (o, f) => $"{V1}/admin/reservations/{o.CompletedReservation}/drivers/{o.Driver}/scans/{f.Scan}/file"),
        Hide("POST /api/v1/admin/reservations/{reservationId}/drivers/{driverId}/scans", Actor.Staff,
            (o, f) => $"{V1}/admin/reservations/{o.CompletedReservation}/drivers/{f.Driver}/scans"),
        Hide("DELETE /api/v1/admin/reservations/{reservationId}/drivers/{driverId}/scans/{scanId}", Actor.Staff,
            (o, f) => $"{V1}/admin/reservations/{f.CompletedReservation}/drivers/{f.Driver}/scans/{f.Scan}"),
        Hide("DELETE /api/v1/admin/reservations/{reservationId}/drivers/{driverId}/scans/{scanId}", Actor.Staff,
            (o, f) => $"{V1}/admin/reservations/{o.CompletedReservation}/drivers/{o.Driver}/scans/{f.Scan}"),
        Hide("PUT /api/v1/admin/reservations/{reservationId}/drivers/{driverId}/retention-hold", Actor.Staff,
            (o, f) => $"{V1}/admin/reservations/{o.CompletedReservation}/drivers/{f.Driver}/retention-hold", (o, f) => Json("""{"retention_hold":true}""")),

        // Admin: overview, customers, messages, settings.
        Read("GET /api/v1/admin/dashboard", Actor.Staff),
        Read("GET /api/v1/admin/revenue", Actor.Staff),
        Read("GET /api/v1/admin/customers", Actor.Staff),
        Hide("GET /api/v1/admin/customers/{id}", Actor.Staff, (o, f) => $"{V1}/admin/customers/{f.Customer}"),
        Read("GET /api/v1/admin/messages", Actor.Staff),
        Hide("PUT /api/v1/admin/messages/{id}/read", Actor.Staff, (o, f) => $"{V1}/admin/messages/{f.Message}/read"),
        Read("GET /api/v1/admin/settings", Actor.Staff),
        Read("GET /api/v1/admin/support-sessions", Actor.Staff),
    ];

    /// <summary>A list or read of the caller's own data, at the route's own path.</summary>
    private static Probe Read(string route, Actor actor) =>
        new(route, actor, Expect.Listed, (o, f) => route[(route.IndexOf(' ', StringComparison.Ordinal) + 1)..]);

    /// <summary>A route given another tenant's id: 404.</summary>
    private static Probe Hide(string route, Actor actor, Func<TenantIds, TenantIds, string> path, Func<TenantIds, TenantIds, HttpContent?>? body = null) =>
        new(route, actor, Expect.Hidden, path, body);

    /// <summary>A write whose body names another tenant's row: refused. At the route's own path unless <paramref name="path"/> is given.</summary>
    private static Probe Refuse(string route, Actor actor, Func<TenantIds, TenantIds, HttpContent?> body, Func<TenantIds, TenantIds, string>? path = null, bool ownRows = false) =>
        new(route, actor, Expect.Refused, path ?? ((o, f) => route[(route.IndexOf(' ', StringComparison.Ordinal) + 1)..]), body)
        {
            // A probe on the prober's own row needs a tenant that has one: never the initial tenant.
            WritesOwnTenant = ownRows,
        };

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private static StringContent DriverBody() => Json("""
        {"is_primary":false,"full_name":"Matrix","date_of_birth":"1990-04-02","licence_number":"MX-1","licence_country":"XK",
         "licence_categories":"B","licence_issued_on":"2010-05-01","licence_expires_on":"2040-05-01",
         "id_document_type":"passport","id_document_number":"MX-2","id_document_expires_on":"2040-05-01"}
        """);

    private static StringContent StoreBooking(string car, string pickup, string dropoff, string? extra = null) => Json($$"""
        {"car_id":"{{car}}","pickup_location":"{{pickup}}","dropoff_location":"{{dropoff}}",
         "pickup_date":"2033-02-01T10:00:00","dropoff_date":"2033-02-03T10:00:00",
         "guest_name":"Matrix","guest_email":"matrix@example.test","guest_phone":"+38344111222"{{Extras(extra)}}}
        """);

    private static StringContent AdminBooking(string car, string pickup, string dropoff, string? extra = null) => Json($$"""
        {"car_id":"{{car}}","pickup_location":"{{pickup}}","dropoff_location":"{{dropoff}}",
         "pickup_date":"2033-03-01T10:00:00","dropoff_date":"2033-03-03T10:00:00","customer_name":"Matrix"{{Extras(extra)}}}
        """);

    private static string Extras(string? extra) => extra is null ? "" : $$""","extras":[{"extra_id":"{{extra}}","quantity":1}]""";

    private static MultipartFormDataContent Image()
    {
        var part = new ByteArrayContent(UploadApiTests.Png(8, 8));
        part.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        return new MultipartFormDataContent { { part, "images", "matrix.png" } };
    }
}
