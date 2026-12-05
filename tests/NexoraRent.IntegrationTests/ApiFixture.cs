using Dapper;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using MySqlConnector;
using NexoraRent.Infrastructure.Migrations;
using Testcontainers.MySql;

[assembly: AssemblyFixture(typeof(NexoraRent.IntegrationTests.ApiFixture))]

namespace NexoraRent.IntegrationTests;

/// <summary>
/// Starts one MySQL container for the test run, loads the schema and seed data,
/// and hosts the API against it.
/// <para>
/// Without Docker the tests are skipped locally. CI sets REQUIRE_DOCKER=true so
/// a missing Docker daemon fails the run instead of silently skipping.
/// </para>
/// <para>
/// TEST_MYSQL_CONNECTION runs them against a server of your own instead of a container. Every
/// table of that database is emptied, so its name must end in <c>_test</c>.
/// </para>
/// </summary>
public sealed class ApiFixture : IAsyncLifetime
{
    public const string JwtSecret = "integration-test-secret-that-is-long-enough-0123456789";
    public const string JwtRefreshSecret = "integration-refresh-secret-that-is-long-enough-987654";
    public const string StorefrontEdgeKey = "integration-edge-key-that-is-long-enough-24680";
    public const string ClientOrigin = "http://localhost:3000";

    /// <summary>Encrypts TOTP secrets in the API under test (32 bytes, base64).</summary>
    public const string MfaKey = "bmV4b3JhcmVudC1pbnRlZ3JhdGlvbi1tZmEta2V5ISE=";

    /// <summary>Where the API under test writes uploaded images.</summary>
    public static readonly string UploadsDirectory = Path.Combine(Path.GetTempPath(), $"nexorarent-uploads-{Guid.NewGuid():N}");

    /// <summary>The private document scan folder (ADR 15); nothing serves it.</summary>
    public static readonly string DocumentsDirectory = Path.Combine(Path.GetTempPath(), $"nexorarent-documents-{Guid.NewGuid():N}");

    private MySqlContainer? _mysql;
    private string? _connectionString;
    private WebApplicationFactory<Program>? _factory;

    public string? SkipReason { get; private set; }

    /// <summary>The API's services, to look at what it maps.</summary>
    public IServiceProvider Services
    {
        get
        {
            if (SkipReason is not null)
            {
                Assert.Skip(SkipReason);
            }

            return _factory!.Services;
        }
    }

    public HttpClient CreateClient()
    {
        if (SkipReason is not null)
        {
            Assert.Skip(SkipReason);
        }

        return _factory!.CreateClient();
    }

    /// <summary>A client that keeps no cookies, so a test can send and read the refresh cookie itself.</summary>
    public HttpClient CreateClientWithoutCookies()
    {
        if (SkipReason is not null)
        {
            Assert.Skip(SkipReason);
        }

        return _factory!.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
    }

    /// <summary>A connection to the test database, to check the rows a request left behind.</summary>
    public async Task<MySqlConnection> OpenDatabaseAsync()
    {
        if (SkipReason is not null)
        {
            Assert.Skip(SkipReason);
        }

        // Like the API: CHAR(36) ids stay strings.
        var settings = new MySqlConnectionStringBuilder(_connectionString!) { GuidFormat = MySqlGuidFormat.None };
        var connection = new MySqlConnection(settings.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        return connection;
    }

    public async ValueTask InitializeAsync()
    {
        _connectionString = OwnServer();
        if (_connectionString is null)
        {
            try
            {
                _mysql = new MySqlBuilder("mysql:8.4").Build();
                await _mysql.StartAsync();
                _connectionString = _mysql.GetConnectionString();
            }
            catch (Exception exception) when (!RequireDocker() && IsDockerUnavailable(exception))
            {
                SkipReason = "Docker is not available, so the MySQL integration tests were skipped.";
                return;
            }
        }

        // The real migrations, so the tests run on the production schema. Their reference data
        // (maintenance types, templates, ...) is removed again: the tests count rows of their own seed.
        await new MigrationRunner(NullLogger<MigrationRunner>.Instance).RunAsync(_connectionString!, TestContext.Current.CancellationToken);
        await ClearDataAsync();

        // As `migrate` does: the initial tenant first, which owns the seed.
        await using (var connection = await OpenDatabaseAsync())
        {
            var tenantId = (await TenancyBackfill.RunAsync(connection, TestContext.Current.CancellationToken)).TenantId!;
            TestData.TenantId = tenantId;
            await RunScriptAsync(connection, "002_seed.sql", tenantId);

            // The price list of migration 022, emptied with the rest; billing needs it (ADR 21).
            await connection.ExecuteAsync(
                "INSERT INTO billing_plans (id, code, name, currency, base_price_cents, branch_price_cents) VALUES (UUID(), 'standard', 'Standard', 'EUR', 4900, 1900)");
        }

        var connectionString = _connectionString;
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Database:ConnectionString", connectionString);
            builder.UseSetting("JWT_SECRET", JwtSecret);
            builder.UseSetting("JWT_REFRESH_SECRET", JwtRefreshSecret);
            builder.UseSetting("STOREFRONT_EDGE_KEY", StorefrontEdgeKey);
            builder.UseSetting("CLIENT_URL", ClientOrigin);
            builder.UseSetting("MFA_ENCRYPTION_KEY", MfaKey);
            // All test clients share one rate-limit partition (one IP), so lift the global and per-route limits.
            builder.UseSetting("RateLimits:GlobalPerWindow", "100000");
            builder.UseSetting("RateLimits:ReservationsPerWindow", "100000");
            builder.UseSetting("RateLimits:AuthPerWindow", "100000");
            builder.UseSetting("RateLimits:ContactPerWindow", "100000");
            builder.UseSetting("RateLimits:UploadsPerWindow", "100000");
            builder.UseSetting("UPLOADS_DIR", UploadsDirectory);
            builder.UseSetting("DOCUMENT_STORAGE_DIR", DocumentsDirectory);
            builder.UseSetting("Billing:Provider", "demo");
        });
    }

    public async ValueTask DisposeAsync()
    {
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }

        if (_mysql is not null)
        {
            await _mysql.DisposeAsync();
        }
    }

    private async Task ClearDataAsync()
    {
        await using var connection = new MySqlConnection(_connectionString!);
        await connection.OpenAsync();
        var tables = await connection.QueryAsync<string>(
            "SELECT table_name FROM information_schema.tables WHERE table_schema = DATABASE() AND table_type = 'BASE TABLE' AND table_name <> '_migrations'");
        var truncate = string.Concat(tables.Select(table => $"TRUNCATE TABLE `{table}`;"));
        await connection.ExecuteAsync($"SET FOREIGN_KEY_CHECKS = 0; {truncate} SET FOREIGN_KEY_CHECKS = 1;");
    }

    private static async Task RunScriptAsync(MySqlConnection connection, string fileName, string tenantId)
    {
        var sql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Sql", fileName));
        await using var command = new MySqlCommand(sql, connection);
        command.Parameters.AddWithValue("@tenant", tenantId);
        await command.ExecuteNonQueryAsync();
    }

    private static string? OwnServer()
    {
        var connectionString = Environment.GetEnvironmentVariable("TEST_MYSQL_CONNECTION");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return null;
        }

        var database = new MySqlConnectionStringBuilder(connectionString).Database;
        return database.EndsWith("_test", StringComparison.Ordinal)
            ? connectionString
            : throw new InvalidOperationException($"TEST_MYSQL_CONNECTION must name a database ending in _test, not '{database}': all its tables are emptied.");
    }

    private static bool RequireDocker() =>
        string.Equals(Environment.GetEnvironmentVariable("REQUIRE_DOCKER"), "true", StringComparison.OrdinalIgnoreCase);

    private static bool IsDockerUnavailable(Exception exception) =>
        exception is DotNet.Testcontainers.Builders.DockerUnavailableException
        || exception.GetType().Name.Contains("Docker", StringComparison.Ordinal)
        || exception.InnerException is not null && IsDockerUnavailable(exception.InnerException);
}
