using CodeExplorer.Ignore;

namespace CodeExplorer.Tests;

/// <summary>
/// Tests for CeIgnoreParser — gitignore-compatible glob pattern matching.
/// </summary>
public class CeIgnoreParserTests
{
    private static CeIgnoreParser CreateParserWithRules(string rootDir, params string[] rules)
    {
        var dir = Path.Combine(rootDir, ".ceignore");
        File.WriteAllLines(dir, rules);
        var parser = new CeIgnoreParser(rootDir);
        parser.Load(dir);
        return parser;
    }

    [Fact]
    public void IsIgnored_SimpleWildcard()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "ce_test_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmpDir);
        try
        {
            var parser = CreateParserWithRules(tmpDir, "*.log");
            Assert.True(parser.IsIgnored("app.log", false));
            Assert.True(parser.IsIgnored("debug.log", false));
            Assert.False(parser.IsIgnored("app.txt", false));
        }
        finally { Directory.Delete(tmpDir, true); }
    }

    [Fact]
    public void IsIgnored_DirectoryPattern()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "ce_test_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmpDir);
        try
        {
            var parser = CreateParserWithRules(tmpDir, "node_modules/");
            Assert.True(parser.IsIgnored("node_modules", true));
        }
        finally { Directory.Delete(tmpDir, true); }
    }

    [Fact]
    public void IsIgnored_DoubleStarGlob()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "ce_test_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmpDir);
        try
        {
            var parser = CreateParserWithRules(tmpDir, "**/*.tmp");
            Assert.True(parser.IsIgnored("foo.tmp", false));
            Assert.True(parser.IsIgnored("a/b/foo.tmp", false));
            Assert.True(parser.IsIgnored("a/b/c/foo.tmp", false));
            Assert.False(parser.IsIgnored("foo.txt", false));
        }
        finally { Directory.Delete(tmpDir, true); }
    }

    [Fact]
    public void IsIgnored_NegationPattern()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "ce_test_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmpDir);
        try
        {
            var parser = CreateParserWithRules(tmpDir, "*.log", "!important.log");
            Assert.True(parser.IsIgnored("debug.log", false));
            Assert.False(parser.IsIgnored("important.log", false));
        }
        finally { Directory.Delete(tmpDir, true); }
    }

    [Fact]
    public void IsIgnored_QuestionMarkWildcard()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "ce_test_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmpDir);
        try
        {
            var parser = CreateParserWithRules(tmpDir, "file?.txt");
            Assert.True(parser.IsIgnored("file1.txt", false));
            Assert.True(parser.IsIgnored("fileA.txt", false));
            Assert.False(parser.IsIgnored("file.txt", false));
            Assert.False(parser.IsIgnored("file12.txt", false));
        }
        finally { Directory.Delete(tmpDir, true); }
    }

    [Fact]
    public void IsIgnored_AnchoredPattern()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "ce_test_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmpDir);
        try
        {
            var parser = CreateParserWithRules(tmpDir, "/root_only.txt");
            Assert.True(parser.IsIgnored("root_only.txt", false));
        }
        finally { Directory.Delete(tmpDir, true); }
    }

    [Fact]
    public void IsIgnored_CharacterClass()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "ce_test_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmpDir);
        try
        {
            var parser = CreateParserWithRules(tmpDir, "[abc].txt");
            Assert.True(parser.IsIgnored("a.txt", false));
            Assert.True(parser.IsIgnored("b.txt", false));
            Assert.True(parser.IsIgnored("c.txt", false));
            Assert.False(parser.IsIgnored("d.txt", false));
        }
        finally { Directory.Delete(tmpDir, true); }
    }

    [Fact]
    public void IsIgnored_BuiltinRules_IgnoreDotDirectories()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "ce_test_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmpDir);
        try
        {
            // No custom rules — only builtins
            File.WriteAllLines(Path.Combine(tmpDir, ".ceignore"), []);
            var parser = new CeIgnoreParser(tmpDir);
            parser.Load(Path.Combine(tmpDir, ".ceignore"));

            // Directory-only patterns match directory names
            Assert.True(parser.IsIgnored(".git", true));
            Assert.True(parser.IsIgnored(".svn", true));
            Assert.True(parser.IsIgnored("node_modules", true));
        }
        finally { Directory.Delete(tmpDir, true); }
    }

    [Fact]
    public void DefaultContent_IsNotEmpty()
    {
        var content = CeIgnoreParser.DefaultContent();
        Assert.False(string.IsNullOrWhiteSpace(content));
    }
}
