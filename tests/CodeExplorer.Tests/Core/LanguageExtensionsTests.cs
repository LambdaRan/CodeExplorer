using CodeExplorer.Core;

namespace CodeExplorer.Tests;

/// <summary>
/// Tests for LanguageExtensions — extension-to-language mapping and separators.
/// </summary>
public class LanguageExtensionsTests
{
    [Theory]
    [InlineData("ts", Language.typescript)]
    [InlineData("tsx", Language.typescript)]
    [InlineData("js", Language.javascript)]
    [InlineData("jsx", Language.javascript)]
    [InlineData("mjs", Language.javascript)]
    [InlineData("py", Language.python)]
    [InlineData("go", Language.go)]
    [InlineData("rs", Language.rust)]
    [InlineData("cs", Language.csharp)]
    [InlineData("c", Language.c)]
    [InlineData("h", Language.c)]
    [InlineData("cpp", Language.cpp)]
    [InlineData("hpp", Language.cpp)]
    [InlineData("cc", Language.cpp)]
    [InlineData("lua", Language.lua)]
    public void FromExtension_KnownExtensions(string ext, Language expected)
    {
        var result = LanguageExtensions.FromExtension(ext.AsSpan());
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("TS")]
    [InlineData("Ts")]
    [InlineData("PY")]
    [InlineData("Lua")]
    [InlineData("GO")]
    public void FromExtension_CaseInsensitive(string ext)
    {
        var result = LanguageExtensions.FromExtension(ext.AsSpan());
        Assert.NotNull(result);
    }

    [Theory]
    [InlineData("xyz")]
    [InlineData("rb")]
    [InlineData("java")]
    [InlineData("")]
    public void FromExtension_UnknownExtension_ReturnsNull(string ext)
    {
        var result = LanguageExtensions.FromExtension(ext.AsSpan());
        Assert.Null(result);
    }

    [Fact]
    public void GetExtensions_ReturnsCachedArray()
    {
        var a = LanguageExtensions.GetExtensions(Language.lua);
        var b = LanguageExtensions.GetExtensions(Language.lua);
        Assert.Same(a, b);
    }

    [Fact]
    public void GetExtensions_ContainsExpectedValues()
    {
        var exts = LanguageExtensions.GetExtensions(Language.typescript);
        Assert.Contains("ts", exts);
        Assert.Contains("tsx", exts);
    }

    [Theory]
    [InlineData(Language.csharp, ".")]
    [InlineData(Language.typescript, ".")]
    [InlineData(Language.cpp, "::")]
    [InlineData(Language.rust, "::")]
    [InlineData(Language.go, "::")]
    [InlineData(Language.lua, ".")]
    [InlineData(Language.python, ".")]
    public void QualifiedNameSeparator_CorrectPerLanguage(Language lang, string expected)
    {
        Assert.Equal(expected, lang.QualifiedNameSeparator());
    }
}
