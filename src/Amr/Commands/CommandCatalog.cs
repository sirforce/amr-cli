using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using StackExchange.Redis;

namespace Amr.Commands;

/// <summary>Documentation and metadata for one Redis command (or subcommand such as <c>CONFIG GET</c>).</summary>
public sealed record CommandSpec
{
    /// <summary>Upper-case name. Subcommands use a space, e.g. <c>CLIENT LIST</c>.</summary>
    public required string Name { get; init; }

    public string Summary { get; init; } = "";
    public string Group { get; init; } = "";
    public string? Since { get; init; }

    /// <summary>Argument syntax after the name, e.g. <c>key value [NX | XX]</c>.</summary>
    public string Syntax { get; init; } = "";

    /// <summary>Redis arity: positive means exact argument count (including the name), negative means minimum.</summary>
    public int Arity { get; init; }

    public IReadOnlyList<string> Flags { get; init; } = [];
    public int FirstKey { get; init; }
    public int LastKey { get; init; }
    public int Step { get; init; }

    /// <summary>Literal keyword tokens accepted by the command (e.g. <c>EX</c>, <c>NX</c>), for completion.</summary>
    public IReadOnlyList<string> Tokens { get; init; } = [];

    /// <summary>True for container commands like <c>CONFIG</c> whose real commands are subcommands.</summary>
    public bool IsContainer { get; init; }

    [JsonIgnore] public bool IsWrite => Flags.Contains("write");

    [JsonIgnore] public string FullSyntax => Syntax.Length == 0 ? Name : $"{Name} {Syntax}";

    [JsonIgnore] public int NameWordCount => Name.Count(c => c == ' ') + 1;

    /// <summary>Whether the argument at absolute position <paramref name="index"/> (name = 0) is a key.</summary>
    public bool IsKeyPosition(int index, int totalArgs)
    {
        if (FirstKey <= 0 || index < FirstKey)
        {
            return false;
        }

        var last = LastKey < 0 ? totalArgs + LastKey : LastKey;
        if (LastKey < 0 && index >= totalArgs)
        {
            last = index; // still typing: treat open-ended key lists as continuing
        }

        return index <= last && (Step <= 1 || (index - FirstKey) % Step == 0);
    }
}

internal sealed class CatalogFile
{
    public string Source { get; set; } = "";
    public List<CommandSpec> Commands { get; set; } = [];
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault)]
[JsonSerializable(typeof(CatalogFile))]
internal sealed partial class CatalogJsonContext : JsonSerializerContext;

/// <summary>
/// The set of known Redis commands. A catalog generated from Redis 8 (including the JSON, Search,
/// Bloom and TimeSeries modules available on Azure Managed Redis) is embedded for offline help and
/// completion; after connecting, amr refreshes it from the server's own <c>COMMAND DOCS</c>.
/// </summary>
public sealed class CommandCatalog
{
    private static readonly Lazy<CommandCatalog> EmbeddedCatalog = new(LoadEmbedded);
    private readonly Dictionary<string, CommandSpec> _byName;

    public CommandCatalog(IEnumerable<CommandSpec> commands, string source)
    {
        _byName = new Dictionary<string, CommandSpec>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in commands)
        {
            _byName[c.Name] = c;
        }

        Source = source;
        TopLevel = _byName.Values.Where(c => !c.Name.Contains(' ')).OrderBy(c => c.Name, StringComparer.Ordinal).ToArray();
    }

    public static CommandCatalog Embedded => EmbeddedCatalog.Value;

    public string Source { get; }

    public IReadOnlyList<CommandSpec> TopLevel { get; }

    public IEnumerable<CommandSpec> All => _byName.Values;

    public int Count => _byName.Count;

    public CommandSpec? Find(string name) => _byName.GetValueOrDefault(name);

    public IEnumerable<CommandSpec> SubcommandsOf(string container) =>
        _byName.Values
            .Where(c => c.Name.Length > container.Length + 1
                        && c.Name.StartsWith(container, StringComparison.OrdinalIgnoreCase)
                        && c.Name[container.Length] == ' ')
            .OrderBy(c => c.Name, StringComparer.Ordinal);

    /// <summary>Finds the most specific spec for a command line (e.g. <c>CONFIG GET</c> rather than <c>CONFIG</c>).</summary>
    public CommandSpec? Resolve(IReadOnlyList<string> words)
    {
        if (words.Count == 0)
        {
            return null;
        }

        var top = Find(words[0]);
        if (words.Count > 1 && (top is null || top.IsContainer))
        {
            var sub = Find($"{words[0]} {words[1]}");
            if (sub is not null)
            {
                return sub;
            }
        }

        return top;
    }

    /// <summary>Returns a catalog with entries from <paramref name="primary"/> overriding this one.</summary>
    public CommandCatalog MergedWith(CommandCatalog primary)
    {
        var merged = new Dictionary<string, CommandSpec>(_byName, StringComparer.OrdinalIgnoreCase);
        foreach (var c in primary.All)
        {
            merged[c.Name] = c;
        }

        return new CommandCatalog(merged.Values, primary.Source);
    }

    public string ToJson() => JsonSerializer.Serialize(
        new CatalogFile { Source = Source, Commands = [.. _byName.Values.OrderBy(c => c.Name, StringComparer.Ordinal)] },
        CatalogJsonContext.Default.CatalogFile);

    private static CommandCatalog LoadEmbedded()
    {
        using var stream = typeof(CommandCatalog).Assembly.GetManifestResourceStream("Amr.commands.json");
        if (stream is null)
        {
            return new CommandCatalog([], "none");
        }

        var file = JsonSerializer.Deserialize(stream, CatalogJsonContext.Default.CatalogFile)!;
        return new CommandCatalog(file.Commands, file.Source);
    }

    /// <summary>Builds a catalog from a live server using <c>COMMAND</c> and <c>COMMAND DOCS</c>.</summary>
    public static async Task<CommandCatalog> LoadFromServerAsync(IDatabaseAsync db, string source)
    {
        var info = await db.ExecuteAsync("COMMAND").ConfigureAwait(false);
        var docs = await db.ExecuteAsync("COMMAND", "DOCS").ConfigureAwait(false);

        var docMap = Resp.Map(docs);
        var specs = new List<CommandSpec>();
        foreach (var entry in Resp.Array(info))
        {
            AddFromInfo(entry, docMap, specs);
        }

        return new CommandCatalog(specs, source);
    }

    private static void AddFromInfo(RedisResult entry, IReadOnlyDictionary<string, RedisResult> docMap, List<CommandSpec> specs)
    {
        var e = Resp.Array(entry);
        if (e.Count < 6)
        {
            return;
        }

        var rawName = e[0].ToString().ToLowerInvariant();
        var subcommands = e.Count > 9 ? Resp.Array(e[9]) : [];

        IReadOnlyDictionary<string, RedisResult> doc = new Dictionary<string, RedisResult>();
        if (rawName.Contains('|'))
        {
            var parent = rawName[..rawName.IndexOf('|', StringComparison.Ordinal)];
            if (docMap.TryGetValue(parent, out var parentDoc)
                && Resp.Map(parentDoc).TryGetValue("subcommands", out var subs)
                && Resp.Map(subs).TryGetValue(rawName, out var subDoc))
            {
                doc = Resp.Map(subDoc);
            }
        }
        else if (docMap.TryGetValue(rawName, out var d))
        {
            doc = Resp.Map(d);
        }

        var args = doc.TryGetValue("arguments", out var a) ? Resp.Array(a) : [];
        var tokens = new SortedSet<string>(StringComparer.Ordinal);
        CollectTokens(args, tokens);

        specs.Add(new CommandSpec
        {
            Name = rawName.Replace('|', ' ').ToUpperInvariant(),
            Arity = (int)e[1],
            Flags = [.. Resp.Array(e[2]).Select(f => f.ToString())],
            FirstKey = (int)e[3],
            LastKey = (int)e[4],
            Step = (int)e[5],
            Summary = doc.TryGetValue("summary", out var s) ? s.ToString() : "",
            Group = doc.TryGetValue("group", out var g) ? g.ToString() : "",
            Since = doc.TryGetValue("since", out var v) ? v.ToString() : null,
            Syntax = FormatArguments(args),
            Tokens = [.. tokens],
            IsContainer = subcommands.Count > 0,
        });

        foreach (var sub in subcommands)
        {
            AddFromInfo(sub, docMap, specs);
        }
    }

    private static void CollectTokens(IReadOnlyList<RedisResult> args, ISet<string> tokens)
    {
        foreach (var arg in args)
        {
            var m = Resp.Map(arg);
            if (m.TryGetValue("token", out var t) && !t.IsNull)
            {
                tokens.Add(t.ToString().ToUpperInvariant());
            }

            if (m.TryGetValue("arguments", out var nested))
            {
                CollectTokens(Resp.Array(nested), tokens);
            }
        }
    }

    /// <summary>Renders <c>COMMAND DOCS</c> arguments in the notation used on redis.io.</summary>
    internal static string FormatArguments(IReadOnlyList<RedisResult> args) =>
        string.Join(" ", args.Select(FormatArgument));

    private static string FormatArgument(RedisResult arg)
    {
        var m = Resp.Map(arg);
        var type = m.TryGetValue("type", out var t) ? t.ToString() : "string";
        var name = m.TryGetValue("display_text", out var dt) ? dt.ToString()
            : m.TryGetValue("name", out var n) ? n.ToString() : "arg";
        var token = m.TryGetValue("token", out var tk) && !tk.IsNull ? tk.ToString().ToUpperInvariant() : null;
        var flags = m.TryGetValue("flags", out var f) ? Resp.Array(f).Select(x => x.ToString()).ToHashSet() : [];
        var children = m.TryGetValue("arguments", out var c) ? Resp.Array(c) : [];

        var optional = flags.Contains("optional");
        var multiple = flags.Contains("multiple");
        var multipleToken = flags.Contains("multiple_token");

        string body = type switch
        {
            "pure-token" => token ?? name.ToUpperInvariant(),
            "oneof" => string.Join(" | ", children.Select(FormatArgument)),
            "block" => string.Join(" ", children.Select(FormatArgument)),
            _ => name,
        };

        if (type == "oneof" && !optional)
        {
            body = $"<{body}>";
        }

        var withToken = token is not null && type != "pure-token" ? $"{token} {body}" : body;

        if (multiple)
        {
            var repeated = multipleToken || token is null ? withToken : body;
            withToken = $"{withToken} [{repeated} ...]";
        }

        return optional ? $"[{withToken}]" : withToken;
    }
}

/// <summary>Helpers for walking RESP2/RESP3 replies generically.</summary>
internal static class Resp
{
    public static IReadOnlyList<RedisResult> Array(RedisResult result) =>
        result.IsNull || result.Length < 0 ? [] : (RedisResult[])result!;

    /// <summary>Interprets a RESP3 map or a RESP2 flat key/value array as a dictionary.</summary>
    public static IReadOnlyDictionary<string, RedisResult> Map(RedisResult result)
    {
        var items = Array(result);
        var map = new Dictionary<string, RedisResult>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i + 1 < items.Count; i += 2)
        {
            map[items[i].ToString()] = items[i + 1];
        }

        return map;
    }

    public static string Describe(RedisResult result)
    {
        var sb = new StringBuilder();
        Describe(result, sb);
        return sb.ToString();
    }

    private static void Describe(RedisResult r, StringBuilder sb)
    {
        if (r.Length >= 0 && r.Resp3Type is ResultType.Array or ResultType.Map or ResultType.Set or ResultType.Push)
        {
            sb.Append('[').AppendJoin(", ", Array(r).Select(Describe)).Append(']');
        }
        else
        {
            sb.Append(r.IsNull ? "nil" : r.ToString());
        }
    }
}
