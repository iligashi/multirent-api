using System.Data.Common;
using Dapper;
using NexoraRent.Core.Catalog;
using NexoraRent.Infrastructure.Data;

namespace NexoraRent.Infrastructure.Catalog;

/// <summary>Branches (ADR 14) and extras, the choices of a booking form.</summary>
public sealed class CatalogRepository(MySqlConnectionFactory connections) : ICatalogRepository
{
    private const string BranchColumns = "id, name, address, city, lat, lng, is_active";

    public async Task<IReadOnlyList<Branch>> ListActiveBranchesAsync(string tenantId, string? brandId, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<Branch>(new CommandDefinition(
            $"SELECT {BranchColumns} FROM branches b WHERE b.tenant_id = @tenantId AND b.is_active = true AND {BrandOffers.Branch("b.tenant_id", "b.id")} ORDER BY b.name, b.id",
            new { tenantId, brandId }, cancellationToken: cancellationToken));
        return rows.AsList();
    }

    public async Task<IReadOnlyList<Branch>> ListBranchesAsync(string tenantId, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<Branch>(new CommandDefinition(
            $"SELECT {BranchColumns} FROM branches WHERE tenant_id = @tenantId ORDER BY name, id",
            new { tenantId }, cancellationToken: cancellationToken));
        return rows.AsList();
    }

    public Task<BranchWriteResult> CreateBranchAsync(string tenantId, BranchFields fields, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fields);
        var id = Guid.NewGuid().ToString();
        return WriteAsync(tenantId, id, fields, isCreate: true, cancellationToken);
    }

    public Task<BranchWriteResult> UpdateBranchAsync(string tenantId, string id, BranchFields fields, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fields);
        return WriteAsync(tenantId, id, fields, isCreate: false, cancellationToken);
    }

    /// <summary>
    /// Names are unique per company (the collation makes the check case-insensitive). The
    /// company's row is locked first, so two writes of the same name cannot both pass the check.
    /// </summary>
    private async Task<BranchWriteResult> WriteAsync(string tenantId, string id, BranchFields fields, bool isCreate, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT id FROM tenants WHERE id = @tenantId FOR UPDATE", new { tenantId }, transaction, cancellationToken: cancellationToken));

        if (!isCreate && !await ExistsAsync(connection, transaction, tenantId, id, cancellationToken))
        {
            return new BranchWriteResult(BranchWriteStatus.NotFound);
        }

        var taken = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT EXISTS (SELECT 1 FROM branches WHERE tenant_id = @tenantId AND name = @Name AND id <> @id)",
            new { tenantId, id, fields.Name }, transaction, cancellationToken: cancellationToken));
        if (taken)
        {
            return new BranchWriteResult(BranchWriteStatus.DuplicateName);
        }

        var sql = isCreate
            ? """
              INSERT INTO branches (id, tenant_id, name, address, city, lat, lng, is_active)
              VALUES (@id, @tenantId, @Name, @Address, @City, @Lat, @Lng, @IsActive)
              """
            : """
              UPDATE branches SET name = @Name, address = @Address, city = @City, lat = @Lat, lng = @Lng, is_active = @IsActive
              WHERE tenant_id = @tenantId AND id = @id
              """;
        await connection.ExecuteAsync(new CommandDefinition(
            sql, new { id, tenantId, fields.Name, fields.Address, fields.City, fields.Lat, fields.Lng, fields.IsActive }, transaction, cancellationToken: cancellationToken));

        var branch = await connection.QuerySingleAsync<Branch>(new CommandDefinition(
            $"SELECT {BranchColumns} FROM branches WHERE tenant_id = @tenantId AND id = @id",
            new { tenantId, id }, transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
        return new BranchWriteResult(BranchWriteStatus.Saved, branch);
    }

    private static Task<bool> ExistsAsync(DbConnection connection, DbTransaction transaction, string tenantId, string id, CancellationToken cancellationToken) =>
        connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT EXISTS (SELECT 1 FROM branches WHERE tenant_id = @tenantId AND id = @id)",
            new { tenantId, id }, transaction, cancellationToken: cancellationToken));

    public async Task<IReadOnlyList<Extra>> ListActiveExtrasAsync(string tenantId, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT id, name, description, price_per_day, icon, is_active
            FROM extras WHERE tenant_id = @tenantId AND is_active = true ORDER BY name, id
            """;

        await using var connection = await connections.OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<Extra>(new CommandDefinition(sql, new { tenantId }, cancellationToken: cancellationToken));
        return rows.AsList();
    }
}
