using System.Globalization;
using System.Text;
using Amr.Commands;

namespace Amr.Repl;

public enum CompletionKind
{
    Command,
    Keyword,
    Key,
    Meta,
    Value,
}

public sealed record CompletionCandidate(string Text, string Display, string? Description, CompletionKind Kind);

/// <param name="Start">Start of the text span the completion replaces.</param>
/// <param name="Length">Length of the span to replace.</param>
/// <param name="Items">Matching candidates.</param>
public sealed record CompletionResult(int Start, int Length, IReadOnlyList<CompletionCandidate> Items);

public enum HighlightKind
{
    Command,
    UnknownCommand,
    Meta,
    Keyword,
    Key,
    QuotedText,
    Number,
}

public sealed record HighlightSpan(int Start, int Length, HighlightKind Kind);

/// <summary>
/// Context-aware completion and syntax highlighting for the interactive prompt. Knows commands,
/// subcommands and keyword arguments from the <see cref="CommandCatalog"/>, and suggests key names
/// (via SCAN) at positions where the command expects a key.
/// </summary>
public sealed class CompletionEngine(
    Func<CommandCatalog> catalog,
    Func<string, CancellationToken, Task<IReadOnlyList<string>>>? keySource = null)
{
    private const int MaxItems = 300;

    /// <summary>Finds the word being completed: its span, decoded prefix and argument index.</summary>
    public static (int Start, int Length, string Prefix, int Index, IReadOnlyList<CommandToken> Previous)? Locate(string text, int caret)
    {
        caret = Math.Clamp(caret, 0, text.Length);
        var before = CommandTokenizer.Tokenize(text[..caret]);
        if (!before.Success && !before.Unterminated)
        {
            return null;
        }

        var tokens = before.Tokens;
        var end = caret;
        while (end < text.Length && !char.IsWhiteSpace(text[end]))
        {
            end++;
        }

        if (caret == 0 || char.IsWhiteSpace(text[caret - 1]) && !before.Unterminated)
        {
            return (caret, end - caret, "", tokens.Count, tokens);
        }

        var current = tokens[^1];
        return (current.Start, end - current.Start, current.Text, tokens.Count - 1, tokens.Take(tokens.Count - 1).ToArray());
    }

    public async Task<CompletionResult> CompleteAsync(string text, int caret, bool includeKeys, CancellationToken ct)
    {
        var located = Locate(text, caret);
        if (located is not { } loc)
        {
            return new CompletionResult(caret, 0, []);
        }

        var cat = catalog();
        var words = loc.Previous.Select(t => t.Text).ToList();
        var items = new List<CompletionCandidate>();
        var lower = PrefersLowerCase(loc.Prefix);

        if (loc.Index == 0)
        {
            if (loc.Prefix.Length == 0 || loc.Prefix.StartsWith(':'))
            {
                items.AddRange(MetaCommands.All.Select(m => new CompletionCandidate(m.Name, m.Name, $"{m.Syntax}\n{m.Description}".Trim(), CompletionKind.Meta)));
            }

            if (!loc.Prefix.StartsWith(':'))
            {
                items.AddRange(cat.TopLevel.Select(c => Command(c, c.Name, lower)));
            }
        }
        else if (words[0].Equals(":all", StringComparison.OrdinalIgnoreCase))
        {
            // ":all GET k" completes like "GET k".
            var shifted = text[(loc.Previous[0].End)..].TrimStart();
            var offset = text.Length - shifted.Length;
            var inner = await CompleteAsync(shifted, Math.Max(0, caret - offset), includeKeys, ct).ConfigureAwait(false);
            return inner with { Start = inner.Start + offset };
        }
        else if (words[0].StartsWith(':'))
        {
            var meta = MetaCommands.Find(words[0]);
            if (meta?.Values is { } values && loc.Index == 1)
            {
                items.AddRange(values.Select(v => new CompletionCandidate(v, v, null, CompletionKind.Value)));
            }
            else if (meta?.Name == ":help" && loc.Index == 1)
            {
                items.AddRange(MetaCommands.All.Select(m => new CompletionCandidate(m.Name, m.Name, m.Description, CompletionKind.Meta)));
                items.AddRange(cat.TopLevel.Select(c => Command(c, c.Name, lower)));
            }
            else if (meta?.Name == ":help" && loc.Index == 2 && cat.Find(words[1]) is { IsContainer: true })
            {
                items.AddRange(cat.SubcommandsOf(words[1]).Select(c => Command(c, c.Name[(c.Name.IndexOf(' ', StringComparison.Ordinal) + 1)..], lower)));
            }
            else if (meta?.Name is ":inspect" && loc.Index == 1 && includeKeys)
            {
                items.AddRange(await KeysAsync(loc.Prefix, ct).ConfigureAwait(false));
            }
            else if (meta?.Name is ":keys" && loc.Index == 2)
            {
                items.AddRange(KeyTypes.Select(t => new CompletionCandidate(t, t, null, CompletionKind.Value)));
            }
        }
        else if (loc.Index == 1 && cat.Find(words[0]) is { IsContainer: true })
        {
            items.AddRange(cat.SubcommandsOf(words[0]).Select(c => Command(c, c.Name[(c.Name.IndexOf(' ', StringComparison.Ordinal) + 1)..], lower)));
        }
        else if (cat.Resolve(words) is { } spec)
        {
            if (spec.IsKeyPosition(loc.Index, loc.Index + 1))
            {
                if (includeKeys)
                {
                    items.AddRange(await KeysAsync(loc.Prefix, ct).ConfigureAwait(false));
                }
            }
            else
            {
                var used = new HashSet<string>(words, StringComparer.OrdinalIgnoreCase);
                items.AddRange(spec.Tokens
                    .Where(t => !used.Contains(t))
                    .Select(t => new CompletionCandidate(lower ? t.ToLowerInvariant() : t, t, spec.FullSyntax, CompletionKind.Keyword)));
            }
        }

        var matches = items
            .Where(i => i.Kind == CompletionKind.Key
                ? i.Display.StartsWith(loc.Prefix, StringComparison.Ordinal)
                : i.Display.StartsWith(loc.Prefix, StringComparison.OrdinalIgnoreCase))
            .DistinctBy(i => i.Text)
            .Take(MaxItems)
            .ToList();
        return new CompletionResult(loc.Start, loc.Length, matches);
    }

    public IReadOnlyList<HighlightSpan> Highlight(string text)
    {
        var result = CommandTokenizer.Tokenize(text);
        var tokens = result.Tokens;
        var spans = new List<HighlightSpan>();
        if (tokens.Count == 0)
        {
            return spans;
        }

        var cat = catalog();
        var words = tokens.Select(t => t.Text).ToList();
        var first = tokens[0];
        if (first.Text.StartsWith(':'))
        {
            spans.Add(new HighlightSpan(first.Start, first.End - first.Start, HighlightKind.Meta));
            return spans;
        }

        var spec = cat.Resolve(words);
        var nameWords = spec?.NameWordCount ?? 1;
        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            var length = t.End - t.Start;
            HighlightKind? kind = i < nameWords
                ? spec is null ? (IsExitWord(t.Text) ? HighlightKind.Meta : HighlightKind.UnknownCommand) : HighlightKind.Command
                : t.Quoted ? HighlightKind.QuotedText
                : spec is not null && spec.IsKeyPosition(i, tokens.Count) ? HighlightKind.Key
                : spec is not null && spec.Tokens.Contains(t.Text, StringComparer.OrdinalIgnoreCase) ? HighlightKind.Keyword
                : double.TryParse(t.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out _) ? HighlightKind.Number
                : null;
            if (kind is { } k)
            {
                spans.Add(new HighlightSpan(t.Start, length, k));
            }
        }

        return spans;
    }

    /// <summary>Signature help for the command at the start of the line, if known.</summary>
    public CommandSpec? CommandAt(string text)
    {
        var tokens = CommandTokenizer.Tokenize(text).Tokens;
        return tokens.Count == 0 ? null : catalog().Resolve(tokens.Select(t => t.Text).ToList());
    }

    private static readonly string[] KeyTypes = ["string", "hash", "list", "set", "zset", "stream", "ReJSON-RL", "TSDB-TYPE", "vectorset"];

    private static bool IsExitWord(string word) =>
        word.Equals("quit", StringComparison.OrdinalIgnoreCase) || word.Equals("exit", StringComparison.OrdinalIgnoreCase);

    private async Task<IEnumerable<CompletionCandidate>> KeysAsync(string prefix, CancellationToken ct)
    {
        if (keySource is null)
        {
            return [];
        }

        try
        {
            var keys = await keySource(prefix, ct).ConfigureAwait(false);
            return keys.Select(k => new CompletionCandidate(CommandTokenizer.Quote(k), k, null, CompletionKind.Key));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return [];
        }
    }

    private static CompletionCandidate Command(CommandSpec c, string word, bool lower)
    {
        var description = new StringBuilder(c.FullSyntax);
        if (c.Summary.Length > 0)
        {
            description.Append('\n').Append(c.Summary);
        }

        return new CompletionCandidate(lower ? word.ToLowerInvariant() : word, word, description.ToString(), CompletionKind.Command);
    }

    /// <summary>Completions follow the user's casing: typing <c>hge</c> completes to <c>hgetall</c>.</summary>
    internal static bool PrefersLowerCase(string prefix)
    {
        var letters = prefix.Where(char.IsLetter).ToArray();
        return letters.Length > 0 && letters.All(char.IsLower);
    }

    /// <summary>Escapes glob metacharacters so a typed prefix can be used in SCAN MATCH.</summary>
    public static string EscapeGlob(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (c is '*' or '?' or '[' or ']' or '\\')
            {
                sb.Append('\\');
            }

            sb.Append(c);
        }

        return sb.ToString();
    }
}
