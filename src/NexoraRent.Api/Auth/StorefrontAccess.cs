using NexoraRent.Api.Http;
using NexoraRent.Core.Tenancy;

namespace NexoraRent.Api.Auth;

/// <summary>
/// The tenant of a public (storefront) request (docs/adr/0005-tenant-resolution.md).
/// <para>
/// Transitional: until storefront hosts are resolved (<c>X-Nexora-Host</c> with the edge key),
/// every public request belongs to the tenant that owns the existing data (<see cref="IDataTenant"/>),
/// which is what the single-company site does today.
/// </para>
/// </summary>
internal static class StorefrontAccess
{
    private const string TenantItem = "nexora.storefront_tenant";

    /// <summary>A storefront route or route group: resolves the request's tenant first.</summary>
    public static TBuilder RequireStorefront<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter(new StorefrontFilter());

    internal static string? Get(HttpContext context) => context.Items[TenantItem] as string;

    private sealed class StorefrontFilter : IEndpointFilter
    {
        public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
        {
            var http = context.HttpContext;
            var tenantId = await http.RequestServices.GetRequiredService<IDataTenant>().IdAsync(http.RequestAborted);
            if (tenantId is null)
            {
                return ErrorHandling.Error(StatusCodes.Status503ServiceUnavailable, "Store not available");
            }

            http.Items[TenantItem] = tenantId;
            return await next(context);
        }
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

    public static ValueTask<RequestTenant?> BindAsync(HttpContext context) => ValueTask.FromResult<RequestTenant?>(new RequestTenant(context));
}
