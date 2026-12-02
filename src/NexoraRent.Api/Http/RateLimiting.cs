using System.Threading.RateLimiting;

namespace NexoraRent.Api.Http;

internal static class RateLimiting
{
    /// <summary>Same as the Express reservationLimiter: 20 requests per IP every 15 minutes.</summary>
    public const string ReservationsPolicy = "reservations";

    /// <summary>Same as the Express authLimiter: 20 sign-in or sign-up attempts per IP every 15 minutes.</summary>
    public const string AuthPolicy = "auth";

    /// <summary>Same as the Express contactLimiter: 5 messages per IP every hour.</summary>
    public const string ContactPolicy = "contact";

    /// <summary>
    /// Same as the Express uploadLimiter: 30 requests per IP every hour, on <c>/upload</c> and every
    /// route under <c>/admin/cars/:id/images</c> (adding by URL and deleting too, as Express mounts it there).
    /// </summary>
    public const string UploadsPolicy = "uploads";

    /// <summary>
    /// Same global budget as Express: 1000 requests per client IP every 15 minutes
    /// (<c>RateLimits:GlobalPerWindow</c>).
    /// Process-local for now; a shared store is needed once there is more than one instance.
    /// </summary>
    public static IServiceCollection AddApiRateLimiting(this IServiceCollection services, IConfiguration configuration)
    {
        var globalLimit = configuration.GetValue("RateLimits:GlobalPerWindow", 1000);
        var reservationsLimit = configuration.GetValue("RateLimits:ReservationsPerWindow", 20);
        var authLimit = configuration.GetValue("RateLimits:AuthPerWindow", 20);
        var contactLimit = configuration.GetValue("RateLimits:ContactPerWindow", 5);
        var uploadsLimit = configuration.GetValue("RateLimits:UploadsPerWindow", 30);

        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = async (context, cancellationToken) =>
                await context.HttpContext.Response.WriteAsJsonAsync(
                    new { error = "Too many requests, please try again later." }, cancellationToken);

            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = globalLimit,
                        Window = TimeSpan.FromMinutes(15),
                        QueueLimit = 0,
                    }));

            options.AddPolicy(ReservationsPolicy, context => PerIpEvery15Minutes(context, reservationsLimit));
            options.AddPolicy(AuthPolicy, context => PerIpEvery15Minutes(context, authLimit));
            options.AddPolicy(ContactPolicy, context => PerIp(context, contactLimit, TimeSpan.FromHours(1)));
            options.AddPolicy(UploadsPolicy, context => PerIp(context, uploadsLimit, TimeSpan.FromHours(1)));
        });

        return services;
    }

    private static RateLimitPartition<string> PerIpEvery15Minutes(HttpContext context, int limit) =>
        PerIp(context, limit, TimeSpan.FromMinutes(15));

    private static RateLimitPartition<string> PerIp(HttpContext context, int limit, TimeSpan window) =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = limit,
                Window = window,
                QueueLimit = 0,
            });
}
