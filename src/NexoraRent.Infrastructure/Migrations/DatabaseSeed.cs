using System.Security.Cryptography;
using Dapper;
using MySqlConnector;
using NexoraRent.Core.Tenancy;

namespace NexoraRent.Infrastructure.Migrations;

/// <summary>What <see cref="DatabaseSeed.RunAsync"/> did with the owner account.</summary>
/// <param name="OwnerCreated">False when the owner already existed; its password was left alone.</param>
/// <param name="GeneratedPassword">The random owner password, when none was given and the owner was created.</param>
public sealed record SeedResult(bool OwnerCreated, string? GeneratedPassword);

/// <summary>
/// The starter data of Express's <c>server/src/db/seeds/seed.js</c>: the owner account, locations,
/// cars, extras and company settings. Safe to run more than once: existing rows are kept (settings
/// are reset to these values, as in Express).
/// </summary>
public static class DatabaseSeed
{
    public const string OwnerEmail = "admin@nexorarentacar.com";
    public const int MinimumPasswordLength = 12;

    /// <summary>
    /// The owner password: <paramref name="configured"/> (SEED_ADMIN_PASSWORD) when set, else a
    /// random one outside production, so no seeded database shares a known password.
    /// </summary>
    public static (string Password, bool Generated) OwnerPassword(string? configured, bool isProduction)
    {
        if (!string.IsNullOrEmpty(configured))
        {
            if (configured.Length < MinimumPasswordLength)
            {
                throw new InvalidOperationException($"SEED_ADMIN_PASSWORD must be at least {MinimumPasswordLength} characters");
            }

            return (configured, false);
        }

        if (isProduction)
        {
            throw new InvalidOperationException("SEED_ADMIN_PASSWORD is required in production");
        }

        // 18 random bytes as base64url, like randomBytes(18).toString('base64url').
        var password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18)).Replace('+', '-').Replace('/', '_');
        return (password, true);
    }

    public static async Task<SeedResult> RunAsync(string connectionString, string ownerPassword, bool passwordGenerated, CancellationToken cancellationToken)
    {
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);

        var ownerInserted = await connection.ExecuteAsync(new CommandDefinition("""
            INSERT IGNORE INTO users (id, email, password_hash, first_name, last_name, phone, is_verified)
            VALUES (@Id, @Email, @Hash, 'Admin', 'Drenas', '+383 44 123 456', true)
            """,
            new { Id = NewId(), Email = OwnerEmail, Hash = BCrypt.Net.BCrypt.HashPassword(ownerPassword, workFactor: 12) },
            cancellationToken: cancellationToken)) > 0;

        // The initial tenant owns the starter data. The backfill creates it on an empty database;
        // with several tenants there is no single company to seed.
        var tenantId = (await TenancyBackfill.RunAsync(connection, cancellationToken)).TenantId
            ?? throw new InvalidOperationException("The database has several tenants; seed starter data per tenant instead.");

        // Locations and extras have random ids, so rows that exist by name are skipped.
        foreach (var location in Locations)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO locations (id, tenant_id, name, address, city, lat, lng)
                SELECT @Id, @TenantId, @Name, @Address, @City, @Lat, @Lng FROM DUAL
                WHERE NOT EXISTS (SELECT 1 FROM locations WHERE tenant_id = @TenantId AND name = @Name)
                """,
                new { Id = NewId(), TenantId = tenantId, location.Name, location.Address, location.City, location.Lat, location.Lng },
                cancellationToken: cancellationToken));
        }

        // Cars are skipped by their slug and license plate, unique per tenant (INSERT IGNORE).
        foreach (var car in Cars)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT IGNORE INTO cars (id, tenant_id, brand, model, year, slug, category, fuel, transmission, seats, doors,
                  horsepower, engine_cc, color, license_plate, vin, mileage, price_per_day, price_per_week, deposit,
                  description, features, is_available, is_featured)
                VALUES (@Id, @TenantId, @Brand, @Model, @Year, @Slug, @Category, @Fuel, @Transmission, @Seats, @Doors,
                  @Horsepower, @EngineCc, @Color, @LicensePlate, @Vin, @Mileage, @PricePerDay, @PricePerWeek, @Deposit,
                  @Description, @Features, @IsAvailable, @IsFeatured)
                """,
                new
                {
                    Id = NewId(), TenantId = tenantId, car.Brand, car.Model, car.Year, car.Slug, car.Category, car.Fuel, car.Transmission,
                    car.Seats, car.Doors, car.Horsepower, car.EngineCc, car.Color, car.LicensePlate, car.Vin,
                    car.Mileage, car.PricePerDay, car.PricePerWeek, car.Deposit, car.Description, car.Features,
                    car.IsAvailable, car.IsFeatured,
                },
                cancellationToken: cancellationToken));
        }

        foreach (var extra in Extras)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO extras (id, tenant_id, name, description, price_per_day, icon)
                SELECT @Id, @TenantId, @Name, @Description, @PricePerDay, @Icon FROM DUAL
                WHERE NOT EXISTS (SELECT 1 FROM extras WHERE tenant_id = @TenantId AND name = @Name)
                """,
                new { Id = NewId(), TenantId = tenantId, extra.Name, extra.Description, extra.PricePerDay, extra.Icon },
                cancellationToken: cancellationToken));
        }

        foreach (var (key, value) in Settings)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "INSERT INTO settings (tenant_id, `key`, `value`) VALUES (@TenantId, @Key, @Value) ON DUPLICATE KEY UPDATE `value` = VALUES(`value`)",
                new { TenantId = tenantId, Key = key, Value = value },
                cancellationToken: cancellationToken));
        }

        // The owner runs the company: an active membership with the owner role, unless they have
        // a membership in it already (whatever someone made of it since is kept).
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken))
        {
            var membership = new { TenantId = tenantId, Email = OwnerEmail, MembershipId = NewId(), Role = TenantRoles.Owner };
            var added = await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO tenant_memberships (id, tenant_id, user_id, status)
                SELECT @MembershipId, @TenantId, u.id, 'active' FROM users u
                WHERE u.email = @Email
                  AND NOT EXISTS (SELECT 1 FROM tenant_memberships m WHERE m.tenant_id = @TenantId AND m.user_id = u.id)
                """, membership, transaction, cancellationToken: cancellationToken));
            if (added > 0)
            {
                await connection.ExecuteAsync(new CommandDefinition(
                    "INSERT INTO membership_role_assignments (tenant_id, membership_id, role_key) VALUES (@TenantId, @MembershipId, @Role)",
                    membership, transaction, cancellationToken: cancellationToken));
            }

            await transaction.CommitAsync(cancellationToken);
        }

        // Again, now that company_name is set: the name of a tenant created with the placeholder.
        await TenancyBackfill.RunAsync(connection, cancellationToken);

        return new SeedResult(ownerInserted, ownerInserted && passwordGenerated ? ownerPassword : null);
    }

    private static string NewId() => Guid.NewGuid().ToString();

    private sealed record SeedLocation(string Name, string Address, string City, decimal Lat, decimal Lng);

    private sealed record SeedExtra(string Name, string Description, decimal PricePerDay, string Icon);

    private sealed record SeedCar(
        string Brand, string Model, int Year, string Slug, string Category, string Fuel, string Transmission,
        int Seats, int Doors, int Horsepower, int EngineCc, string Color, string LicensePlate, string? Vin,
        int Mileage, decimal PricePerDay, decimal PricePerWeek, decimal Deposit, string Description,
        string Features, bool IsAvailable, bool IsFeatured);

    private static readonly SeedLocation[] Locations =
    [
        new("Drenas Center", "Rruga Adem Jashari, Drenas", "Drenas", 42.6271m, 20.89m),
        new("Pristina Airport", "Pristina International Airport Adem Jashari", "Pristina", 42.5728m, 21.0358m),
        new("Pristina City Center", "Bulevardi Nënë Tereza, Pristina", "Pristina", 42.6629m, 21.1655m),
        new("Skopje Airport", "Alexander the Great Airport, Skopje", "Skopje", 41.9617m, 21.6214m),
        new("Peja Center", "Rruga Mbretëresha Teutë, Peja", "Peja", 42.6593m, 20.2888m),
    ];

    private static readonly SeedCar[] Cars =
    [
        new("Mercedes-Benz", "C-Class", 2023, "mercedes-c-class-2023", "luxury", "diesel", "automatic", 5, 4, 200, 1993, "Black", "02-234-BB", null, 20000, 85, 500, 300, "Elegant Mercedes C-Class with premium interior and advanced tech.", "[\"GPS\",\"AC\",\"Bluetooth\",\"USB\",\"Leather Seats\",\"Cruise Control\",\"Parking Sensors\",\"Heated Seats\",\"Sunroof\"]", true, true),
        new("BMW", "3 Series", 2022, "bmw-3-series-2022", "sedan", "diesel", "automatic", 5, 4, 190, 1995, "Grey", "03-345-CC", null, 25000, 75, 450, 250, "Sporty BMW 3 Series with dynamic handling.", "[\"GPS\",\"AC\",\"Bluetooth\",\"USB\",\"Leather Seats\",\"Cruise Control\",\"Parking Sensors\",\"Sport Mode\"]", true, true),
        new("Toyota", "RAV4", 2023, "toyota-rav4-2023", "suv", "hybrid", "automatic", 5, 4, 222, 2487, "Silver", "04-456-DD", null, 10000, 55, 330, 200, "Reliable Toyota RAV4 hybrid - perfect for Kosovo roads.", "[\"GPS\",\"AC\",\"Bluetooth\",\"USB\",\"Cruise Control\",\"Parking Sensors\",\"All-Wheel Drive\",\"Apple CarPlay\"]", true, false),
        new("Audi", "A4", 2022, "audi-a4-2022", "sedan", "diesel", "automatic", 5, 4, 190, 1968, "Blue", "05-567-EE", null, 30000, 70, 420, 250, "Refined Audi A4 with quattro-like precision.", "[\"GPS\",\"AC\",\"Bluetooth\",\"USB\",\"Leather Seats\",\"Cruise Control\",\"Parking Sensors\",\"Virtual Cockpit\"]", true, false),
        new("Peugeot", "208", 2023, "peugeot-208-2023", "economy", "petrol", "manual", 5, 4, 100, 1199, "Red", "06-678-FF", null, 8000, 25, 150, 75, "Stylish and fuel-efficient Peugeot 208 for city adventures.", "[\"AC\",\"Bluetooth\",\"USB\",\"Parking Sensors\"]", true, false),
        new("Skoda", "Octavia", 2023, "skoda-octavia-2023", "compact", "diesel", "manual", 5, 4, 150, 1968, "White", "07-789-GG", null, 18000, 35, 210, 100, "Spacious Skoda Octavia - great value and comfort.", "[\"GPS\",\"AC\",\"Bluetooth\",\"USB\",\"Cruise Control\",\"Parking Sensors\",\"Apple CarPlay\"]", true, false),
        new("Mercedes-Benz", "GLE Coupe", 2023, "mercedes-gle-coupe-2023", "luxury", "diesel", "automatic", 5, 4, 330, 2925, "Black", "08-890-HH", null, 15000, 120, 720, 500, "The stunning Mercedes GLE Coupe - luxury meets performance.", "[\"GPS\",\"AC\",\"Bluetooth\",\"USB\",\"Leather Seats\",\"Cruise Control\",\"Parking Sensors\",\"Heated Seats\",\"Sunroof\",\"360 Camera\",\"Ambient Lighting\"]", true, true),
        new("Volkswagen", "Tiguan", 2022, "volkswagen-tiguan-2022", "suv", "diesel", "automatic", 5, 4, 150, 1968, "Grey", "09-901-II", null, 22000, 50, 300, 150, "Versatile VW Tiguan - ideal for family trips.", "[\"GPS\",\"AC\",\"Bluetooth\",\"USB\",\"Cruise Control\",\"Parking Sensors\",\"Apple CarPlay\",\"All-Wheel Drive\"]", true, false),
        new("Renault", "Clio", 2023, "renault-clio-2023", "economy", "petrol", "manual", 5, 4, 90, 999, "Orange", "10-012-JJ", null, 5000, 25, 150, 75, "Compact Renault Clio - nimble and economical.", "[\"AC\",\"Bluetooth\",\"USB\",\"Parking Sensors\"]", true, false),
        new("Ford", "Focus", 2022, "ford-focus-2022", "compact", "petrol", "manual", 5, 4, 125, 1498, "Blue", "11-123-KK", null, 20000, 30, 180, 100, "Dynamic Ford Focus with sporty handling.", "[\"GPS\",\"AC\",\"Bluetooth\",\"USB\",\"Cruise Control\",\"Parking Sensors\"]", true, false),
    ];

    private static readonly SeedExtra[] Extras =
    [
        new("GPS Navigation", "Portable GPS device with Kosovo maps", 5, "navigation"),
        new("Child Seat", "ISOFIX child safety seat (0-12 years)", 3, "baby"),
        new("Full Insurance", "Zero deductible comprehensive insurance", 8, "shield"),
        new("Additional Driver", "Register an additional driver", 10, "user-plus"),
    ];

    /// <summary>Values are JSON, as Express stored <c>JSON.stringify(value)</c>.</summary>
    private static readonly (string Key, string Value)[] Settings =
    [
        ("company_name", "\"Nexora Rent a Car\""),
        ("company_phone", "\"+383 44 123 456\""),
        ("company_email", "\"info@nexorarentacar.com\""),
        ("company_address", "\"Rruga Adem Jashari, Drenas, Kosovo\""),
        ("working_hours_weekday", "\"08:00 - 20:00\""),
        ("working_hours_weekend", "\"09:00 - 18:00\""),
        ("currency", "\"EUR\""),
    ];
}
