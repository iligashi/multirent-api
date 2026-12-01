using System.Text.Json;

namespace NexoraRent.Core.Maintenance;

/// <summary>A row of <c>maintenance_types</c>.</summary>
public sealed record MaintenanceType
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public int? IntervalKm { get; init; }
    public int? IntervalDays { get; init; }
    public decimal? EstimatedCost { get; init; }
    public bool? IsActive { get; init; }
}

/// <summary>A row of <c>maintenance_records</c> with its type's name (<c>mr.*, mt.name AS type_name</c>).</summary>
public record MaintenanceRecord
{
    public required string Id { get; init; }
    public required string CarId { get; init; }
    public required string MaintenanceTypeId { get; init; }
    public string? Status { get; init; }
    public DateTime? ScheduledDate { get; init; }
    public DateTime? CompletedDate { get; init; }
    public int? MileageAtService { get; init; }
    public int? NextDueMileage { get; init; }
    public DateTime? NextDueDate { get; init; }
    public decimal? Cost { get; init; }
    public string? Vendor { get; init; }
    public string? Notes { get; init; }
    public string? CreatedBy { get; init; }
    public DateTime? CreatedAt { get; init; }
    public DateTime? UpdatedAt { get; init; }
    public string? TypeName { get; init; }
}

/// <summary>A record in a list or alert, with its car.</summary>
public sealed record MaintenanceRecordWithCar : MaintenanceRecord
{
    public string? CarBrand { get; init; }
    public string? CarModel { get; init; }
}

public sealed record MaintenanceRecordPage(IReadOnlyList<MaintenanceRecordWithCar> Records, int Total);

public sealed record MaintenanceAlerts(IReadOnlyList<MaintenanceRecordWithCar> Upcoming, IReadOnlyList<MaintenanceRecordWithCar> Overdue);

public sealed record NewMaintenanceType(string Name, string? Description, int? IntervalDays, int? IntervalKm);

public sealed record MaintenanceTypeChanges
{
    public FieldChange<string> Name { get; init; }
    public FieldChange<string?> Description { get; init; }
    public FieldChange<int?> IntervalDays { get; init; }
    public FieldChange<int?> IntervalKm { get; init; }

    public bool IsEmpty => !Name.IsSet && !Description.IsSet && !IntervalDays.IsSet && !IntervalKm.IsSet;
}

public sealed record NewMaintenanceRecord(string CarId, string MaintenanceTypeId, DateOnly ScheduledDate, string? Notes, string? Vendor);

public sealed record MaintenanceRecordChanges
{
    public FieldChange<string> CarId { get; init; }
    public FieldChange<string> MaintenanceTypeId { get; init; }
    public FieldChange<DateOnly?> ScheduledDate { get; init; }
    public FieldChange<string> Status { get; init; }
    public FieldChange<string?> Notes { get; init; }
    public FieldChange<string?> Vendor { get; init; }
    public FieldChange<decimal?> Cost { get; init; }
    public FieldChange<int?> MileageAtService { get; init; }

    public bool IsEmpty =>
        !CarId.IsSet && !MaintenanceTypeId.IsSet && !ScheduledDate.IsSet && !Status.IsSet
        && !Notes.IsSet && !Vendor.IsSet && !Cost.IsSet && !MileageAtService.IsSet;
}

/// <summary>The optional values of <c>PUT /records/:id/complete</c>.</summary>
public sealed record MaintenanceCompletion(FieldChange<decimal?> Cost, FieldChange<int?> MileageAtService);

public enum MaintenanceWriteStatus
{
    Saved,
    NotFound,
    CarNotFound,
    TypeNotFound,
    AlreadyCompleted,
}

public sealed record MaintenanceWrite<T>(MaintenanceWriteStatus Status, T? Value = default);

/// <summary>The statuses of the <c>maintenance_records.status</c> enum.</summary>
public static class MaintenanceStatuses
{
    public const string Completed = "completed";

    public static readonly IReadOnlyList<string> All = ["scheduled", "in_progress", Completed, "cancelled", "overdue"];
}

/// <summary>Reads the bodies of the <c>/admin/maintenance</c> writes.</summary>
public static class MaintenanceRequest
{
    public const string TypeNameRequiredMessage = "name is required";
    public const string RecordRequiredMessage = "car_id, maintenance_type_id, and scheduled_date are required";
    public const string NoFieldsMessage = "No fields to update";

    private const int MaxNameLength = 100;
    private const int MaxIdLength = 36;
    private const int MaxVendorLength = 200;
    private const int MaxTextLength = BodyReader.TextColumnBytes;

    public static (NewMaintenanceType? Type, string? Error) ReadNewType(JsonElement body)
    {
        var reader = new BodyReader(body);
        if (!reader.IsTruthy("name"))
        {
            return (null, TypeNameRequiredMessage);
        }

        var name = reader.RequiredText("name", MaxNameLength);
        var description = reader.OptionalText("description", MaxTextLength);

        // `interval_days || null`: missing or 0 (the number or the text "0") is no interval.
        var days = Interval(reader, "interval_days");
        var km = Interval(reader, "interval_km");

        return reader.Error is null ? (new NewMaintenanceType(name!, description, days, km), null) : (null, reader.Error);
    }

    public static (MaintenanceTypeChanges? Changes, string? Error) ReadTypeChanges(JsonElement body)
    {
        var reader = new BodyReader(body);
        var changes = new MaintenanceTypeChanges();

        if (reader.Has("name", out _)) changes = changes with { Name = reader.RequiredText("name", MaxNameLength)! };
        if (reader.Has("description", out _)) changes = changes with { Description = reader.NullableText("description", MaxTextLength) };
        if (reader.Has("interval_days", out _)) changes = changes with { IntervalDays = reader.NullableWholeNumber("interval_days", 0) };
        if (reader.Has("interval_km", out _)) changes = changes with { IntervalKm = reader.NullableWholeNumber("interval_km", 0) };

        return Finish(reader, changes, changes.IsEmpty);
    }

    public static (NewMaintenanceRecord? Record, string? Error) ReadNewRecord(JsonElement body)
    {
        var reader = new BodyReader(body);
        if (!reader.IsTruthy("car_id") || !reader.IsTruthy("maintenance_type_id") || !reader.IsTruthy("scheduled_date"))
        {
            return (null, RecordRequiredMessage);
        }

        var carId = reader.RequiredText("car_id", MaxIdLength);
        var typeId = reader.RequiredText("maintenance_type_id", MaxIdLength);
        var date = reader.RequiredDate("scheduled_date");
        var notes = reader.OptionalText("notes", MaxTextLength);
        var vendor = reader.OptionalText("vendor", MaxVendorLength);

        return reader.Error is null ? (new NewMaintenanceRecord(carId!, typeId!, date, notes, vendor), null) : (null, reader.Error);
    }

    public static (MaintenanceRecordChanges? Changes, string? Error) ReadRecordChanges(JsonElement body)
    {
        var reader = new BodyReader(body);
        var changes = new MaintenanceRecordChanges();

        if (reader.Has("car_id", out _)) changes = changes with { CarId = reader.RequiredText("car_id", MaxIdLength)! };
        if (reader.Has("maintenance_type_id", out _)) changes = changes with { MaintenanceTypeId = reader.RequiredText("maintenance_type_id", MaxIdLength)! };
        if (reader.Has("scheduled_date", out _)) changes = changes with { ScheduledDate = reader.NullableDate("scheduled_date") };
        if (reader.Has("status", out _)) changes = changes with { Status = reader.OneOf("status", MaintenanceStatuses.All)! };
        if (reader.Has("notes", out _)) changes = changes with { Notes = reader.NullableText("notes", MaxTextLength) };
        if (reader.Has("vendor", out _)) changes = changes with { Vendor = reader.NullableText("vendor", MaxVendorLength) };
        if (reader.Has("cost", out _)) changes = changes with { Cost = reader.NullableAmount("cost") };
        if (reader.Has("mileage_at_service", out _)) changes = changes with { MileageAtService = reader.NullableWholeNumber("mileage_at_service", 0) };

        return Finish(reader, changes, changes.IsEmpty);
    }

    public static (MaintenanceCompletion? Completion, string? Error) ReadCompletion(JsonElement body)
    {
        var reader = new BodyReader(body);
        FieldChange<decimal?> cost = default;
        FieldChange<int?> mileage = default;
        if (reader.Has("cost", out _)) cost = reader.NullableAmount("cost");
        if (reader.Has("mileage_at_service", out _)) mileage = reader.NullableWholeNumber("mileage_at_service", 0);

        return reader.Error is null ? (new MaintenanceCompletion(cost, mileage), null) : (null, reader.Error);
    }

    private static int? Interval(BodyReader reader, string key) =>
        reader.IsTruthy(key) && reader.WholeNumber(key, 0) is var value and > 0 ? value : null;

    private static (T? Changes, string? Error) Finish<T>(BodyReader reader, T changes, bool isEmpty)
        where T : class
    {
        if (reader.Error is not null)
        {
            return (null, reader.Error);
        }

        return isEmpty ? (null, NoFieldsMessage) : (changes, null);
    }
}

/// <summary>Mirrors <c>server/src/routes/admin.maintenance.routes.js</c>.</summary>
public interface IMaintenanceRepository
{
    Task<IReadOnlyList<MaintenanceType>> ListTypesAsync(string tenantId, CancellationToken cancellationToken);

    Task<MaintenanceType> CreateTypeAsync(string tenantId, NewMaintenanceType type, CancellationToken cancellationToken);

    Task<bool> TypeExistsAsync(string tenantId, string id, CancellationToken cancellationToken);

    Task<MaintenanceType?> UpdateTypeAsync(string tenantId, string id, MaintenanceTypeChanges changes, CancellationToken cancellationToken);

    /// <param name="carId">Null lists every car.</param>
    /// <param name="status">Null lists every status.</param>
    Task<MaintenanceRecordPage> ListRecordsAsync(string tenantId, string? carId, string? status, Paging paging, CancellationToken cancellationToken);

    Task<MaintenanceAlerts> AlertsAsync(string tenantId, CancellationToken cancellationToken);

    Task<MaintenanceWrite<MaintenanceRecord>> CreateRecordAsync(string tenantId, NewMaintenanceRecord record, string createdBy, CancellationToken cancellationToken);

    Task<MaintenanceWrite<MaintenanceRecord>> UpdateRecordAsync(string tenantId, string id, MaintenanceRecordChanges changes, CancellationToken cancellationToken);

    /// <summary>
    /// Completes the record and, when a cost above 0 is given, records it as a repair expense, in
    /// one transaction.
    /// </summary>
    Task<MaintenanceWrite<MaintenanceRecord>> CompleteRecordAsync(string tenantId, 
        string id, MaintenanceCompletion completion, string completedBy, CancellationToken cancellationToken);

    Task<bool> RecordExistsAsync(string tenantId, string id, CancellationToken cancellationToken);
}
