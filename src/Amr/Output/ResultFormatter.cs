using System.Globalization;
using System.Text;
using System.Text.Json;
using Amr.Config;
using StackExchange.Redis;

namespace Amr.Output;

/// <summary>Renders Redis replies as redis-cli style text, raw values, or JSON.</summary>
public sealed class ResultFormatter(OutputFormat format, bool color)
{
    private const string Dim = "\e[2m";
    private const string Red = "\e[31m";
    private const string Reset = "\e[0m";
    /// <summary>JSON written to stdout keeps non-ASCII text and quotes readable (no HTML-safe escaping).</summary>
    public static readonly JsonWriterOptions JsonOptions = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public OutputFormat Format { get; } = format == OutputFormat.Auto
        ? throw new ArgumentException("Resolve Auto before formatting.", nameof(format))
        : format;

    /// <summary>Nesting beyond this is shown as a placeholder instead of recursing further.</summary>
    private const int MaxDepth = 128;

    public string Render(RedisResult result) => Format switch
    {
        OutputFormat.Raw => RenderRaw(result),
        OutputFormat.Json => RenderJson(result),
        _ => RenderText(result, 0),
    };

    /// <summary>
    /// Text mode for commands whose reply is a human-readable document (INFO, CLIENT LIST, CLUSTER NODES, ...):
    /// printed as plain lines like redis-cli does, instead of one quoted string.
    /// </summary>
    public string RenderPlainText(RedisResult result) =>
        !result.IsNull && result.Resp3Type is ResultType.BulkString or ResultType.VerbatimString or ResultType.SimpleString
            ? Sanitize.ForTerminal(VerbatimText(result).Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n'))
            : Render(result);

    /// <summary>
    /// Writes a reply in raw mode as exact bytes: one line per value, nothing trimmed, nil as an empty line.
    /// When stdout is a terminal, control characters are escaped instead.
    /// </summary>
    public static void WriteRaw(RedisResult result, Stream stream, bool escapeControl)
    {
        WriteRawCore(result, stream, escapeControl, 0);
    }

    private static void WriteRawCore(RedisResult r, Stream stream, bool escapeControl, int depth)
    {
        if (r.IsNull)
        {
            stream.WriteByte((byte)'\n');
            return;
        }

        switch (r.Resp3Type)
        {
            case ResultType.Array or ResultType.Set or ResultType.Push or ResultType.Map or ResultType.Attribute:
                if (depth >= MaxDepth)
                {
                    WriteLine(stream, "(nested too deeply)");
                    return;
                }

                foreach (var item in Resp(r))
                {
                    WriteRawCore(item, stream, escapeControl, depth + 1);
                }

                return;
            case ResultType.Double:
                WriteLine(stream, FormatDouble((double)r));
                return;
            case ResultType.Boolean:
                WriteLine(stream, (bool)r ? "1" : "0");
                return;
            case ResultType.VerbatimString:
                WriteLine(stream, escapeControl ? Sanitize.ForTerminal(VerbatimText(r)) : VerbatimText(r));
                return;
            case ResultType.BulkString:
                var bytes = (byte[]?)r ?? [];
                if (escapeControl)
                {
                    WriteLine(stream, Sanitize.ForTerminal(DecodeForDisplay(bytes)));
                }
                else
                {
                    stream.Write(bytes);
                    stream.WriteByte((byte)'\n');
                }

                return;
            default:
                WriteLine(stream, escapeControl ? Sanitize.ForTerminal(r.ToString()) : r.ToString());
                return;
        }
    }

    private static void WriteLine(Stream stream, string text)
    {
        stream.Write(Encoding.UTF8.GetBytes(text));
        stream.WriteByte((byte)'\n');
    }

    private static string DecodeForDisplay(byte[] bytes)
    {
        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            var quoted = QuoteBytes(bytes);
            return quoted[1..^1];
        }
    }

    /// <summary>RESP3 verbatim strings carry a 3-letter format prefix ("txt:") that is not part of the text.</summary>
    private static string VerbatimText(RedisResult r)
    {
        var text = r.ToString();
        return r.Resp3Type == ResultType.VerbatimString && text.Length >= 4 && text[3] == ':' ? text[4..] : text;
    }

    public string RenderError(string message) => Format switch
    {
        OutputFormat.Json => RenderJsonError(message),
        OutputFormat.Raw => Sanitize.ForTerminal(message),
        _ => Paint($"(error) {Sanitize.ForTerminal(message)}", Red),
    };

    private static string RenderJsonError(string message)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, JsonOptions))
        {
            w.WriteStartObject();
            w.WriteString("error", message);
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    // ---- text (redis-cli compatible) -------------------------------------------------------

    private string RenderText(RedisResult r, int depth)
    {
        if (depth > MaxDepth)
        {
            return Paint("(nested too deeply)", Dim);
        }

        if (r.IsNull)
        {
            return Paint("(nil)", Dim);
        }

        switch (r.Resp3Type)
        {
            case ResultType.Integer:
                return Paint("(integer) ", Dim) + r;
            case ResultType.Double:
                return Paint("(double) ", Dim) + FormatDouble((double)r);
            case ResultType.Boolean:
                return Paint((bool)r ? "(true)" : "(false)", Dim);
            case ResultType.BigInteger:
                return Paint("(big number) ", Dim) + r;
            case ResultType.SimpleString:
                return Sanitize.ForTerminal(r.ToString());
            case ResultType.VerbatimString:
                return Sanitize.ForTerminal(VerbatimText(r).Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n'));
            case ResultType.Error:
            case ResultType.BlobError:
                return Paint($"(error) {Sanitize.ForTerminal(r.ToString())}", Red);
            case ResultType.Array:
            case ResultType.Set:
            case ResultType.Push:
                return RenderTextList(Resp(r), r.Resp3Type == ResultType.Set ? "set" : "array", depth);
            case ResultType.Map:
            case ResultType.Attribute:
                return RenderTextMap(Resp(r), depth);
            default:
                return QuoteBytes((byte[]?)r ?? []);
        }
    }

    private string RenderTextList(RedisResult[] items, string kind, int depth)
    {
        if (items.Length == 0)
        {
            return Paint($"(empty {kind})", Dim);
        }

        var width = items.Length.ToString(CultureInfo.InvariantCulture).Length;
        var sb = new StringBuilder();
        for (var i = 0; i < items.Length; i++)
        {
            var prefix = $"{(i + 1).ToString(CultureInfo.InvariantCulture).PadLeft(width)}) ";
            AppendIndented(sb, Paint(prefix, Dim), prefix.Length, RenderText(items[i], depth + 1));
        }

        return sb.ToString().TrimEnd('\n');
    }

    private string RenderTextMap(RedisResult[] items, int depth)
    {
        if (items.Length == 0)
        {
            return Paint("(empty hash)", Dim);
        }

        var pairs = items.Length / 2;
        var width = pairs.ToString(CultureInfo.InvariantCulture).Length;
        var sb = new StringBuilder();
        for (var i = 0; i < pairs; i++)
        {
            var number = $"{(i + 1).ToString(CultureInfo.InvariantCulture).PadLeft(width)}# ";
            var key = items[i * 2].IsNull ? "(nil)" : QuoteBytes((byte[]?)items[i * 2] ?? []);
            var plainPrefix = $"{number}{key} => ";
            AppendIndented(sb, Paint(number, Dim) + key + " => ", plainPrefix.Length, RenderText(items[(i * 2) + 1], depth + 1));
        }

        return sb.ToString().TrimEnd('\n');
    }

    private static void AppendIndented(StringBuilder sb, string prefix, int indent, string body)
    {
        var lines = body.Split('\n');
        sb.Append(prefix).Append(lines[0]).Append('\n');
        var pad = new string(' ', indent);
        foreach (var line in lines.Skip(1))
        {
            sb.Append(pad).Append(line).Append('\n');
        }
    }

    /// <summary>
    /// Quotes a bulk string like redis-cli: escapes quotes, backslashes and control characters and shows
    /// invalid UTF-8 bytes as <c>\xHH</c>. Valid UTF-8 text is shown as-is so non-English data stays readable.
    /// </summary>
    public static string QuoteBytes(ReadOnlySpan<byte> bytes)
    {
        var sb = new StringBuilder("\"");
        string? text = null;
        try
        {
            text = StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
        }

        if (text is not null)
        {
            foreach (var c in text)
            {
                AppendEscaped(sb, c);
            }
        }
        else
        {
            foreach (var b in bytes)
            {
                if (b < 0x80)
                {
                    AppendEscaped(sb, (char)b);
                }
                else
                {
                    sb.Append(CultureInfo.InvariantCulture, $"\\x{b:x2}");
                }
            }
        }

        return sb.Append('"').ToString();
    }

    private static void AppendEscaped(StringBuilder sb, char c)
    {
        switch (c)
        {
            case '\\': sb.Append("\\\\"); break;
            case '"': sb.Append("\\\""); break;
            case '\n': sb.Append("\\n"); break;
            case '\r': sb.Append("\\r"); break;
            case '\t': sb.Append("\\t"); break;
            case '\a': sb.Append("\\a"); break;
            case '\b': sb.Append("\\b"); break;
            default:
                if (char.IsControl(c))
                {
                    sb.Append(CultureInfo.InvariantCulture, $"\\x{(int)c:x2}");
                }
                else
                {
                    sb.Append(c);
                }

                break;
        }
    }

    // ---- raw ------------------------------------------------------------------------------

    /// <summary>Raw rendering as text (used for --all-shards lines); <see cref="WriteRaw"/> is the byte-exact path.</summary>
    private static string RenderRaw(RedisResult r)
    {
        using var stream = new MemoryStream();
        WriteRawCore(r, stream, escapeControl: true, 0);
        var text = Encoding.UTF8.GetString(stream.ToArray());
        return text.EndsWith('\n') ? text[..^1] : text;
    }


    // ---- json -----------------------------------------------------------------------------

    private static string RenderJson(RedisResult r)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, JsonOptions))
        {
            WriteJson(r, writer);
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    public static void WriteJson(RedisResult r, Utf8JsonWriter w) => WriteJson(r, w, 0);

    private static void WriteJson(RedisResult r, Utf8JsonWriter w, int depth)
    {
        if (depth > MaxDepth)
        {
            w.WriteStringValue("(nested too deeply)");
            return;
        }

        if (r.IsNull)
        {
            w.WriteNullValue();
            return;
        }

        switch (r.Resp3Type)
        {
            case ResultType.Integer:
                w.WriteNumberValue((long)r);
                break;
            case ResultType.Double:
                var d = (double)r;
                if (double.IsFinite(d))
                {
                    w.WriteNumberValue(d);
                }
                else
                {
                    w.WriteStringValue(FormatDouble(d));
                }

                break;
            case ResultType.Boolean:
                w.WriteBooleanValue((bool)r);
                break;
            case ResultType.Error or ResultType.BlobError:
                w.WriteStartObject();
                w.WriteString("error", r.ToString());
                w.WriteEndObject();
                break;
            case ResultType.Array or ResultType.Set or ResultType.Push:
                w.WriteStartArray();
                foreach (var item in Resp(r))
                {
                    WriteJson(item, w, depth + 1);
                }

                w.WriteEndArray();
                break;
            case ResultType.Map or ResultType.Attribute:
                var items = Resp(r);
                w.WriteStartObject();
                for (var i = 0; i + 1 < items.Length; i += 2)
                {
                    w.WritePropertyName(items[i].ToString());
                    WriteJson(items[i + 1], w, depth + 1);
                }

                w.WriteEndObject();
                break;
            case ResultType.VerbatimString:
                w.WriteStringValue(VerbatimText(r));
                break;
            default:
                w.WriteStringValue(r.ToString());
                break;
        }
    }

    // ---- helpers --------------------------------------------------------------------------

    private static RedisResult[] Resp(RedisResult r) => (RedisResult[]?)r ?? [];

    private static string FormatDouble(double d) => d switch
    {
        double.PositiveInfinity => "inf",
        double.NegativeInfinity => "-inf",
        _ when double.IsNaN(d) => "nan",
        _ => d.ToString("R", CultureInfo.InvariantCulture),
    };

    private string Paint(string text, string ansi) => color ? ansi + text + Reset : text;
}
