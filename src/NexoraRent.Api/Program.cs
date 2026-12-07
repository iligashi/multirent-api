using System.Text.Json;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;
using NexoraRent.Api;
using NexoraRent.Api.Auth;
using NexoraRent.Api.Endpoints;
using NexoraRent.Api.Http;
using NexoraRent.Infrastructure;
using NexoraRent.Infrastructure.Data;
using NexoraRent.Infrastructure.Uploads;

// `migrate` and `seed` run against the database and exit; anything else starts the API.
if (DatabaseCommands.IsCommand(args))
{
    Environment.ExitCode = await DatabaseCommands.RunAsync(args);
    return;
}

var builder = WebApplication.CreateBuilder(args);

if (!builder.Environment.IsDevelopment())
{
    builder.Logging.ClearProviders();
    builder.Logging.AddJsonConsole();
}

builder.Services.Configure<DatabaseOptions>(builder.Configuration.GetSection("Database"));
builder.Services.PostConfigure<DatabaseOptions>(options => LegacyEnvironment.ApplyDatabase(builder.Configuration, options));
builder.Services.Configure<ImageStorageOptions>(builder.Configuration.GetSection("ImageStorage"));
builder.Services.PostConfigure<ImageStorageOptions>(options => LegacyEnvironment.ApplyImageStorage(builder.Configuration, builder.Environment, options));
builder.Services.Configure<DocumentStorageOptions>(builder.Configuration.GetSection("DocumentStorage"));
builder.Services.PostConfigure<DocumentStorageOptions>(options => LegacyEnvironment.ApplyDocumentStorage(builder.Configuration, builder.Environment, options));
builder.Services.AddSingleton<UploadGate>();
builder.Services.AddSingleton<DocumentScanReadGate>();
builder.Services.AddHostedService<DriverDocumentRetention>();
builder.Services.AddHostedService<BookingHoldExpiry>();
builder.Services.AddSingleton(BillingSettings.Load(builder.Configuration, builder.Environment));
builder.Services.AddHostedService<BillingCycle>();
builder.Services.AddSingleton(EmailSettings.Load(builder.Configuration, builder.Environment));
builder.Services.AddHostedService<EmailDispatcher>();
builder.Services.AddScoped<ImageUploader>();

builder.Services.ConfigureHttpJsonOptions(options =>
{
    // The Next.js client expects snake_case keys (price_per_day, is_available).
    options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
});

builder.Services.AddInfrastructure();
builder.Services.AddJwtAuthentication(builder.Configuration, builder.Environment);
builder.Services.AddScoped<SignIn>();
builder.Services.AddScoped<StaffSignIn>();
builder.Services.AddSingleton(MfaProtection.Load(builder.Configuration));
builder.Services.AddSingleton(StorefrontEdge.Load(builder.Configuration));
builder.Services.AddClientCors(builder.Configuration, builder.Environment);
builder.Services.AddApiRateLimiting(builder.Configuration);
builder.Services.AddProblemDetails();

// Like `app.set('trust proxy', 1)` in Express: in production the API runs behind exactly one
// proxy (Railway), so the client IP is the last X-Forwarded-For entry, the one that proxy added.
// Without this every request has the proxy's IP and all clients share one rate-limit bucket.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.ForwardLimit = 1;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});
builder.Services.AddOpenApi();

var app = builder.Build();

// Like Express's production config check: refuse to start rather than fail the first upload.
var imageStorage = app.Services.GetRequiredService<IOptions<ImageStorageOptions>>().Value;
if (imageStorage.Problems() is { Count: > 0 } storageProblems)
{
    throw new InvalidOperationException($"Invalid object storage settings: {string.Join("; ", storageProblems)}");
}

if (app.Services.GetRequiredService<IOptions<DocumentStorageOptions>>().Value.Problems(imageStorage) is { Count: > 0 } documentProblems)
{
    throw new InvalidOperationException($"Invalid document storage settings: {string.Join("; ", documentProblems)}");
}

if (app.Environment.IsProduction())
{
    app.UseForwardedHeaders();
}

app.UseMiddleware<RequestIdMiddleware>();
app.UseApiExceptionHandler();
app.UseCors(CorsSetup.PolicyName);
app.UseRateLimiter();
if (!imageStorage.UseObjectStorage)
{
    app.UseLocalUploads(imageStorage.LocalDirectory);
}

app.UseAuthentication();
app.UseAuthorization();
app.UseWhen(AdminAuditMiddleware.Applies, admin => admin.UseMiddleware<AdminAuditMiddleware>());

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.MapHealthEndpoints();

var v1 = app.MapGroup("/api/v1");
v1.MapCarEndpoints();
v1.MapCatalogEndpoints();
v1.MapAdminBrandEndpoints();
v1.MapAdminStaffEndpoints();
v1.MapBlogEndpoints();
v1.MapReservationEndpoints();
v1.MapReviewEndpoints();
v1.MapAuthEndpoints();
v1.MapAdminReviewEndpoints();
v1.MapAdminPricingEndpoints();
v1.MapAdminLoyaltyEndpoints();
v1.MapAdminNotificationEndpoints();
v1.MapAdminExpenseEndpoints();
v1.MapAdminMaintenanceEndpoints();
v1.MapAdminCarEndpoints();
v1.MapAdminDriverEndpoints();
v1.MapAdminDocumentScanEndpoints();
v1.MapAdminBlogEndpoints();
v1.MapAdminDeliveryEndpoints();
v1.MapAdminReservationEndpoints();
v1.MapAdminOverviewEndpoints();
v1.MapAdminSupportSessionEndpoints();
v1.MapContactEndpoints();
v1.MapStorefrontEndpoints();
v1.MapUploadEndpoints();
v1.MapPlatformEndpoints();
v1.MapBillingEndpoints();

app.MapFallback(() => ErrorHandling.Error(StatusCodes.Status404NotFound, "Route not found"));

await app.RunAsync();

/// <summary>Entry point, exposed so integration tests can host the API.</summary>
public partial class Program;
