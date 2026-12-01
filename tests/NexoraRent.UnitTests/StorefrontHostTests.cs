using NexoraRent.Core.Tenancy;

namespace NexoraRent.UnitTests;

public class StorefrontHostTests
{
    [Theory]
    [InlineData("drenas.nexorarent.com", "drenas.nexorarent.com")]
    [InlineData("  Drenas.NexoraRent.COM  ", "drenas.nexorarent.com")]
    [InlineData("drenas.localhost:3000", "drenas.localhost")]
    [InlineData("shop.example.test.", "shop.example.test")]
    [InlineData("a-b.c1.test", "a-b.c1.test")]
    public void A_host_is_lower_case_without_port_or_trailing_dot(string value, string expected) =>
        Assert.Equal(expected, StorefrontHost.Normalize(value));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("shop.test:")]
    [InlineData("shop.test:80a")]
    [InlineData("shop.test:123456")]
    [InlineData("[::1]:3000")]
    [InlineData("user@shop.test")]
    [InlineData("shop.test/path")]
    [InlineData("shop..test")]
    [InlineData("-shop.test")]
    [InlineData("shop-.test")]
    [InlineData("shop_1.test")]
    [InlineData("shöp.test")]
    [InlineData("shop.test, other.test")]
    public void Anything_but_a_plain_dns_name_is_refused(string? value) =>
        Assert.Null(StorefrontHost.Normalize(value));

    [Fact]
    public void Labels_and_names_longer_than_dns_allows_are_refused()
    {
        Assert.Null(StorefrontHost.Normalize(new string('a', 64) + ".test"));
        Assert.Null(StorefrontHost.Normalize(string.Join('.', Enumerable.Repeat(new string('a', 60), 5))));
        Assert.Equal(new string('a', 63) + ".test", StorefrontHost.Normalize(new string('a', 63) + ".test"));
    }
}
