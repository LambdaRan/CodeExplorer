using System.Buffers.Binary;
using System.Text;
using CodeExplorer.Mcp;

namespace CodeExplorer.Tests;

/// <summary>
/// Tests for FrameProtocol — 4-byte BE length + UTF-8 JSON frame encoding/decoding.
/// </summary>
public class FrameProtocolTests
{
    [Fact]
    public void EncodeFrame_EmptyString()
    {
        var frame = FrameProtocol.EncodeFrame("");
        Assert.Equal(4, frame.Length); // 4-byte length prefix + 0 payload
        Assert.Equal(0, BinaryPrimitives.ReadInt32BigEndian(frame));
    }

    [Fact]
    public void EncodeFrame_SimpleJson()
    {
        var json = """{"method":"initialize"}""";
        var frame = FrameProtocol.EncodeFrame(json);

        var expectedPayload = Encoding.UTF8.GetBytes(json);
        Assert.Equal(4 + expectedPayload.Length, frame.Length);
        Assert.Equal(expectedPayload.Length, BinaryPrimitives.ReadInt32BigEndian(frame));

        var payload = Encoding.UTF8.GetString(frame, 4, expectedPayload.Length);
        Assert.Equal(json, payload);
    }

    [Fact]
    public void EncodeFrame_UnicodePayload()
    {
        var json = """{"name":"你好世界"}""";
        var frame = FrameProtocol.EncodeFrame(json);

        var expectedPayload = Encoding.UTF8.GetBytes(json);
        Assert.Equal(expectedPayload.Length, BinaryPrimitives.ReadInt32BigEndian(frame));
    }

    [Fact]
    public void TryReadFrame_CompleteFrame()
    {
        var json = """{"test":true}""";
        var encoded = FrameProtocol.EncodeFrame(json);

        var result = FrameProtocol.TryReadFrame(encoded, out var frame, out var consumed);
        Assert.Equal(FrameProtocol.FrameReadResult.Complete, result);
        Assert.Equal(encoded.Length, consumed);
        Assert.Equal(json, Encoding.UTF8.GetString(frame));
    }

    [Fact]
    public void TryReadFrame_NeedsMoreData_TooShort()
    {
        byte[] buffer = [0x00, 0x00]; // only 2 bytes, need 4 for length
        var result = FrameProtocol.TryReadFrame(buffer, out _, out var consumed);
        Assert.Equal(FrameProtocol.FrameReadResult.NeedsMoreData, result);
        Assert.Equal(0, consumed);
    }

    [Fact]
    public void TryReadFrame_NeedsMoreData_IncompletePayload()
    {
        byte[] buffer = new byte[8];
        BinaryPrimitives.WriteInt32BigEndian(buffer, 100); // claims 100 bytes payload
        // but only 4 bytes follow

        var result = FrameProtocol.TryReadFrame(buffer, out _, out var consumed);
        Assert.Equal(FrameProtocol.FrameReadResult.NeedsMoreData, result);
        Assert.Equal(0, consumed);
    }

    [Fact]
    public void TryReadFrame_TooLarge_NegativeLength()
    {
        byte[] buffer = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(buffer, -1);

        var result = FrameProtocol.TryReadFrame(buffer, out _, out _);
        Assert.Equal(FrameProtocol.FrameReadResult.TooLarge, result);
    }

    [Fact]
    public void TryReadFrame_TooLarge_ExceedsMaxPayload()
    {
        byte[] buffer = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(buffer, 11_000_000); // > 10MB

        var result = FrameProtocol.TryReadFrame(buffer, out _, out _);
        Assert.Equal(FrameProtocol.FrameReadResult.TooLarge, result);
    }

    [Fact]
    public void RoundTrip_EncodeThenRead()
    {
        var original = """{"jsonrpc":"2.0","method":"hello","id":1}""";
        var frame = FrameProtocol.EncodeFrame(original);
        var result = FrameProtocol.TryReadFrame(frame, out var payload, out var consumed);

        Assert.Equal(FrameProtocol.FrameReadResult.Complete, result);
        Assert.Equal(frame.Length, consumed);
        var decoded = Encoding.UTF8.GetString(payload);
        Assert.Equal(original, decoded);
    }

    [Fact]
    public async Task WriteFrameAsync_WritesToStream()
    {
        var json = """{"test":"stream"}""";
        using var ms = new MemoryStream();

        await FrameProtocol.WriteFrameAsync(ms, json);

        ms.Position = 0;
        var bytes = ms.ToArray();
        var expectedPayload = Encoding.UTF8.GetBytes(json);
        Assert.Equal(4 + expectedPayload.Length, bytes.Length);
        Assert.Equal(expectedPayload.Length, BinaryPrimitives.ReadInt32BigEndian(bytes));
    }

    [Fact]
    public void DeserializeMessage_RoundTrip()
    {
        var obj = new { name = "test", value = 42 };
        var json = FrameProtocol.SerializeMessage(obj);
        Assert.Contains("test", json);
        Assert.Contains("42", json);
    }
}
