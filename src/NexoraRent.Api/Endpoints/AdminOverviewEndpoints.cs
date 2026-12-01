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

        admin.MapGet("/dashboard", DashboardAsync).RequirePermission(Permissions.DashboardRead, "Admin access required").WithName("AdminDashboard");
        admin.MapGet("/revenue", RevenueAsync).RequirePermission(Permissions.DashboardRead, "Admin access required").WithName("AdminRevenue");
        admin.MapGet("/customers", ListCustomersAsync).RequirePermission(Permissions.CustomersRead, "Admin access required").WithName("AdminListCustomers");
        admin.MapGet("/customers/{id}", GetCustomerAsync).RequirePermission(Permissions.CustomersRead, "Admin access required").WithName("AdminGetCustomer");
        admin.MapGet("/messages", ListMessagesAsync).RequirePermission(Permissions.MessagesRead, "Admin access required").WithName("AdminListMessages");
        admin.MapPut("/messages/{id}/read", MarkMessageReadAsync).RequirePermission(Permissions.MessagesUpdate, "Admin access required").WithName("AdminMarkMessageRead");
        admin.MapGet("/settings", ListSettingsAsync).RequirePermission(Permissions.SettingsRead, "Admin access required").WithName("AdminListSettings");
        admin.MapPut("/settings", SaveSettingsAsync).RequirePermission(Permissions.SettingsManage).WithName("AdminSaveSettings");

        return api;
    }

    private static async Task<IResult> DashboardAsync(IAdminOverviewRepository repository, CancellationToken cancellationToken) =>
        Results.Ok(await repository.DashboardAsync(cancellationToken));

    private static async Task<IResult> RevenueAsync(string? period, IAdminOverviewRepository repository, CancellationToken cancellationToken) =>
        Results.Ok(await repository.RevenueAsync(RevenuePeriods.Interval(period), cancellationToken));

    private static async Task<IResult> ListCustomersAsync(
        string? search, string? page, string? limit, IAdminOverviewRepository repository, CancellationToken cancellationToken)
    {
        var paging = Paging.FromRaw(page, limit, DefaultLimit);
        var customers = await repository.ListCustomersAsync(string.IsNullOrEmpty(search) ? null : search, paging, cancellationToken);
        return Results.Ok(new { customers });
    }

    private static async Task<IResult> GetCustomerAsync(string id, IAdminOverviewRepository repository, CancellationToken cancellationToken) =>
        await repository.GetCustomerAsync(id, cancellationToken) is { } customer
            ? Results.Ok(new { customer })
            : ErrorHandling.Error(StatusCodes.Status404NotFound, "Customer not found");

    private static async Task<IResult> ListMessagesAsync(IContactMessageRepository repository, CancellationToken cancellationToken) =>
        Results.Ok(new { messages = await repository.ListAsync(cancellationToken) });

    private static async Task<IResult> MarkMessageReadAsync(string id, IContactMessageRepository repository, CancellationToken cancellationToken) =>
        await repository.MarkReadAsync(id, cancellationToken)
            ? Results.Ok(new { message = "Marked as read" })
            : ErrorHandling.Error(StatusCodes.Status404NotFound, "Message not found");

    private static async Task<IResult> ListSettingsAsync(ISettingsRepository repository, CancellationToken cancellationToken) =>
        Results.Ok(new { settings = await repository.ListAsync(cancellationToken) });

    private static async Task<IResult> SaveSettingsAsync(HttpContext context, ISettingsRepository repository, CancellationToken cancellationToken)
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

        await repository.SaveAsync(settings, cancellationToken);
        return Results.Ok(new { message = "Settings updated" });
    }
}
