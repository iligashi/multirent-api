using NexoraRent.Api.Auth;
using NexoraRent.Api.Http;
using NexoraRent.Core.Settings;
using NexoraRent.Core.Tenancy;

namespace NexoraRent.Api.Endpoints;

/// <summary>
/// The store's public profile (ADR 25): its name, tagline, about text, contact details, opening
/// hours and social links, for the store of the request's host. The storefront shows these
/// instead of one company's details hard-coded for every store.
/// </summary>
internal static class StorefrontEndpoints
{
    public static RouteGroupBuilder MapStorefrontEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/storefront", GetAsync)
            .RequireStorefront()
            .WithTags("Storefront")
            .WithName("GetStorefrontProfile");

        return api;
    }

    private static async Task<IResult> GetAsync(HttpContext context, RequestTenant tenant, IStorefrontProfileRepository repository, CancellationToken cancellationToken)
    {
        var brandId = StorefrontAccess.GetBrand(context);
        return await repository.GetAsync(tenant.Id, brandId, cancellationToken) is { } source
            ? Results.Ok(Present(StorefrontProfile.From(source)))
            : ErrorHandling.Error(StatusCodes.Status404NotFound, "Store not found");
    }

    private static object Present(StorefrontProfile profile) => new
    {
        name = profile.Name,
        tagline = profile.Tagline,
        about = profile.About,
        contact = new
        {
            phone = profile.Contact.Phone,
            email = profile.Contact.Email,
            address = profile.Contact.Address,
            city = profile.Contact.City,
            whatsapp = profile.Contact.WhatsApp,
        },
        hours = new { weekday = profile.Hours.Weekday, weekend = profile.Hours.Weekend },
        social = new { facebook = profile.Social.Facebook, instagram = profile.Social.Instagram, tiktok = profile.Social.TikTok },
    };
}
