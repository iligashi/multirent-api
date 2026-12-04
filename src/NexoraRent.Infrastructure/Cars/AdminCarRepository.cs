using Dapper;
using MySqlConnector;
using NexoraRent.Core.Cars;
using NexoraRent.Infrastructure.Data;

namespace NexoraRent.Infrastructure.Cars;

/// <summary>The car routes of <c>server/src/routes/admin.routes.js</c>.</summary>
public sealed class AdminCarRepository(MySqlConnectionFactory connections) : IAdminCarRepository
{
    private const string ImageColumns = "id, url, alt_text, is_primary, sort_order";

    public async Task<AdminCar?> GetAsync(string tenantId, string id, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        using var results = await connection.QueryMultipleAsync(new CommandDefinition(
            $"""
            SELECT * FROM cars WHERE tenant_id = @tenantId AND id = @id;
            SELECT {ImageColumns} FROM car_images WHERE tenant_id = @tenantId AND car_id = @id ORDER BY sort_order, created_at, id;
            """,
            new { tenantId, id },
            cancellationToken: cancellationToken));

        var car = await results.ReadSingleOrDefaultAsync<AdminCar>();
        var images = await results.ReadAsync<CarImage>();
        return car is null ? null : car with { Images = [.. images] };
    }

    public async Task<CarWrite> CreateAsync(string tenantId, NewCar car, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(car);
        var id = Guid.NewGuid().ToString();

        await using var connection = await connections.OpenAsync(cancellationToken);
        if (await HomeBranchProblemAsync(connection, tenantId, car.HomeBranchId, cancellationToken) is { } problem)
        {
            return new CarWrite(problem);
        }

        try
        {
            await connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO cars (id, tenant_id, brand, model, year, slug, category, fuel, transmission, seats, doors,
                  horsepower, engine_cc, color, license_plate, vin, mileage, price_per_day, price_per_week,
                  deposit, description, features, is_featured, home_branch_id)
                VALUES (@id, @tenantId, @Brand, @Model, @Year, @Slug, @Category, @Fuel, @Transmission, @Seats, @Doors,
                  @Horsepower, @EngineCc, @Color, @LicensePlate, @Vin, @Mileage, @PricePerDay, @PricePerWeek,
                  @Deposit, @Description, @Features, @IsFeatured, @HomeBranchId)
                """,
                new
                {
                    id, tenantId, car.Brand, car.Model, car.Year, car.Slug, car.Category, car.Fuel, car.Transmission, car.Seats, car.Doors,
                    car.Horsepower, car.EngineCc, car.Color, car.LicensePlate, car.Vin, car.Mileage, car.PricePerDay, car.PricePerWeek,
                    car.Deposit, car.Description, car.Features, car.IsFeatured, car.HomeBranchId,
                },
                cancellationToken: cancellationToken));
        }
        catch (MySqlException exception) when (exception.ErrorCode == MySqlErrorCode.DuplicateKeyEntry)
        {
            return new CarWrite(Duplicate(exception));
        }

        return new CarWrite(CarWriteStatus.Saved, await GetRowAsync(connection, tenantId, id, cancellationToken));
    }

    public async Task<CarWrite> UpdateAsync(string tenantId, string id, CarChanges changes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(changes);
        await using var connection = await connections.OpenAsync(cancellationToken);
        if (await GetRowAsync(connection, tenantId, id, cancellationToken) is not { } current)
        {
            return new CarWrite(CarWriteStatus.NotFound);
        }

        // The admin form sends the home branch on every save: keeping one that has since closed is fine.
        if (changes.HomeBranchId.IsSet
            && !string.Equals(changes.HomeBranchId.Value, current.HomeBranchId, StringComparison.OrdinalIgnoreCase)
            && await HomeBranchProblemAsync(connection, tenantId, changes.HomeBranchId.Value, cancellationToken) is { } problem)
        {
            return new CarWrite(problem);
        }

        var columns = changes.Columns();
        if (columns.Count > 0)
        {
            var parameters = new DynamicParameters(new { tenantId, id });
            foreach (var (column, value) in columns)
            {
                parameters.Add(column, value);
            }

            // Column names come from CarChanges, never from the request.
            var set = string.Join(", ", columns.Select(c => $"{c.Column} = @{c.Column}"));
            try
            {
                await connection.ExecuteAsync(new CommandDefinition($"UPDATE cars SET {set} WHERE tenant_id = @tenantId AND id = @id", parameters, cancellationToken: cancellationToken));
            }
            catch (MySqlException exception) when (exception.ErrorCode == MySqlErrorCode.DuplicateKeyEntry)
            {
                return new CarWrite(Duplicate(exception));
            }
        }

        return await GetRowAsync(connection, tenantId, id, cancellationToken) is { } car
            ? new CarWrite(CarWriteStatus.Saved, car)
            : new CarWrite(CarWriteStatus.NotFound);
    }

    public async Task<bool> ExistsAsync(string tenantId, string id, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        return await ExistsAsync(connection, tenantId, id, cancellationToken);
    }

    private static async Task<bool> ExistsAsync(MySqlConnection connection, string tenantId, string id, CancellationToken cancellationToken) =>
        await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM cars WHERE tenant_id = @tenantId AND id = @id", new { tenantId, id }, cancellationToken: cancellationToken)) > 0;

    /// <summary>
    /// Why a home branch cannot be set (ADR 16): not the company's, or closed. Null when it can,
    /// or when it is being cleared. The composite foreign key refuses another company's branch too.
    /// </summary>
    private static async Task<CarWriteStatus?> HomeBranchProblemAsync(MySqlConnection connection, string tenantId, string? branchId, CancellationToken cancellationToken)
    {
        if (branchId is null)
        {
            return null;
        }

        var isActive = await connection.ExecuteScalarAsync<bool?>(new CommandDefinition(
            "SELECT is_active FROM branches WHERE tenant_id = @tenantId AND id = @branchId", new { tenantId, branchId }, cancellationToken: cancellationToken));
        return isActive switch
        {
            null => CarWriteStatus.BranchNotFound,
            false => CarWriteStatus.BranchClosed,
            true => null,
        };
    }

    public async Task<bool> DeactivateAsync(string tenantId, string id, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE cars SET is_available = false WHERE tenant_id = @tenantId AND id = @id", new { tenantId, id }, cancellationToken: cancellationToken));
        return await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM cars WHERE tenant_id = @tenantId AND id = @id", new { tenantId, id }, cancellationToken: cancellationToken)) > 0;
    }

    public async Task<bool> SetAvailableAsync(string tenantId, string id, bool available, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE cars SET is_available = @available WHERE tenant_id = @tenantId AND id = @id", new { tenantId, id, available }, cancellationToken: cancellationToken));
        return await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM cars WHERE tenant_id = @tenantId AND id = @id", new { tenantId, id }, cancellationToken: cancellationToken)) > 0;
    }

    public async Task<CarAvailability?> ToggleAsync(string tenantId, string id, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE cars SET is_available = NOT is_available WHERE tenant_id = @tenantId AND id = @id", new { tenantId, id }, cancellationToken: cancellationToken));
        return await connection.QuerySingleOrDefaultAsync<CarAvailability>(new CommandDefinition(
            "SELECT id, is_available FROM cars WHERE tenant_id = @tenantId AND id = @id", new { tenantId, id }, cancellationToken: cancellationToken));
    }

    /// <summary>
    /// One transaction, with the car row locked, so two images added at once get different
    /// sort orders and only one of them is primary. Express runs these steps without either.
    /// </summary>
    public async Task<AdminCarImage?> AddImageAsync(string tenantId, string carId, NewCarImage image, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(image);
        var id = Guid.NewGuid().ToString();

        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var car = await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT id FROM cars WHERE tenant_id = @tenantId AND id = @carId FOR UPDATE", new { tenantId, carId }, transaction, cancellationToken: cancellationToken));
        if (car is null)
        {
            return null;
        }

        if (image.IsPrimary)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE car_images SET is_primary = false WHERE tenant_id = @tenantId AND car_id = @carId", new { tenantId, carId }, transaction, cancellationToken: cancellationToken));
        }

        // After the last image: Express uses the count, which repeats an order once an image is deleted.
        var last = await connection.ExecuteScalarAsync<int?>(new CommandDefinition(
            "SELECT MAX(sort_order) FROM car_images WHERE tenant_id = @tenantId AND car_id = @carId", new { tenantId, carId }, transaction, cancellationToken: cancellationToken));

        await connection.ExecuteAsync(new CommandDefinition(
            "INSERT INTO car_images (id, tenant_id, car_id, url, alt_text, is_primary, sort_order) VALUES (@id, @tenantId, @carId, @Url, @AltText, @isPrimary, @sortOrder)",
            new { id, tenantId, carId, image.Url, image.AltText, isPrimary = image.IsPrimary || last is null, sortOrder = last + 1 ?? 0 },
            transaction,
            cancellationToken: cancellationToken));

        var saved = await connection.QuerySingleAsync<AdminCarImage>(new CommandDefinition(
            "SELECT * FROM car_images WHERE tenant_id = @tenantId AND id = @id", new { tenantId, id }, transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
        return saved;
    }

    public async Task<IReadOnlyList<AdminCarImage>?> AddUploadedImagesAsync(string tenantId, string carId, IReadOnlyList<string> urls, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(urls);
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var car = await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT id FROM cars WHERE tenant_id = @tenantId AND id = @carId FOR UPDATE", new { tenantId, carId }, transaction, cancellationToken: cancellationToken));
        if (car is null)
        {
            return null;
        }

        var last = await connection.ExecuteScalarAsync<int?>(new CommandDefinition(
            "SELECT MAX(sort_order) FROM car_images WHERE tenant_id = @tenantId AND car_id = @carId", new { tenantId, carId }, transaction, cancellationToken: cancellationToken));

        var saved = new List<AdminCarImage>(urls.Count);
        for (var index = 0; index < urls.Count; index++)
        {
            var id = Guid.NewGuid().ToString();
            await connection.ExecuteAsync(new CommandDefinition(
                "INSERT INTO car_images (id, tenant_id, car_id, url, is_primary, sort_order) VALUES (@id, @tenantId, @carId, @url, @isPrimary, @sortOrder)",
                new { id, tenantId, carId, url = urls[index], isPrimary = last is null && index == 0, sortOrder = (last + 1 ?? 0) + index },
                transaction,
                cancellationToken: cancellationToken));
            saved.Add(await connection.QuerySingleAsync<AdminCarImage>(new CommandDefinition(
                "SELECT * FROM car_images WHERE tenant_id = @tenantId AND id = @id", new { tenantId, id }, transaction, cancellationToken: cancellationToken)));
        }

        await transaction.CommitAsync(cancellationToken);
        return saved;
    }

    public async Task<bool> DeleteImageAsync(string tenantId, string carId, string imageId, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        return await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM car_images WHERE tenant_id = @tenantId AND id = @imageId AND car_id = @carId", new { tenantId, imageId, carId }, cancellationToken: cancellationToken)) > 0;
    }

    private static Task<AdminCar?> GetRowAsync(MySqlConnection connection, string tenantId, string id, CancellationToken cancellationToken) =>
        connection.QuerySingleOrDefaultAsync<AdminCar>(new CommandDefinition(
            "SELECT * FROM cars WHERE tenant_id = @tenantId AND id = @id", new { tenantId, id }, cancellationToken: cancellationToken));

    /// <summary>Which unique key the row broke, by the end of its name (<c>'cars.uq_cars_tenant_license_plate'</c>; before 008, <c>'license_plate'</c>); only the text after the last <c>for key</c> is read, since the duplicate value comes before it.</summary>
    private static CarWriteStatus Duplicate(MySqlException exception)
    {
        var message = exception.Message;
        var key = message[(message.LastIndexOf("for key ", StringComparison.Ordinal) + 1)..];
        if (key.EndsWith("license_plate'", StringComparison.Ordinal))
        {
            return CarWriteStatus.DuplicateLicensePlate;
        }

        return key.EndsWith("vin'", StringComparison.Ordinal) ? CarWriteStatus.DuplicateVin : CarWriteStatus.DuplicateSlug;
    }
}
