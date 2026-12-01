using System.Globalization;
using System.Text;

namespace Amr.Output;

/// <summary>
/// Neutralizes terminal control characters in untrusted text (data from Redis, server errors, token claims,
/// profile and host names) before it is shown. Without this, a stored value such as <c>ESC ] 52 ; ...</c> could
/// write to the viewer's clipboard, clear the screen or spoof output.
/// </summary>
public static class Sanitize
{
    /// <summary>Replaces C0/C1 control characters (except newline and tab) with visible <c>\xHH</c> escapes.</summary>
    public static string ForTerminal(string text) => ForTerminal(text, keepNewlines: true);

    /// <summary>Like <see cref="ForTerminal(string)"/>, optionally escaping newlines too (for single-line contexts).</summary>
    public static string ForTerminal(string text, bool keepNewlines)
    {
        if (!NeedsEscaping(text, keepNewlines))
        {
            return text;
        }

        var sb = new StringBuilder(text.Length + 8);
        foreach (var c in text)
        {
            if (IsUnsafe(c, keepNewlines))
            {
                sb.Append(CultureInfo.InvariantCulture, $"\\x{(int)c:x2}");
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    private static bool NeedsEscaping(string text, bool keepNewlines)
    {
        foreach (var c in text)
        {
            if (IsUnsafe(c, keepNewlines))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsUnsafe(char c, bool keepNewlines) =>
        (c < 0x20 && !(c == '\t' || (keepNewlines && (c == '\n' || c == '\r'))))
        || c == 0x7f
        || (c >= 0x80 && c <= 0x9f);
}
