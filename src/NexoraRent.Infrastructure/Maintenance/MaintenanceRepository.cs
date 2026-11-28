using Dapper;
using MySqlConnector;
using NexoraRent.Core;
using NexoraRent.Core.Maintenance;
using NexoraRent.Infrastructure.Data;

namespace NexoraRent.Infrastructure.Maintenance;

/// <summary>Mirrors <c>server/src/routes/admin.maintenance.routes.js</c> in the Express API.</summary>
public sealed class MaintenanceRepository(MySqlConnectionFactory connections) : IMaintenanceRepository
{
    private const string TypeColumns = "id, name, description, interval_km, interval_days, estimated_cost, is_active";

    private const string RecordColumns =
        "mr.id, mr.car_id, mr.maintenance_type_id, mr.status, mr.scheduled_date, mr.completed_date, mr.mileage_at_service, " +
        "mr.next_due_mileage, mr.next_due_date, mr.cost, mr.vendor, mr.notes, mr.created_by, mr.created_at, mr.updated_at, mt.name AS type_name";

    private const string RecordWithCarFrom = $"""
        SELECT {RecordColumns}, c.brand AS car_brand, c.model AS car_model
        FROM maintenance_records mr
        LEFT JOIN maintenance_types mt ON mt.id = mr.maintenance_type_id
        LEFT JOIN cars c ON c.id = mr.car_id
        """;

    public async Task<IReadOnlyList<MaintenanceType>> ListTypesAsync(CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        return [.. await connection.QueryAsync<MaintenanceType>(new CommandDefinition(
            $"SELECT {TypeColumns} FROM maintenance_types ORDER BY name, id", cancellationToken: cancellationToken))];
    }

    public async Task<MaintenanceType> CreateTypeAsync(NewMaintenanceType type, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(type);
        var id = Guid.NewGuid().ToString();

        await using var connection = await connections.OpenAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO maintenance_types (id, name, description, interval_days, interval_km)
            VALUES (@id, @Name, @Description, @IntervalDays, @IntervalKm)
            """,
            new { id, type.Name, type.Description, type.IntervalDays, type.IntervalKm },
            cancellationToken: cancellationToken));
        return (await GetTypeAsync(connection, id, cancellationToken))!;
    }

    public async Task<bool> TypeExistsAsync(string id, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        return await ExistsAsync(connection, "maintenance_types", id, cancellationToken);
    }

    public async Task<MaintenanceType?> UpdateTypeAsync(string id, MaintenanceTypeChanges changes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(changes);
        var update = new Update(id);
        update.Set(changes.Name, "name");
        update.Set(changes.Description, "description");
        update.Set(changes.IntervalDays, "interval_days");
        update.Set(changes.IntervalKm, "interval_km");

        await using var connection = await connections.OpenAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            $"UPDATE maintenance_types SET {update.Sql} WHERE id = @id", update.Parameters, cancellationToken: cancellationToken));
        return await GetTypeAsync(connection, id, cancellationToken);
    }

    public async Task<MaintenanceRecordPage> ListRecordsAsync(string? carId, string? status, Paging paging, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(paging);

        // Fixed conditions; only the values are parameters.
        var conditions = new List<string>();
        if (carId is not null) conditions.Add("mr.car_id = @carId");
        if (status is not null) conditions.Add("mr.status = @status");
        var where = conditions.Count > 0 ? "WHERE " + string.Join(" AND ", conditions) : "";
        var parameters = new { carId, status, paging.Limit, paging.Offset };

        await using var connection = await connections.OpenAsync(cancellationToken);

        // The id breaks ties between records on the same day, so pages do not overlap.
        var rows = await connection.QueryAsync<MaintenanceRecordWithCar>(new CommandDefinition(
            $"{RecordWithCarFrom} {where} ORDER BY mr.scheduled_date DESC, mr.id LIMIT @Limit OFFSET @Offset",
            parameters,
            cancellationToken: cancellationToken));
        var total = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            $"SELECT COUNT(*) FROM maintenance_records mr {where}", parameters, cancellationToken: cancellationToken));

        return new MaintenanceRecordPage([.. rows], total);
    }

    public async Task<MaintenanceAlerts> AlertsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        var upcoming = await connection.QueryAsync<MaintenanceRecordWithCar>(new CommandDefinition(
            $"""
            {RecordWithCarFrom}
            WHERE mr.next_due_date IS NOT NULL
              AND mr.next_due_date <= NOW() + INTERVAL 30 DAY
              AND mr.next_due_date > NOW()
              AND mr.status != 'completed'
            ORDER BY mr.next_due_date ASC, mr.id
            """,
            cancellationToken: cancellationToken));
        var overdue = await connection.QueryAsync<MaintenanceRecordWithCar>(new CommandDefinition(
            $"""
            {RecordWithCarFrom}
            WHERE mr.status = 'overdue'
               OR (mr.next_due_date IS NOT NULL AND mr.next_due_date <= NOW() AND mr.status != 'completed')
            ORDER BY mr.next_due_date ASC, mr.id
            """,
            cancellationToken: cancellationToken));
        return new MaintenanceAlerts([.. upcoming], [.. overdue]);
    }

    public async Task<MaintenanceWrite<MaintenanceRecord>> CreateRecordAsync(
        NewMaintenanceRecord record, string createdBy, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        var id = Guid.NewGuid().ToString();

        await using var connection = await connections.OpenAsync(cancellationToken);
        try
        {
            await connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO maintenance_records (id, car_id, maintenance_type_id, scheduled_date, notes, vendor, created_by)
                VALUES (@id, @CarId, @MaintenanceTypeId, @ScheduledDate, @Notes, @Vendor, @createdBy)
                """,
                new { id, record.CarId, record.MaintenanceTypeId, ScheduledDate = ToDate(record.ScheduledDate), record.Notes, record.Vendor, createdBy },
                cancellationToken: cancellationToken));
        }
        catch (MySqlException exception) when (exception.ErrorCode == MySqlErrorCode.NoReferencedRow2)
        {
            return new MaintenanceWrite<MaintenanceRecord>(MissingReference(exception));
        }

        return new MaintenanceWrite<MaintenanceRecord>(MaintenanceWriteStatus.Saved, await GetRecordAsync(connection, null, id, cancellationToken));
    }

    public async Task<MaintenanceWrite<MaintenanceRecord>> UpdateRecordAsync(
        string id, MaintenanceRecordChanges changes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(changes);

        await using var connection = await connections.OpenAsync(cancellationToken);
        var intervalDays = await connection.QuerySingleOrDefaultAsync<IntervalRow>(new CommandDefinition(
            """
            SELECT mt.interval_days AS IntervalDays FROM maintenance_records mr
            LEFT JOIN maintenance_types mt ON mt.id = mr.maintenance_type_id
            WHERE mr.id = @id
            """,
            new { id },
            cancellationToken: cancellationToken));
        if (intervalDays is null)
        {
            return new MaintenanceWrite<MaintenanceRecord>(MaintenanceWriteStatus.NotFound);
        }

        var update = new Update(id);
        update.Set(changes.CarId, "car_id");
        update.Set(changes.MaintenanceTypeId, "maintenance_type_id");
        update.Set(changes.ScheduledDate, "scheduled_date", date => date is { } d ? ToDate(d) : null);
        update.Set(changes.Notes, "notes");
        update.Set(changes.Vendor, "vendor");
        update.Set(changes.Cost, "cost");
        update.Set(changes.MileageAtService, "mileage_at_service");
        update.Set(changes.Status, "status");

        // Completing sets the completion date and, from the record's current type, the next due date.
        if (changes.Status is { IsSet: true, Value: MaintenanceStatuses.Completed })
        {
            update.SetCompleted(intervalDays.IntervalDays);
        }

        try
        {
            await connection.ExecuteAsync(new CommandDefinition(
                $"UPDATE maintenance_records SET {update.Sql} WHERE id = @id", update.Parameters, cancellationToken: cancellationToken));
        }
        catch (MySqlException exception) when (exception.ErrorCode == MySqlErrorCode.NoReferencedRow2)
        {
            return new MaintenanceWrite<MaintenanceRecord>(MissingReference(exception));
        }

        var record = await GetRecordAsync(connection, null, id, cancellationToken);
        return record is null
            ? new MaintenanceWrite<MaintenanceRecord>(MaintenanceWriteStatus.NotFound)
            : new MaintenanceWrite<MaintenanceRecord>(MaintenanceWriteStatus.Saved, record);
    }

    public async Task<MaintenanceWrite<MaintenanceRecord>> CompleteRecordAsync(
        string id, MaintenanceCompletion completion, string completedBy, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(completion);

        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        // Locked so that two completions at once cannot both pass the status check and each add
        // an expense (Express checks and writes in separate statements).
        var current = await connection.QuerySingleOrDefaultAsync<CompletionRow>(new CommandDefinition(
            """
            SELECT mr.car_id AS CarId, mr.maintenance_type_id AS MaintenanceTypeId, mr.status AS Status,
                   mr.vendor AS Vendor, mt.interval_days AS IntervalDays
            FROM maintenance_records mr
            LEFT JOIN maintenance_types mt ON mt.id = mr.maintenance_type_id
            WHERE mr.id = @id
            FOR UPDATE
            """,
            new { id },
            transaction,
            cancellationToken: cancellationToken));
        if (current is null)
        {
            return new MaintenanceWrite<MaintenanceRecord>(MaintenanceWriteStatus.NotFound);
        }

        if (current.Status == MaintenanceStatuses.Completed)
        {
            return new MaintenanceWrite<MaintenanceRecord>(MaintenanceWriteStatus.AlreadyCompleted);
        }

        var update = new Update(id);
        update.SetRaw("status = 'completed'");
        update.Set(completion.Cost, "cost");
        update.Set(completion.MileageAtService, "mileage_at_service");
        update.SetCompleted(current.IntervalDays);
        await connection.ExecuteAsync(new CommandDefinition(
            $"UPDATE maintenance_records SET {update.Sql} WHERE id = @id", update.Parameters, transaction, cancellationToken: cancellationToken));

        // `if (cost !== undefined && parseFloat(cost) > 0)`; the description names the type id, as in Express.
        if (completion.Cost is { IsSet: true, Value: > 0 } cost)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO car_expenses (id, car_id, category, description, amount, expense_date, vendor, created_by)
                VALUES (@expenseId, @CarId, 'repair', @description, @amount, CURDATE(), @Vendor, @completedBy)
                """,
                new
                {
                    expenseId = Guid.NewGuid().ToString(),
                    current.CarId,
                    description = $"Maintenance: {current.MaintenanceTypeId}",
                    amount = cost.Value,
                    Vendor = string.IsNullOrEmpty(current.Vendor) ? null : current.Vendor,
                    completedBy,
                },
                transaction,
                cancellationToken: cancellationToken));
        }

        var record = await GetRecordAsync(connection, transaction, id, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new MaintenanceWrite<MaintenanceRecord>(MaintenanceWriteStatus.Saved, record);
    }

    public async Task<bool> RecordExistsAsync(string id, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        return await ExistsAsync(connection, "maintenance_records", id, cancellationToken);
    }

    /// <summary>Which foreign key failed; the message names the column.</summary>
    private static MaintenanceWriteStatus MissingReference(MySqlException exception) =>
        exception.Message.Contains("`maintenance_type_id`", StringComparison.Ordinal)
            ? MaintenanceWriteStatus.TypeNotFound
            : MaintenanceWriteStatus.CarNotFound;

    // The table name is one of two constants above, never request input.
    private static async Task<bool> ExistsAsync(MySqlConnection connection, string table, string id, CancellationToken cancellationToken) =>
        await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            $"SELECT COUNT(*) FROM {table} WHERE id = @id", new { id }, cancellationToken: cancellationToken)) > 0;

    private static Task<MaintenanceType?> GetTypeAsync(MySqlConnection connection, string id, CancellationToken cancellationToken) =>
        connection.QuerySingleOrDefaultAsync<MaintenanceType>(new CommandDefinition(
            $"SELECT {TypeColumns} FROM maintenance_types WHERE id = @id", new { id }, cancellationToken: cancellationToken));

    private static Task<MaintenanceRecord?> GetRecordAsync(
        MySqlConnection connection, MySqlTransaction? transaction, string id, CancellationToken cancellationToken) =>
        connection.QuerySingleOrDefaultAsync<MaintenanceRecord>(new CommandDefinition(
            $"""
            SELECT {RecordColumns}
            FROM maintenance_records mr
            LEFT JOIN maintenance_types mt ON mt.id = mr.maintenance_type_id
            WHERE mr.id = @id
            """,
            new { id },
            transaction,
            cancellationToken: cancellationToken));

    private static DateTime ToDate(DateOnly date) => date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);

    /// <summary>A SET clause built from fixed column names; only the values are parameters.</summary>
    private sealed class Update(string id)
    {
        private readonly List<string> _sets = [];

        public DynamicParameters Parameters { get; } = new(new { id });

        public string Sql => string.Join(", ", _sets);

        public void Set<T>(FieldChange<T> field, string column, Func<T, object?>? convert = null)
        {
            if (field.IsSet)
            {
                _sets.Add($"{column} = @{column}");
                Parameters.Add(column, convert is null ? field.Value : convert(field.Value));
            }
        }

        public void SetRaw(string sql) => _sets.Add(sql);

        /// <summary>Express's completion columns: today, and the next due date when the type has an interval.</summary>
        public void SetCompleted(int? intervalDays)
        {
            _sets.Add("completed_date = NOW()");

            // `if (interval_days)`: 0 or NULL means no next date.
            if (intervalDays is > 0 or < 0)
            {
                _sets.Add("next_due_date = DATE_ADD(NOW(), INTERVAL @interval_days DAY)");
                Parameters.Add("interval_days", intervalDays);
            }
        }
    }

    private sealed record IntervalRow
    {
        public int? IntervalDays { get; init; }
    }

    private sealed record CompletionRow
    {
        public required string CarId { get; init; }
        public required string MaintenanceTypeId { get; init; }
        public string? Status { get; init; }
        public string? Vendor { get; init; }
        public int? IntervalDays { get; init; }
    }
}
