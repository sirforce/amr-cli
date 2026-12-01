using System.Text;
using StackExchange.Redis;

namespace Amr.Commands;

/// <summary>A single argument parsed from a command line, with its source span.</summary>
/// <param name="Bytes">The decoded argument bytes (escapes resolved).</param>
/// <param name="Start">Index of the first character of the token in the source text (including quotes).</param>
/// <param name="End">Index one past the last character of the token in the source text.</param>
/// <param name="Quoted">Whether the token was quoted.</param>
public sealed record CommandToken(byte[] Bytes, int Start, int End, bool Quoted)
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public string Text { get; } = Decode(Bytes);

    /// <summary>The argument as a RedisValue: a string when valid UTF-8, raw bytes otherwise.</summary>
    public RedisValue ToRedisValue() => IsText ? (RedisValue)Text : (RedisValue)Bytes;

    /// <summary>The argument as a RedisKey (used for cluster slot routing).</summary>
    public RedisKey ToRedisKey() => IsText ? new RedisKey(Text) : (RedisKey)Bytes;

    /// <summary>Whether the bytes are valid UTF-8 text.</summary>
    public bool IsText { get; } = IsUtf8(Bytes);

    /// <summary>Creates a token for an argument that did not come from a typed line (e.g. shell argv).</summary>
    public static CommandToken FromText(string text) => new(Encoding.UTF8.GetBytes(text), 0, 0, false);

    private static string Decode(byte[] bytes) =>
        IsUtf8(bytes) ? Encoding.UTF8.GetString(bytes) : Encoding.Latin1.GetString(bytes);

    private static bool IsUtf8(byte[] bytes)
    {
        try
        {
            StrictUtf8.GetCharCount(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }
}

/// <summary>Result of tokenizing a line.</summary>
public sealed record TokenizeResult(IReadOnlyList<CommandToken> Tokens, string? Error, bool Unterminated)
{
    public bool Success => Error is null;
}

/// <summary>
/// Splits a command line into arguments using the same rules as redis-cli (<c>sdssplitargs</c>):
/// <list type="bullet">
/// <item>Arguments are separated by whitespace.</item>
/// <item><c>"double quotes"</c> support escapes: <c>\n \r \t \b \a \\ \"</c> and <c>\xHH</c> for arbitrary bytes.</item>
/// <item><c>'single quotes'</c> are literal except for <c>\'</c>.</item>
/// <item>A closing quote must be followed by whitespace or end of line.</item>
/// </list>
/// </summary>
public static class CommandTokenizer
{
    public static TokenizeResult Tokenize(string line)
    {
        var tokens = new List<CommandToken>();
        var buffer = new List<byte>();
        var i = 0;

        while (true)
        {
            while (i < line.Length && char.IsWhiteSpace(line[i]))
            {
                i++;
            }

            if (i >= line.Length)
            {
                return new TokenizeResult(tokens, null, false);
            }

            var start = i;
            buffer.Clear();
            var quote = line[i] is '"' or '\'' ? line[i] : '\0';
            if (quote != '\0')
            {
                i++;
            }

            var closed = quote == '\0';
            while (i < line.Length)
            {
                var c = line[i];
                if (quote == '\0')
                {
                    if (char.IsWhiteSpace(c))
                    {
                        break;
                    }

                    AppendChar(buffer, line, ref i);
                    continue;
                }

                if (quote == '"' && c == '\\' && i + 1 < line.Length)
                {
                    var next = line[i + 1];
                    if (next == 'x' && i + 3 < line.Length && IsHex(line[i + 2]) && IsHex(line[i + 3]))
                    {
                        buffer.Add(Convert.ToByte(line.Substring(i + 2, 2), 16));
                        i += 4;
                        continue;
                    }

                    byte? escaped = next switch
                    {
                        'n' => (byte)'\n',
                        'r' => (byte)'\r',
                        't' => (byte)'\t',
                        'b' => (byte)'\b',
                        'a' => (byte)'\a',
                        _ => null,
                    };
                    if (escaped is { } b)
                    {
                        buffer.Add(b);
                        i += 2;
                    }
                    else
                    {
                        i++; // drop the backslash, keep the next char literally (\\ and \")
                        AppendChar(buffer, line, ref i);
                    }

                    continue;
                }

                if (quote == '\'' && c == '\\' && i + 1 < line.Length && line[i + 1] == '\'')
                {
                    buffer.Add((byte)'\'');
                    i += 2;
                    continue;
                }

                if (c == quote)
                {
                    i++;
                    closed = true;
                    if (i < line.Length && !char.IsWhiteSpace(line[i]))
                    {
                        return new TokenizeResult(tokens, $"Closing quote must be followed by a space (position {i + 1}).", false);
                    }

                    break;
                }

                AppendChar(buffer, line, ref i);
            }

            tokens.Add(new CommandToken(buffer.ToArray(), start, i, quote != '\0'));
            if (!closed)
            {
                return new TokenizeResult(tokens, "Unbalanced quotes in command.", true);
            }
        }
    }

    /// <summary>Quotes a value so that <see cref="Tokenize"/> reads it back unchanged, if needed.</summary>
    public static string Quote(string value)
    {
        if (value.Length > 0 && !value.Any(c => char.IsWhiteSpace(c) || c is '"' or '\'' || char.IsControl(c)))
        {
            return value;
        }

        var sb = new StringBuilder("\"");
        foreach (var c in value)
        {
            sb.Append(c switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                _ when char.IsControl(c) && c < 0x100 => $"\\x{(int)c:x2}",
                _ => c.ToString(),
            });
        }

        return sb.Append('"').ToString();
    }

    private static void AppendChar(List<byte> buffer, string line, ref int i)
    {
        var length = char.IsHighSurrogate(line[i]) && i + 1 < line.Length ? 2 : 1;
        buffer.AddRange(Encoding.UTF8.GetBytes(line, i, length));
        i += length;
    }

    private static bool IsHex(char c) => char.IsAsciiHexDigit(c);
}
