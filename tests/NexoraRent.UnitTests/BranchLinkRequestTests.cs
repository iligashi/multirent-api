using System.Text.Json;
using NexoraRent.Core.Cars;
using NexoraRent.Core;
using NexoraRent.Core.Catalog;

namespace NexoraRent.UnitTests;

/// <summary>Reading a car's home branch and a brand's branches (ADR 16).</summary>
public class BranchLinkRequestTests
{
    private const string Branch = "0b5f3c1e-9a4d-4c2b-8e7f-1a2b3c4d5e6f";
    private const string NewCar = "\"brand\":\"Skoda\",\"model\":\"Fabia\",\"year\":2024,\"category\":\"economy\",\"fuel\":\"petrol\",\"transmission\":\"manual\",\"price_per_day\":20";

    [Theory]
    [InlineData("", null)]
    [InlineData(""","home_branch_id":null""", null)]
    [InlineData(""","home_branch_id":"" """, null)]
    [InlineData(""","home_branch_id":"0B5F3C1E-9A4D-4C2B-8E7F-1A2B3C4D5E6F" """, Branch)]
    public void A_new_car_may_have_a_home_branch(string extra, string? expected)
    {
        var (car, error) = AdminCarRequest.ReadNew(Parse($"{{{NewCar}{extra}}}"));
        Assert.Null(error);
        Assert.Equal(expected, car!.HomeBranchId);
    }

    [Theory]
    [InlineData("""{"home_branch_id":7}""")]
    [InlineData("""{"home_branch_id":"Drenas"}""")]
    [InlineData("""{"home_branch_id":["0b5f3c1e-9a4d-4c2b-8e7f-1a2b3c4d5e6f"]}""")]
    public void A_home_branch_must_be_an_id(string body) =>
        Assert.Equal(AdminCarRequest.HomeBranchMessage, AdminCarRequest.ReadChanges(Parse(body)).Error);

    [Fact]
    public void A_change_keeps_the_home_branch_unless_the_key_is_sent()
    {
        Assert.False(AdminCarRequest.ReadChanges(Parse("""{"color":"Red"}""")).Changes!.HomeBranchId.IsSet);

        var cleared = AdminCarRequest.ReadChanges(Parse("""{"home_branch_id":null}""")).Changes!;
        Assert.Equal(new FieldChange<string?>(true, null), cleared.HomeBranchId);
        Assert.Contains(("home_branch_id", (object)null!), cleared.Columns());

        var set = AdminCarRequest.ReadChanges(Parse($$"""{"home_branch_id":"{{Branch}}"}""")).Changes!;
        Assert.Equal(new FieldChange<string?>(true, Branch), set.HomeBranchId);
    }

    [Fact]
    public void Brand_branches_are_distinct_ids_in_lower_case()
    {
        var (ids, error) = BrandBranchesRequest.Read(Parse($$"""{"branch_ids":["{{Branch}}","{{Branch.ToUpperInvariant()}}"]}"""));
        Assert.Null(error);
        Assert.Equal(new[] { Branch }, ids);
        Assert.Empty(BrandBranchesRequest.Read(Parse("""{"branch_ids":[]}""")).BranchIds!);
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"branch_ids":null}""")]
    [InlineData("""{"branch_ids":"0b5f3c1e-9a4d-4c2b-8e7f-1a2b3c4d5e6f"}""")]
    [InlineData("""{"branch_ids":[1]}""")]
    [InlineData("""{"branch_ids":["x"]}""")]
    public void Brand_branches_must_be_a_list_of_ids(string body) =>
        Assert.Equal(BrandBranchesRequest.Message, BrandBranchesRequest.Read(Parse(body)).Error);

    [Fact]
    public void Brand_branches_are_capped()
    {
        var ids = string.Join(',', Enumerable.Range(0, BrandBranchesRequest.MaxBranches + 1).Select(i => $"\"{Guid.NewGuid()}\""));
        Assert.Equal(BrandBranchesRequest.Message, BrandBranchesRequest.Read(Parse($$"""{"branch_ids":[{{ids}}]}""")).Error);
    }

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement;
}
