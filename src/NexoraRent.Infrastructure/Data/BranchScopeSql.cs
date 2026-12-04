namespace NexoraRent.Infrastructure.Data;

/// <summary>
/// SQL for a member's branch scope (ADR 18). The conditions read the parameter <c>@branchIds</c>,
/// bound with <see cref="Parameter"/>.
/// </summary>
public static class BranchScopeSql
{
    /// <summary>A booking (alias <paramref name="alias"/>) picked up or returned at one of the branches.</summary>
    public static string Reservation(string alias) =>
        $"({alias}.pickup_location IN @branchIds OR {alias}.dropoff_location IN @branchIds)";

    /// <summary>A car (alias <paramref name="alias"/>) based at one of the branches (its home branch, ADR 16).</summary>
    public static string Car(string alias) => $"{alias}.home_branch_id IN @branchIds";

    /// <summary>
    /// The scope as an array, which Dapper expands for <c>IN</c> (a list would go through the JSON
    /// handler). Never empty, since <c>IN ()</c> is not valid SQL: an empty scope matches nothing.
    /// </summary>
    public static string[]? Parameter(IReadOnlyList<string>? branchIds) =>
        branchIds is null ? null : branchIds.Count == 0 ? [string.Empty] : [.. branchIds];
}
