using CodeExplorer.Internal;

namespace CodeExplorer.Tests;

/// <summary>
/// Tests for SearchPatternHelper — LIKE escaping, FTS5 special char stripping, camelCase patterns.
/// </summary>
public class SearchPatternHelperTests
{
    [Theory]
    [InlineData("hello", "hello")]
    [InlineData("hello%world", @"hello\%world")]
    [InlineData("test_value", @"test\_value")]
    [InlineData("%both_", @"\%both\_")]
    [InlineData("", "")]
    public void EscapeLike_EscapesSpecialChars(string input, string expected)
    {
        Assert.Equal(expected, SearchPatternHelper.EscapeLike(input));
    }

    [Theory]
    [InlineData("hello", "hello")]
    [InlineData("test*query", "testquery")]
    [InlineData("\"quoted\"", "quoted")]
    [InlineData("a+b-c", "abc")]
    [InlineData("fn(x)", "fnx")]
    [InlineData("[tag]{val}", "tagval")]
    [InlineData("~approx^2", "approx2")]
    [InlineData("", "")]
    public void StripFts5SpecialChars_RemovesSpecialChars(string input, string expected)
    {
        Assert.Equal(expected, SearchPatternHelper.StripFts5SpecialChars(input));
    }

    [Fact]
    public void BuildCamelCaseLikePatterns_PlainLowercase()
    {
        var patterns = SearchPatternHelper.BuildCamelCaseLikePatterns("hello");
        Assert.Single(patterns);
        Assert.Equal("%hello%", patterns[0]);
    }

    [Fact]
    public void BuildCamelCaseLikePatterns_CamelCase()
    {
        var patterns = SearchPatternHelper.BuildCamelCaseLikePatterns("signIn");
        Assert.True(patterns.Count >= 1);
        // Should contain at least the basic pattern
        Assert.Contains(patterns, p => p.Contains("sign") || p.Contains("Sign"));
    }

    [Fact]
    public void BuildCamelCaseLikePatterns_UppercaseAbbreviation()
    {
        var patterns = SearchPatternHelper.BuildCamelCaseLikePatterns("SC");
        Assert.True(patterns.Count >= 1);
    }

    [Fact]
    public void BuildCamelCaseLikePatterns_SingleChar()
    {
        var patterns = SearchPatternHelper.BuildCamelCaseLikePatterns("a");
        Assert.Single(patterns);
        Assert.Equal("%a%", patterns[0]);
    }
}
