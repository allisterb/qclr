namespace QClr.Debug;

using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>
/// The Debug Adapter Protocol's framing on a pair of streams: each message is <c>Content-Length: N</c>, a blank line and
/// N bytes of UTF-8 JSON. Reads come from one thread; writes are serialized, since replies and events come from several.
/// </summary>
public sealed class DapStream
{
    #region Constructors
    public DapStream(Stream input, Stream output, Action<string>? trace = null)
    {
        this.input = input;
        this.output = output;
        this.trace = trace;
    }
    #endregion

    #region Methods
    /// <summary>
    /// The next message, or null at the end of the input. A malformed header or body is an <see cref="InvalidDataException"/>;
    /// input ending inside a body is an <see cref="EndOfStreamException"/>.
    /// </summary>
    public JsonObject? Read()
    {
        int? length = null;
        while (ReadHeaderLine() is { } line)
        {
            if (line.Length == 0)
            {
                if (length is null) throw new InvalidDataException("a DAP message without Content-Length");
                var body = new byte[length.Value];
                input.ReadExactly(body);
                var json = Encoding.UTF8.GetString(body);
                trace?.Invoke("<- " + json);
                try { return JsonNode.Parse(json) as JsonObject ?? throw new InvalidDataException("a DAP message that isn't a JSON object"); }
                catch (JsonException e) { throw new InvalidDataException($"a DAP message that isn't JSON ({e.Message})", e); }
            }
            var colon = line.IndexOf(':');
            if (colon > 0 && line[..colon].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                length = int.TryParse(line[(colon + 1)..].Trim(), out var n) && n is >= 0 and <= MaxBody
                    ? n : throw new InvalidDataException($"a DAP Content-Length of '{line[(colon + 1)..].Trim()}'");
        }
        return null;
    }

    /// <summary>Writes one message, stamping its <c>seq</c>.</summary>
    public void Write(JsonObject message)
    {
        lock (output)
        {
            message["seq"] = ++seq;
            var json = message.ToJsonString();
            trace?.Invoke("-> " + json);
            var body = Encoding.UTF8.GetBytes(json);
            output.Write(Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n"));
            output.Write(body);
            output.Flush();
        }
    }

    // A header line without its CR LF; null at the end of the input
    private string? ReadHeaderLine()
    {
        var line = new StringBuilder();
        while (true)
        {
            var b = input.ReadByte();
            if (b < 0) return line.Length == 0 ? null : throw new InvalidDataException("the input ended inside a DAP header");
            if (b == '\n') return line.ToString().TrimEnd('\r');
            if (line.Length == MaxHeaderLine) throw new InvalidDataException("a DAP header line too long");
            line.Append((char)b);
        }
    }
    #endregion

    #region Fields
    // Bounds against a broken client: DAP messages are small (a large evaluate result is a few hundred KiB)
    private const int MaxBody = 64 * 1024 * 1024, MaxHeaderLine = 1024;

    private readonly Stream input;

    private readonly Stream output;

    private readonly Action<string>? trace;

    private int seq;
    #endregion
}
