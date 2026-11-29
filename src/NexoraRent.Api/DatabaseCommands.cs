using MySqlConnector;
using NexoraRent.Api.Http;
using NexoraRent.Infrastructure.Data;
using NexoraRent.Infrastructure.Migrations;

namespace NexoraRent.Api;

/// <summary>
/// <c>dotnet NexoraRent.Api.dll migrate</c> and <c>seed</c>: the database commands that replace
/// Express's <c>npm run db:migrate</c> and <c>db:seed</c>. They read the same settings as the API
/// (DB_*, appsettings, <c>Database:ConnectionString</c>) and exit without starting the web host.
/// </summary>
internal static class DatabaseCommands
{
    private static readonly string[] Commands = ["migrate", "seed"];

    public static bool IsCommand(string[] args) => args.Length > 0 && Commands.Contains(args[0], StringComparer.Ordinal);

    /// <returns>The process exit code.</returns>
    public static async Task<int> RunAsync(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args[1..]);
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
