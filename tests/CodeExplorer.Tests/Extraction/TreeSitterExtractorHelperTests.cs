using CodeExplorer.Extraction;

namespace CodeExplorer.Tests;

/// <summary>
/// Tests for TreeSitterExtractor pure helper methods.
/// </summary>
public class TreeSitterExtractorHelperTests
{
    [Theory]
    [InlineData("", 1)]
    [InlineData("hello", 1)]
    [InlineData("hello\n", 2)]
    [InlineData("hello\nworld", 2)]
    [InlineData("a\nb\nc\n", 4)]
    [InlineData("\n\n\n", 4)]
    public void CountLines_ReturnsCorrectCount(string source, int expected)
    {
        // CountLines is private static, use reflection
        var method = typeof(TreeSitterExtractor).GetMethod("CountLines",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.NotNull(method);
        var result = (int)method!.Invoke(null, [source])!;
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("simpleName", "simpleName")]
    [InlineData("obj.method", "obj.method")]
    [InlineData("name\"with\"quotes", "name\\\"with\\\"quotes")]
    [InlineData("path\\file", "path\\\\file")]
    [InlineData("line\nbreak", "line\\nbreak")]
    [InlineData("tab\there", "tab\\there")]
    [InlineData("", "")]
    public void EscapeJsonString_HandlesSpecialChars(string input, string expected)
    {
        var method = typeof(TreeSitterExtractor).GetMethod("EscapeJsonString",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.NotNull(method);
        var result = (string)method!.Invoke(null, [input])!;
        Assert.Equal(expected, result);
    }
}
