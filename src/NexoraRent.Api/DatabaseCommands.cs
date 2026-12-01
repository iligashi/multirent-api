using MySqlConnector;
using NexoraRent.Api.Http;
using NexoraRent.Core.Platform;
using NexoraRent.Infrastructure.Data;
using NexoraRent.Infrastructure.Migrations;
using NexoraRent.Infrastructure.Platform;

namespace NexoraRent.Api;

/// <summary>
/// <c>dotnet NexoraRent.Api.dll migrate</c> and <c>seed</c>: the database commands that replace
/// Express's <c>npm run db:migrate</c> and <c>db:seed</c>; and <c>grant-platform-owner &lt;email&gt;</c>,
/// the only way to grant the first platform role (docs/adr/0009-platform-administration-and-support-access.md).
/// They read the same settings as the API (DB_*, appsettings, <c>Database:ConnectionString</c>)
/// and exit without starting the web host.
/// </summary>
internal static class DatabaseCommands
{
    private const string GrantPlatformOwner = "grant-platform-owner";

    private static readonly string[] Commands = ["migrate", "seed", GrantPlatformOwner];

    public static bool IsCommand(string[] args) => args.Length > 0 && Commands.Contains(args[0], StringComparer.Ordinal);

    /// <returns>The process exit code.</returns>
    public static async Task<int> RunAsync(string[] args)
    {
        // grant-platform-owner takes the email first; settings follow it, as for the other commands.
        var email = args[0] == GrantPlatformOwner && args.Length > 1 && !args[1].StartsWith('-') ? args[1] : null;
        var builder = Host.CreateApplicationBuilder(args[(email is null ? 1 : 2)..]);
        using var host = builder.Build();
        var configuration = host.Services.GetRequiredService<IConfiguration>();
        var environment = host.Services.GetRequiredService<IHostEnvironment>();
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("NexoraRent.Database");
        using var stopping = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stopping.Cancel();
        };

        try
        {
            if (args[0] == "migrate")
            {
                var problems = MigrationRunner.CredentialProblems(
                    configuration["DB_USER"], configuration["DB_PASSWORD"],
                    configuration["MIGRATION_DB_USER"], configuration["MIGRATION_DB_PASSWORD"], environment.IsProduction());
                if (problems.Count > 0)
                {
                    throw new InvalidOperationException($"Invalid migration configuration: {string.Join("; ", problems)}");
                }

                var runner = new MigrationRunner(host.Services.GetRequiredService<ILogger<MigrationRunner>>());
                var applied = await runner.RunAsync(MigrationConnectionString(configuration), stopping.Token);
                Console.WriteLine($"Migrations complete ({applied.Count} applied).");
                return 0;
            }

            if (args[0] == GrantPlatformOwner)
            {
                return await GrantPlatformOwnerAsync(configuration, email, stopping.Token);
            }

            var (password, generated) = DatabaseSeed.OwnerPassword(configuration["SEED_ADMIN_PASSWORD"], environment.IsProduction());
            var result = await DatabaseSeed.RunAsync(RuntimeOptions(configuration).BuildConnectionString(), password, generated, stopping.Token);
            Console.WriteLine(result switch
            {
                { OwnerCreated: false } => $"Owner {DatabaseSeed.OwnerEmail} already exists; password unchanged.",
                { GeneratedPassword: { } once } => $"Owner {DatabaseSeed.OwnerEmail} created with password: {once}",
                _ => $"Owner {DatabaseSeed.OwnerEmail} created.",
            });
            Console.WriteLine("Seed data inserted successfully.");
            return 0;
        }
#pragma warning disable CA1031 // A command reports any failure as a non-zero exit code.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            logger.LogError(exception, "{Command} failed", args[0]);
            return 1;
        }
    }

    private static async Task<int> GrantPlatformOwnerAsync(IConfiguration configuration, string? email, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            Console.Error.WriteLine($"Usage: {GrantPlatformOwner} <email of an existing staff user>");
            return 2;
        }

        await using var connection = new MySqlConnection(RuntimeOptions(configuration).BuildConnectionString());
        await connection.OpenAsync(cancellationToken);
        var result = await PlatformOwnerBootstrap.GrantAsync(connection, email, cancellationToken);
        Console.WriteLine(result switch
        {
            PlatformOwnerGrant.Granted => $"{email} is now a platform owner. The grant is recorded in platform_audit_events.",
            PlatformOwnerGrant.AlreadyOwner => $"{email} already is a platform owner; nothing changed.",
            PlatformOwnerGrant.UserNotFound => $"No staff user has the email {email}; nothing changed.",
            PlatformOwnerGrant.OwnerExists => "A platform owner already exists; this command grants only the first one. Nothing changed.",
            _ => $"{email} has no active membership in an open company, so is not known as staff; nothing changed.",
        });
        return result is PlatformOwnerGrant.Granted or PlatformOwnerGrant.AlreadyOwner ? 0 : 1;
    }

    /// <summary>The runtime connection, with MIGRATION_DB_USER and MIGRATION_DB_PASSWORD in place of the runtime account when set.</summary>
    internal static string MigrationConnectionString(IConfiguration configuration)
    {
        var settings = new MySqlConnectionStringBuilder(RuntimeOptions(configuration).BuildConnectionString());
        if (!string.IsNullOrWhiteSpace(configuration["MIGRATION_DB_USER"]))
        {
            settings.UserID = configuration["MIGRATION_DB_USER"];
            settings.Password = configuration["MIGRATION_DB_PASSWORD"] ?? string.Empty;
        }

        return settings.ConnectionString;
    }

    private static DatabaseOptions RuntimeOptions(IConfiguration configuration)
    {
        var options = new DatabaseOptions();
        configuration.GetSection("Database").Bind(options);
        LegacyEnvironment.ApplyDatabase(configuration, options);
        return options;
    }
}
