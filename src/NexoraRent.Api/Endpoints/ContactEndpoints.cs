using NexoraRent.Api.Auth;
using NexoraRent.Api.Http;
using NexoraRent.Core.Messages;

namespace NexoraRent.Api.Endpoints;

/// <summary>Ported from <c>server/src/routes/contact.routes.js</c>: the public contact form.</summary>
internal static class ContactEndpoints
{
    public static RouteGroupBuilder MapContactEndpoints(this RouteGroupBuilder api)
    {
        api.MapPost("/contact", CreateAsync)
            .RequireStorefront()
            .WithTags("Contact")
            .RequireRateLimiting(RateLimiting.ContactPolicy)
            .WithName("SendContactMessage");

        return api;
    }

    private static async Task<IResult> CreateAsync(HttpContext context, RequestTenant tenant, IContactMessageRepository repository, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(context.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var (message, issues) = ContactRequest.Read(body);
        if (message is null)
        {
            return ErrorHandling.ValidationFailed(issues);
        }

        var id = await repository.CreateAsync(tenant.Id, message, cancellationToken);
        return Results.Json(new { message = "Message sent successfully", id }, statusCode: StatusCodes.Status201Created);
    }
}
