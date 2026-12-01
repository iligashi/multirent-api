using NexoraRent.Api.Auth;
using NexoraRent.Api.Http;
using NexoraRent.Core;
using NexoraRent.Core.Maintenance;
using NexoraRent.Core.Tenancy;

namespace NexoraRent.Api.Endpoints;

/// <summary>
/// Ported from <c>server/src/routes/admin.maintenance.routes.js</c>. Staff can read types, records
/// and alerts; every write needs a manager or owner.
/// </summary>
internal static class AdminMaintenanceEndpoints
{
    private const int DefaultLimit = 20;
    private const string TypeNotFound = "Maintenance type not found";
    private const string RecordNotFound = "Record not found";

    public static RouteGroupBuilder MapAdminMaintenanceEndpoints(this RouteGroupBuilder api)
    {
        var maintenance = api.MapGroup("/admin/maintenance").WithTags("Admin: maintenance").RequireStaff(Permissions.MaintenanceRead);

        maintenance.MapGet("/types", ListTypesAsync).WithName("AdminListMaintenanceTypes");
        maintenance.MapPost("/types", CreateTypeAsync).RequirePermission(Permissions.MaintenanceManage).WithName("AdminCreateMaintenanceType");
        maintenance.MapPut("/types/{id}", UpdateTypeAsync).RequirePermission(Permissions.MaintenanceManage).WithName("AdminUpdateMaintenanceType");
        maintenance.MapGet("/records", ListRecordsAsync).WithName("AdminListMaintenanceRecords");
        maintenance.MapGet("/alerts", AlertsAsync).WithName("AdminMaintenanceAlerts");
        maintenance.MapGet("/car/{carId}", ListForCarAsync).WithName("AdminListCarMaintenance");
        maintenance.MapPost("/records", CreateRecordAsync).RequirePermission(Permissions.MaintenanceManage).WithName("AdminCreateMaintenanceRecord");
        maintenance.MapPut("/records/{id}", UpdateRecordAsync).RequirePermission(Permissions.MaintenanceManage).WithName("AdminUpdateMaintenanceRecord");
        maintenance.MapPut("/records/{id}/complete", CompleteRecordAsync).RequirePermission(Permissions.MaintenanceManage).WithName("AdminCompleteMaintenanceRecord");

        return api;
    }

    private static async Task<IResult> ListTypesAsync(RequestTenant tenant, IMaintenanceRepository repository, CancellationToken cancellationToken) =>
        Results.Ok(new { types = await repository.ListTypesAsync(tenant.Id, cancellationToken) });

    private static async Task<IResult> CreateTypeAsync(HttpContext context, RequestTenant tenant, IMaintenanceRepository repository, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var (type, error) = MaintenanceRequest.ReadNewType(body);
        return type is null
            ? ErrorHandling.Error(StatusCodes.Status400BadRequest, error!)
            : Results.Json(new { type = await repository.CreateTypeAsync(tenant.Id, type, cancellationToken) }, statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> UpdateTypeAsync(string id, HttpContext context, RequestTenant tenant, IMaintenanceRepository repository, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        // Express checks that the type exists before it looks at the body.
        if (!await repository.TypeExistsAsync(tenant.Id, id, cancellationToken))
        {
            return ErrorHandling.Error(StatusCodes.Status404NotFound, TypeNotFound);
        }

        var (changes, error) = MaintenanceRequest.ReadTypeChanges(body);
        if (changes is null)
        {
            return ErrorHandling.Error(StatusCodes.Status400BadRequest, error!);
        }

        return await repository.UpdateTypeAsync(tenant.Id, id, changes, cancellationToken) is { } type
            ? Results.Ok(new { type })
            : ErrorHandling.Error(StatusCodes.Status404NotFound, TypeNotFound);
    }

    private static Task<IResult> ListRecordsAsync(
        string? car_id, string? status, string? page, string? limit, RequestTenant tenant, IMaintenanceRepository repository, CancellationToken cancellationToken) =>
        PageAsync(Filter(car_id), Filter(status), page, limit, tenant, repository, cancellationToken);

    private static Task<IResult> ListForCarAsync(
        string carId, string? page, string? limit, RequestTenant tenant, IMaintenanceRepository repository, CancellationToken cancellationToken) =>
        PageAsync(carId, null, page, limit, tenant, repository, cancellationToken);

    private static async Task<IResult> PageAsync(
        string? carId, string? status, string? page, string? limit, RequestTenant tenant, IMaintenanceRepository repository, CancellationToken cancellationToken)
    {
        var paging = Paging.FromRaw(page, limit, DefaultLimit);
        var result = await repository.ListRecordsAsync(tenant.Id, carId, status, paging, cancellationToken);
        return Results.Ok(new
        {
            records = result.Records,
            pagination = new
            {
                page = paging.Page,
                limit = paging.Limit,
                total = result.Total,
                pages = (int)Math.Ceiling(result.Total / (double)paging.Limit),
            },
        });
    }

    private static async Task<IResult> AlertsAsync(RequestTenant tenant, IMaintenanceRepository repository, CancellationToken cancellationToken)
    {
        var alerts = await repository.AlertsAsync(tenant.Id, cancellationToken);
        return Results.Ok(new { upcoming = alerts.Upcoming, overdue = alerts.Overdue });
    }

    private static async Task<IResult> CreateRecordAsync(HttpContext context, RequestTenant tenant, IMaintenanceRepository repository, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var (record, error) = MaintenanceRequest.ReadNewRecord(body);
        if (record is null)
        {
            return ErrorHandling.Error(StatusCodes.Status400BadRequest, error!);
        }

        var result = await repository.CreateRecordAsync(tenant.Id, record, context.CurrentUser()!.Id, cancellationToken);
        return WriteResult(result, StatusCodes.Status201Created);
    }

    private static async Task<IResult> UpdateRecordAsync(string id, HttpContext context, RequestTenant tenant, IMaintenanceRepository repository, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        if (!await repository.RecordExistsAsync(tenant.Id, id, cancellationToken))
        {
            return ErrorHandling.Error(StatusCodes.Status404NotFound, RecordNotFound);
        }

        var (changes, error) = MaintenanceRequest.ReadRecordChanges(body);
        if (changes is null)
        {
            return ErrorHandling.Error(StatusCodes.Status400BadRequest, error!);
        }

        return WriteResult(await repository.UpdateRecordAsync(tenant.Id, id, changes, cancellationToken), StatusCodes.Status200OK);
    }

    private static async Task<IResult> CompleteRecordAsync(string id, HttpContext context, RequestTenant tenant, IMaintenanceRepository repository, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var (completion, error) = MaintenanceRequest.ReadCompletion(body);
        if (completion is null)
        {
            // Express answers a missing record first.
            return await repository.RecordExistsAsync(tenant.Id, id, cancellationToken)
                ? ErrorHandling.Error(StatusCodes.Status400BadRequest, error!)
                : ErrorHandling.Error(StatusCodes.Status404NotFound, RecordNotFound);
        }

        return WriteResult(await repository.CompleteRecordAsync(tenant.Id, id, completion, context.CurrentUser()!.Id, cancellationToken), StatusCodes.Status200OK);
    }

    private static IResult WriteResult(MaintenanceWrite<MaintenanceRecord> result, int successStatus) => result.Status switch
    {
        MaintenanceWriteStatus.NotFound => ErrorHandling.Error(StatusCodes.Status404NotFound, RecordNotFound),
        MaintenanceWriteStatus.CarNotFound => ErrorHandling.Error(StatusCodes.Status400BadRequest, "Car not found"),
        MaintenanceWriteStatus.TypeNotFound => ErrorHandling.Error(StatusCodes.Status400BadRequest, TypeNotFound),
        MaintenanceWriteStatus.AlreadyCompleted => ErrorHandling.Error(StatusCodes.Status400BadRequest, "Record is already completed"),
        _ => Results.Json(new { record = result.Value }, statusCode: successStatus),
    };

    /// <summary><c>if (x)</c> on a query value: empty means no filter.</summary>
    private static string? Filter(string? value) => string.IsNullOrEmpty(value) ? null : value;
}
