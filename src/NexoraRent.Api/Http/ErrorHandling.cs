using Microsoft.AspNetCore.Diagnostics;
using NexoraRent.Core.Validation;

namespace NexoraRent.Api.Http;

internal static class ErrorHandling
{
    /// <summary>
    /// Turns unhandled exceptions into <c>{ error, requestId }</c> with status 500,
    /// the same shape the Next.js client already handles from Express.
    /// </summary>
    public static IApplicationBuilder UseApiExceptionHandler(this WebApplication app)
    {
        return app.UseExceptionHandler(handler => handler.Run(async context =>
        {
            var exception = context.Features.Get<IExceptionHandlerFeature>()?.Error;
            var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("NexoraRent.Api.Errors");
            logger.LogError(exception, "Request failed: {Method} {Path}", context.Request.Method, context.Request.Path);

            var message = app.Environment.IsProduction() || exception is null
                ? "Internal server error"
                : exception.Message;

            await Error(StatusCodes.Status500InternalServerError, message).ExecuteAsync(context);
        }));
    }

    /// <summary>
    /// An error response, <c>{ error, requestId }</c>. The request id matches the
    /// <c>X-Request-Id</c> header, so a reported error can be found in the logs.
    /// </summary>
    public static IResult Error(int statusCode, string message) => new ErrorResult(statusCode, message);

    /// <summary>An error with a machine-readable <c>code</c> the client acts on, such as <c>mfa_required</c>.</summary>
    public static IResult Error(int statusCode, string message, string code) => new ErrorResult(statusCode, message, code: code);

    /// <summary>The 400 body of the Express <c>validate</c> middleware: <c>{ error, errors: [{ field, message }] }</c>.</summary>
    public static IResult ValidationFailed(IReadOnlyList<ValidationIssue> issues) =>
        new ErrorResult(StatusCodes.Status400BadRequest, "Validation failed", issues);

    private sealed class ErrorResult(int statusCode, string message, IReadOnlyList<ValidationIssue>? issues = null, string? code = null) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = statusCode;
            // A dictionary keeps the camelCase "requestId" key the client expects;
            // the snake_case naming policy only renames object properties.
            var body = new Dictionary<string, object>
            {
                ["error"] = message,
                ["requestId"] = httpContext.TraceIdentifier,
            };
            if (issues is not null)
            {
                body["errors"] = issues;
            }

            if (code is not null)
            {
                body["code"] = code;
            }

            return httpContext.Response.WriteAsJsonAsync<object>(body);
        }
    }
}
