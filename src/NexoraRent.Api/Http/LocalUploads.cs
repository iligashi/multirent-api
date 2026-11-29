using Microsoft.Extensions.FileProviders;

namespace NexoraRent.Api.Http;

internal static class LocalUploads
{
    /// <summary>
    /// Serves local uploads at <c>/uploads</c>, like <c>express.static</c> outside production. Only
    /// the WebP files this API writes are there; <c>nosniff</c> keeps browsers to that type.
    /// </summary>
    public static IApplicationBuilder UseLocalUploads(this IApplicationBuilder app, string directory)
    {
        Directory.CreateDirectory(directory);
        return app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = new PhysicalFileProvider(directory),
            RequestPath = "/uploads",
            ServeUnknownFileTypes = false,
            OnPrepareResponse = context => context.Context.Response.Headers.XContentTypeOptions = "nosniff",
        });
    }
}
