using System.Text.Json;
using NexoraRent.Core;

namespace NexoraRent.UnitTests;

/// <summary>The body of a bulk action: which records, and the flag it sets.</summary>
public class BulkRequestTests
{
    private static readonly string[] Deduplicated = ["b", "a"];

    [Fact]
    public void Ids_keep_their_order_without_repeats()
    {
        var (ids, error) = BulkRequest.ReadIds(Parse("""{"ids":["b","a","B","b"]}"""));
        Assert.Null(error);
        Assert.Equal(Deduplicated, ids);
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"ids":[]}""")]
    [InlineData("""{"ids":"a"}""")]
    [InlineData("""{"ids":[1]}""")]
    [InlineData("""{"ids":[""]}""")]
    [InlineData("""{"ids":[null]}""")]
    [InlineData("""{"ids":["0123456789012345678901234567890123456"]}""")]
    public void Ids_must_be_a_list_of_short_texts(string body) =>
        Assert.Equal(BulkRequest.IdsMessage, BulkRequest.ReadIds(Parse(body)).Error);

    [Fact]
    public void At_most_a_hundred_ids()
    {
        var hundred = Enumerable.Range(0, BulkRequest.MaxIds).Select(i => $"id-{i}").ToArray();
        Assert.Equal(BulkRequest.MaxIds, BulkRequest.ReadIds(Body(hundred)).Ids!.Count);
        Assert.Equal(BulkRequest.IdsMessage, BulkRequest.ReadIds(Body([.. hundred, "one-more"])).Error);
    }

    [Theory]
    [InlineData("""{"approved":true}""", true)]
    [InlineData("""{"approved":false}""", false)]
    [InlineData("""{"approved":"true"}""", null)]
    [InlineData("""{"approved":1}""", null)]
    [InlineData("""{}""", null)]
    public void A_flag_is_true_or_false(string body, bool? expected) =>
        Assert.Equal(expected, BulkRequest.ReadFlag(Parse(body), "approved"));

    private static JsonElement Body(string[] ids) => JsonSerializer.SerializeToElement(new { ids });

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement;
}
