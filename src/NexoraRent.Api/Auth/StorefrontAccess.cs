using NexoraRent.Api.Http;
using NexoraRent.Core.Tenancy;

namespace NexoraRent.Api.Auth;

/// <summary>
/// The tenant of a public (storefront) request (docs/adr/0005-tenant-resolution.md).
/// <list type="bullet">
/// <item>With <c>X-Nexora-Host</c>: the host counts only with the edge key
/// (<see cref="StorefrontEdge"/>), and must be a verified domain of an open tenant and brand.
/// Anything else is a 404, so a forged or unknown host never falls back to another store.</item>
/// <item>Without it: the tenant that owns the existing data (<see cref="IDataTenant"/>), as the
/// single-company site works today, unless <see cref="StorefrontEdge.RequireHost"/> is set.</item>
/// </list>
/// A customer's token works only in its own tenant's stores: 401 "Invalid token" in any other.
/// <see cref="RequireCustomer"/> makes a route a customer's own (staff identities do not book).
/// </summary>
internal static class StorefrontAccess
{
    private const string TenantItem = "nexora.storefront_tenant";
    private const string BrandItem = "nexora.storefront_brand";

    /// <summary>A storefront route or route group: resolves the request's tenant first.</summary>
    public static TBuilder RequireStorefront<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter(new StorefrontFilter());

    /// <summary>A route of a signed-in customer of the store's tenant: 403 for a staff token.</summary>
    public static TBuilder RequireCustomer<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        builder.RequireAuthorization();
        builder.AddEndpointFilter(new CustomerFilter());
        return builder;
    }

    internal static string? Get(HttpContext context) => context.Items[TenantItem] as string;

    /// <summary>The brand of the request's host (ADR 11); null without a host.</summary>
    internal static string? GetBrand(HttpContext context) => context.Items[BrandItem] as string;

    private static IResult StoreNotFound() => ErrorHandling.Error(StatusCodes.Status404NotFound, "Store not found");

    private sealed class StorefrontFilter : IEndpointFilter
    {
        public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
        {
            var http = context.HttpContext;
            var services = http.RequestServices;
            var edge = services.GetRequiredService<StorefrontEdge>();

            string? tenantId;
            string? brandId = null;
            if (http.Request.Headers.TryGetValue(StorefrontEdge.HostHeader, out var hosts))
            {
                // One host and one key exactly; a repeated header is not guessed at.
                var key = http.Request.Headers[StorefrontEdge.KeyHeader];
                if (hosts.Count != 1 || key.Count != 1 || !edge.Trusts(key[0])
                    || StorefrontHost.Normalize(hosts[0]) is not { } host
                    || await services.GetRequiredService<IStorefrontRepository>().FindByHostAsync(host, http.RequestAborted) is not { } store)
                {
                    return StoreNotFound();
                }

                tenantId = store.TenantId;
                brandId = store.BrandId;
            }
            else if (edge.RequireHost)
            {
                return StoreNotFound();
            }
            else
            {
                tenantId = await services.GetRequiredService<IDataTenant>().IdAsync(http.RequestAborted);
            }

            if (tenantId is null)
            {
                return ErrorHandling.Error(StatusCodes.Status503ServiceUnavailable, "Store not available");
            }

            // A customer of another tenant: the token is not valid here (ADR 4).
            if (http.CurrentUser() is { IsCustomer: true } customer && !string.Equals(customer.TenantId, tenantId, StringComparison.Ordinal))
            {
                return ErrorHandling.Error(StatusCodes.Status401Unauthorized, "Invalid token");
            }

            http.Items[TenantItem] = tenantId;
            http.Items[BrandItem] = brandId;
            return await next(context);
        }
    }

    private sealed class CustomerFilter : IEndpointFilter
    {
        public ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next) =>
            context.HttpContext.CurrentUser() is { IsCustomer: true }
                ? next(context)
                : ValueTask.FromResult<object?>(ErrorHandling.Error(StatusCodes.Status403Forbidden, "Customer account required"));
    }
}

/// <summary>
/// The tenant a request works in, as a handler parameter: the staff member's tenant behind
/// <see cref="StaffAccess.RequireStaff"/>, the storefront's behind <see cref="StorefrontAccess.RequireStorefront"/>.
/// Never taken from the request body or an unchecked header.
/// <para>
/// Parameters are bound before endpoint filters run, so <see cref="Id"/> is read when the handler
/// uses it, after the filter has resolved the tenant. A route behind neither filter throws: no
/// tenant-owned data is read or written without a tenant.
/// </para>
/// </summary>
internal sealed class RequestTenant
{
    private readonly HttpContext context;

    private RequestTenant(HttpContext context) => this.context = context;

    public string Id =>
        StaffAccess.Get(context)?.TenantId
        ?? StorefrontAccess.Get(context)
        ?? throw new InvalidOperationException("No tenant: the route is behind neither RequireStaff nor RequireStorefront.");

    /// <summary>
    /// The storefront brand whose prices apply (ADR 11): the brand of the request's host, or null
    /// for staff routes and host-less storefront requests, where the car's own prices apply.
    /// </summary>
    public string? BrandId => StaffAccess.Get(context) is null ? StorefrontAccess.GetBrand(context) : null;

    public static ValueTask<RequestTenant?> BindAsync(HttpContext context) => ValueTask.FromResult<RequestTenant?>(new RequestTenant(context));
}
