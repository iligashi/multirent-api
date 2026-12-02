using NexoraRent.Core.Platform;

namespace NexoraRent.UnitTests;

/// <summary>Reading the audit viewer's filters (ADR 9).</summary>
public class PlatformAuditTests
{
    [Fact]
    public void No_filters_list_everything_but_session_requests_fifty_at_a_time()
    {
        var (query, _) = Read();

        Assert.Equal(new AuditQuery(null, null, null, null, null, null, AuditRequests.Exclude, new Core.Paging(1, AuditQuery.DefaultLimit)), query);
    }

    [Fact]
    public void One_session_lists_its_requests_unless_told_otherwise()
    {
        var session = Guid.NewGuid().ToString();

        Assert.Equal(AuditRequests.Include, Read(session: session).Query!.Requests);
        Assert.Equal(AuditRequests.Exclude, Read(session: session, requests: "exclude").Query!.Requests);
        Assert.Equal(AuditRequests.Only, Read(requests: "only").Query!.Requests);
    }

    [Fact]
    public void Days_are_whole_utc_days_and_to_is_included()
    {
        var query = Read(from: "2026-01-10", to: "2026-01-10").Query!;

        Assert.Equal(new DateTime(2026, 1, 10, 0, 0, 0, DateTimeKind.Utc), query.FromUtc);
        Assert.Equal(new DateTime(2026, 1, 11, 0, 0, 0, DateTimeKind.Utc), query.ToUtcExclusive);
        Assert.Equal(DateTimeKind.Utc, query.FromUtc!.Value.Kind);
    }

    [Fact]
    public void Ids_are_normalized_and_the_action_trimmed()
    {
        var id = Guid.NewGuid();
        var query = Read(tenant: id.ToString().ToUpperInvariant(), action: "  tenant.suspend ").Query!;

        Assert.Equal(id.ToString(), query.TenantId);
        Assert.Equal("tenant.suspend", query.Action);
    }

    [Theory]
    [InlineData("tenant_id", "x")]
    [InlineData("actor_user_id", "1234")]
    [InlineData("support_session_id", "not-a-session")]
    [InlineData("from", "10/01/2026")]
    [InlineData("to", "2026-13-01")]
    [InlineData("requests", "all")]
    public void A_filter_that_cannot_be_read_is_an_error(string field, string value)
    {
        var (query, issues) = field switch
        {
            "tenant_id" => Read(tenant: value),
            "actor_user_id" => Read(actor: value),
            "support_session_id" => Read(session: value),
            "from" => Read(from: value),
            "to" => Read(to: value),
            _ => Read(requests: value),
        };

        Assert.Null(query);
        Assert.Equal(field, Assert.Single(issues).Field);
    }

    [Fact]
    public void To_before_from_is_an_error()
    {
        var (query, issues) = Read(from: "2026-02-01", to: "2026-01-31");

        Assert.Null(query);
        Assert.Equal("to", Assert.Single(issues).Field);
    }

    private static (AuditQuery? Query, IReadOnlyList<Core.Validation.ValidationIssue> Issues) Read(
        string? tenant = null, string? actor = null, string? action = null, string? session = null,
        string? from = null, string? to = null, string? requests = null) =>
        AuditQuery.FromRaw(tenant, actor, action, session, from, to, requests, page: null, limit: null);
}
