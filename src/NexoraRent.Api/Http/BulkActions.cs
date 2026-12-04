using System.Text.Json;
using NexoraRent.Core;

namespace NexoraRent.Api.Http;

/// <summary>
/// Runs a bulk action (<c>POST /admin/…/bulk/…</c>): the same change for each id in turn, each
/// answered on its own, so one refused record does not stop the others.
/// </summary>
internal static class BulkActions
{
    /// <summary>
    /// Applies <paramref name="apply"/> to each id; it returns null when done, else the error the
    /// single route would give. Answers 200 with every outcome and how many were done. The audit
    /// row (one per request) records <paramref name="change"/>, the ids done and how many failed.
    /// <para>
    /// The ids run without the request's cancellation: once started, a batch finishes, so the
    /// audit row always matches what was changed.
    /// </para>
    /// </summary>
    public static async Task<IResult> RunAsync(
        HttpContext context, IReadOnlyList<string> ids, object change, Func<string, CancellationToken, Task<string?>> apply)
    {
        var outcomes = new List<BulkOutcome>(ids.Count);
        foreach (var id in ids)
        {
            var error = await apply(id, CancellationToken.None);
            outcomes.Add(new BulkOutcome(id, error is null, error));
        }

        var done = outcomes.Where(outcome => outcome.Ok).Select(outcome => outcome.Id).ToArray();
        context.Items[AdminAuditMiddleware.ChangeSummaryItem] = new { change, ids = done, failed = outcomes.Count - done.Length };
        return Results.Ok(new { results = outcomes, done = done.Length });
    }

    /// <summary>The body and its <c>ids</c>, or the error to answer.</summary>
    public static async Task<(JsonElement Body, IReadOnlyList<string> Ids, IResult? Error)> ReadAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        var (body, bodyError) = await JsonBody.ReadObjectAsync(request, cancellationToken);
        if (bodyError is not null)
        {
            return (body, [], bodyError);
        }

        var (ids, idsError) = BulkRequest.ReadIds(body);
        return ids is null
            ? (body, [], ErrorHandling.Error(StatusCodes.Status400BadRequest, idsError!))
            : (body, ids, null);
    }
}
