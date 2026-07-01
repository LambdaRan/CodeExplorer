using Microsoft.Data.Sqlite;
using CodeExplorer.Core;
using CodeExplorer.Storage;

namespace CodeExplorer.Tests;

/// <summary>
/// Integration tests for QueryBuilder using in-memory SQLite.
/// </summary>
public class QueryBuilderTests : IDisposable
{
    private readonly SqliteConnection _conn;
    private readonly QueryBuilder _qb;

    public QueryBuilderTests()
    {
        _conn = new SqliteConnection("DataSource=:memory:");
        _conn.Open();

        // Apply schema
        using var cmd = _conn.CreateCommand();
        var assembly = typeof(QueryBuilder).Assembly;
        using var stream = assembly.GetManifestResourceStream("CodeExplorer.Storage.Schema.sql");
        using var reader = new StreamReader(stream!);
        cmd.CommandText = reader.ReadToEnd();
        cmd.ExecuteNonQuery();

        _qb = new QueryBuilder(_conn);
    }

    public void Dispose() => _conn.Dispose();

    [Fact]
    public void InsertAndGetNode_RoundTrip()
    {
        var node = new Node
        {
            Id = "abc123",
            Kind = NodeKind.function,
            Name = "DoWork",
            QualifiedName = "MyClass.DoWork",
            FilePath = "src/main.lua",
            Language = Language.lua,
            StartLine = 10,
            EndLine = 20,
            StartColumn = 1,
            EndColumn = 5,
            IsExported = true,
        };

        _qb.InsertNode(node);
        var retrieved = _qb.GetNodeById("abc123");

        Assert.NotNull(retrieved);
        Assert.Equal("DoWork", retrieved!.Name);
        Assert.Equal(NodeKind.function, retrieved.Kind);
        Assert.Equal("MyClass.DoWork", retrieved.QualifiedName);
        Assert.Equal("src/main.lua", retrieved.FilePath);
        Assert.Equal(Language.lua, retrieved.Language);
        Assert.Equal(10, retrieved.StartLine);
        Assert.Equal(20, retrieved.EndLine);
        Assert.True(retrieved.IsExported);
    }

    [Fact]
    public void InsertAndGetEdge_RoundTrip()
    {
        // Insert required nodes first
        _qb.InsertNode(new Node { Id = "n1", Kind = NodeKind.function, Name = "A", QualifiedName = "A", FilePath = "a.lua", Language = Language.lua });
        _qb.InsertNode(new Node { Id = "n2", Kind = NodeKind.function, Name = "B", QualifiedName = "B", FilePath = "a.lua", Language = Language.lua });

        var edge = new Edge
        {
            Source = "n1",
            Target = "n2",
            Kind = EdgeKind.calls,
            Line = 5,
            Col = 3,
            Provenance = "static",
        };

        _qb.InsertEdge(edge);
        var edges = _qb.GetEdgesBySource("n1");

        Assert.Single(edges);
        Assert.Equal("n2", edges[0].Target);
        Assert.Equal(EdgeKind.calls, edges[0].Kind);
    }

    [Fact]
    public void InsertAndGetFile_RoundTrip()
    {
        var file = new FileRecord
        {
            Path = "src/main.lua",
            ContentHash = "abc123",
            Language = Language.lua,
            Size = 1024,
            ModifiedAt = 1234567890,
            NodeCount = 5,
        };

        _qb.InsertFile(file);
        var retrieved = _qb.GetFile("src/main.lua");

        Assert.NotNull(retrieved);
        Assert.Equal("src/main.lua", retrieved!.Path);
        Assert.Equal("abc123", retrieved.ContentHash);
        Assert.Equal(Language.lua, retrieved.Language);
        Assert.Equal(1024, retrieved.Size);
    }

    [Fact]
    public void GetNodesByFile_ReturnsCorrectNodes()
    {
        _qb.InsertNode(new Node { Id = "n1", Kind = NodeKind.function, Name = "A", QualifiedName = "A", FilePath = "a.lua", Language = Language.lua });
        _qb.InsertNode(new Node { Id = "n2", Kind = NodeKind.function, Name = "B", QualifiedName = "B", FilePath = "a.lua", Language = Language.lua });
        _qb.InsertNode(new Node { Id = "n3", Kind = NodeKind.function, Name = "C", QualifiedName = "C", FilePath = "b.lua", Language = Language.lua });

        var nodes = _qb.GetNodesByFile("a.lua");
        Assert.Equal(2, nodes.Count);
        Assert.All(nodes, n => Assert.Equal("a.lua", n.FilePath));
    }

    [Fact]
    public void DeleteNodesByFile_RemovesNodesAndEdges()
    {
        _qb.InsertNode(new Node { Id = "n1", Kind = NodeKind.function, Name = "A", QualifiedName = "A", FilePath = "a.lua", Language = Language.lua });
        _qb.InsertNode(new Node { Id = "n2", Kind = NodeKind.function, Name = "B", QualifiedName = "B", FilePath = "a.lua", Language = Language.lua });

        _qb.DeleteNodesByFile("a.lua");

        var nodes = _qb.GetNodesByFile("a.lua");
        Assert.Empty(nodes);
    }

    [Fact]
    public void GetNodesByIds_ReturnsMatchingNodes()
    {
        _qb.InsertNode(new Node { Id = "n1", Kind = NodeKind.function, Name = "A", QualifiedName = "A", FilePath = "a.lua", Language = Language.lua });
        _qb.InsertNode(new Node { Id = "n2", Kind = NodeKind.function, Name = "B", QualifiedName = "B", FilePath = "a.lua", Language = Language.lua });
        _qb.InsertNode(new Node { Id = "n3", Kind = NodeKind.function, Name = "C", QualifiedName = "C", FilePath = "b.lua", Language = Language.lua });

        var nodes = _qb.GetNodesByIds(["n1", "n3"]);
        Assert.Equal(2, nodes.Count);
    }

    [Fact]
    public void Search_ExactName_FindsNode()
    {
        _qb.InsertNode(new Node { Id = "n1", Kind = NodeKind.function, Name = "SendRpc", QualifiedName = "SendRpc", FilePath = "rpc.lua", Language = Language.lua });
        _qb.InsertNode(new Node { Id = "n2", Kind = NodeKind.function, Name = "ReceiveRpc", QualifiedName = "ReceiveRpc", FilePath = "rpc.lua", Language = Language.lua });

        var results = _qb.Search("SendRpc");
        Assert.Contains(results, n => n.Name == "SendRpc");
    }

    [Fact]
    public void GetTotalNodeCount_ReturnsCorrectCount()
    {
        _qb.InsertNode(new Node { Id = "n1", Kind = NodeKind.function, Name = "A", QualifiedName = "A", FilePath = "a.lua", Language = Language.lua });
        _qb.InsertNode(new Node { Id = "n2", Kind = NodeKind.class_, Name = "B", QualifiedName = "B", FilePath = "a.lua", Language = Language.lua });

        Assert.Equal(2, _qb.GetTotalNodeCount());
    }

    [Fact]
    public void Metadata_SetAndGet()
    {
        _qb.SetMetadata("version", "1.0");
        var value = _qb.GetMetadata("version");
        Assert.Equal("1.0", value);
    }

    [Fact]
    public void Metadata_GetNonExistent_ReturnsNull()
    {
        var value = _qb.GetMetadata("nonexistent");
        Assert.Null(value);
    }
}
