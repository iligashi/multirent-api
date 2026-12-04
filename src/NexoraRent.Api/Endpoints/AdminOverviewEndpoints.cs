using NexoraRent.Api.Auth;
using NexoraRent.Api.Http;
using NexoraRent.Core;
using NexoraRent.Core.AdminOverview;
using NexoraRent.Core.Messages;
using NexoraRent.Core.Settings;
using NexoraRent.Core.Tenancy;

namespace NexoraRent.Api.Endpoints;

/// <summary>
/// Ported from the dashboard, revenue, customer, message and settings routes of
/// <c>server/src/routes/admin.routes.js</c>. Staff can read; only managers and owners change settings.
/// </summary>
internal static class AdminOverviewEndpoints
{
    private const int DefaultLimit = 20;

    public static RouteGroupBuilder MapAdminOverviewEndpoints(this RouteGroupBuilder api)
    {
        var admin = api.MapGroup("/admin").WithTags("Admin: overview").RequireStaff();

        // Branch-aware (ADR 18): a scoped member's figures cover only their branches.
        admin.MapGet("/dashboard", DashboardAsync).RequirePermission(Permissions.DashboardRead, "Admin access required").BranchAware().WithName("AdminDashboard");
        admin.MapGet("/revenue", RevenueAsync).RequirePermission(Permissions.DashboardRead, "Admin access required").WithName("AdminRevenue");
        admin.MapGet("/customers", ListCustomersAsync).RequirePermission(Permissions.CustomersRead, "Admin access required").WithName("AdminListCustomers");
        admin.MapGet("/customers/{id}", GetCustomerAsync).RequirePermission(Permissions.CustomersRead, "Admin access required").WithName("AdminGetCustomer");
        admin.MapGet("/messages", ListMessagesAsync).RequirePermission(Permissions.MessagesRead, "Admin access required").WithName("AdminListMessages");
        admin.MapPost("/messages/bulk/read", MarkMessagesReadAsync).RequirePermission(Permissions.MessagesUpdate, "Admin access required").WithName("AdminBulkMarkMessagesRead");
        admin.MapPut("/messages/{id}/read", MarkMessageReadAsync).RequirePermission(Permissions.MessagesUpdate, "Admin access required").WithName("AdminMarkMessageRead");
        admin.MapGet("/settings", ListSettingsAsync).RequirePermission(Permissions.SettingsRead, "Admin access required").WithName("AdminListSettings");
        admin.MapPut("/settings", SaveSettingsAsync).RequirePermission(Permissions.SettingsManage).WithName("AdminSaveSettings");

        return api;
    }

    private static async Task<IResult> DashboardAsync(HttpContext context, RequestTenant tenant, IAdminOverviewRepository repository, CancellationToken cancellationToken) =>
        Results.Ok(await repository.DashboardAsync(tenant.Id, context.Staff().BranchIds, cancellationToken));

    private static async Task<IResult> RevenueAsync(string? period, RequestTenant tenant, IAdminOverviewRepository repository, CancellationToken cancellationToken) =>
        Results.Ok(await repository.RevenueAsync(tenant.Id, RevenuePeriods.Interval(period), cancellationToken));

    private static async Task<IResult> ListCustomersAsync(
        string? search, string? page, string? limit, RequestTenant tenant, IAdminOverviewRepository repository, CancellationToken cancellationToken)
    {
        var paging = Paging.FromRaw(page, limit, DefaultLimit);
        var customers = await repository.ListCustomersAsync(tenant.Id, string.IsNullOrEmpty(search) ? null : search, paging, cancellationToken);
        return Results.Ok(new { customers });
    }

    private static async Task<IResult> GetCustomerAsync(string id, RequestTenant tenant, IAdminOverviewRepository repository, CancellationToken cancellationToken) =>
        await repository.GetCustomerAsync(tenant.Id, id, cancellationToken) is { } customer
            ? Results.Ok(new { customer })
            : ErrorHandling.Error(StatusCodes.Status404NotFound, "Customer not found");

    private static async Task<IResult> ListMessagesAsync(RequestTenant tenant, IContactMessageRepository repository, CancellationToken cancellationToken) =>
        Results.Ok(new { messages = await repository.ListAsync(tenant.Id, cancellationToken) });

    private static async Task<IResult> MarkMessageReadAsync(string id, RequestTenant tenant, IContactMessageRepository repository, CancellationToken cancellationToken) =>
        await repository.MarkReadAsync(tenant.Id, id, cancellationToken)
            ? Results.Ok(new { message = "Marked as read" })
            : ErrorHandling.Error(StatusCodes.Status404NotFound, "Message not found");

    private static async Task<IResult> MarkMessagesReadAsync(HttpContext context, RequestTenant tenant, IContactMessageRepository repository, CancellationToken cancellationToken)
    {
        var (_, ids, error) = await BulkActions.ReadAsync(context.Request, cancellationToken);
        return error ?? await BulkActions.RunAsync(context, ids, new { is_read = true }, async (id, token) =>
            await repository.MarkReadAsync(tenant.Id, id, token) ? null : "Message not found");
    }

    private static async Task<IResult> ListSettingsAsync(RequestTenant tenant, ISettingsRepository repository, CancellationToken cancellationToken) =>
        Results.Ok(new { settings = await repository.ListAsync(tenant.Id, cancellationToken) });

    private static async Task<IResult> SaveSettingsAsync(HttpContext context, RequestTenant tenant, ISettingsRepository repository, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var (settings, error) = SettingsRequest.Read(body);
        if (settings is null)
        {
            return ErrorHandling.Error(StatusCodes.Status400BadRequest, error!);
        }

        await repository.SaveAsync(tenant.Id, settings, cancellationToken);
        return Results.Ok(new { message = "Settings updated" });
    }
}
