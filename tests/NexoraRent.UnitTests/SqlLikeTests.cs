using NexoraRent.Infrastructure.Data;

namespace NexoraRent.UnitTests;

/// <summary>Search boxes match their text literally (security review, December 2026).</summary>
public class SqlLikeTests
{
    [Theory]
    [InlineData("Golf", "%Golf%")]
    [InlineData("50%", @"%50\%%")]
    [InlineData("a_b", @"%a\_b%")]
    [InlineData(@"back\slash", @"%back\\slash%")]
    public void Search_text_is_matched_literally(string search, string pattern) =>
        Assert.Equal(pattern, SqlLike.Contains(search));
}
