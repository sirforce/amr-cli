using System.Globalization;
using System.Text.Json;
using Amr.Commands;
using Amr.Config;
using Amr.Connection;
using Amr.Output;
using Spectre.Console;
using Spectre.Console.Rendering;
using StackExchange.Redis;

namespace Amr.Repl;

/// <summary>Type-aware viewer for a single key (the <c>:inspect</c> command).</summary>
public static class KeyInspector
{
    private const int MaxItems = 100;

    public static async Task InspectAsync(RedisSession session, IAnsiConsole console, CommandToken keyToken, CancellationToken ct)
    {
        var db = session.Database;
        var key = keyToken.ToRedisKey();
        var type = (await db.ExecuteAsync("TYPE", key).WaitAsync(ct)).ToString();
        if (type == "none")
        {
            console.MarkupLine("[grey](key does not exist)[/]");
            return;
        }

        var ttl = await db.KeyTimeToLiveAsync(key).WaitAsync(ct);
        var memory = await TryAsync(() => db.ExecuteAsync("MEMORY", "USAGE", key));
        var encoding = await TryAsync(() => db.ExecuteAsync("OBJECT", "ENCODING", key));
        var size = await SizeAsync(db, key, type);

        var facts = new Grid().AddColumn(new GridColumn().NoWrap()).AddColumn();
        facts.AddRow(new Markup("[grey]key[/]"), T(keyToken.Text, new Style(Color.Green)));
        facts.AddRow(new Markup("[grey]type[/]"), T(type + (encoding is null ? "" : $" ({encoding})")));
        if (size is not null)
        {
            facts.AddRow(new Markup("[grey]size[/]"), T(size));
        }

        facts.AddRow(new Markup("[grey]ttl[/]"), T(ttl is { } t ? FormatTtl(t) : "no expiry"));
        if (memory is not null && long.TryParse(memory, NumberStyles.None, CultureInfo.InvariantCulture, out var bytes))
        {
            facts.AddRow(new Markup("[grey]memory[/]"), T(FormatBytes(bytes)));
        }

        console.Write(facts);
        console.WriteLine();

        IRenderable? body = type switch
        {
            "string" => StringBody(await db.StringGetAsync(key).WaitAsync(ct)),
            "hash" => await HashBody(db, key),
            "list" => ListBody(await db.ListRangeAsync(key, 0, MaxItems - 1).WaitAsync(ct)),
            "set" => await SetBody(db, key),
            "zset" => ZSetBody(await db.SortedSetRangeByRankWithScoresAsync(key, 0, MaxItems - 1).WaitAsync(ct)),
            "stream" => StreamBody(await db.StreamRangeAsync(key, count: 20).WaitAsync(ct)),
            "ReJSON-RL" => JsonBody((await db.ExecuteAsync("JSON.GET", key).WaitAsync(ct)).ToString()),
            "TSDB-TYPE" => Generic(await db.ExecuteAsync("TS.INFO", key).WaitAsync(ct)),
            "vectorset" => Generic(await db.ExecuteAsync("VINFO", key).WaitAsync(ct)),
            "MBbloom--" => Generic(await db.ExecuteAsync("BF.INFO", key).WaitAsync(ct)),
            _ => null,
        };

        if (body is not null)
        {
            console.Write(body);
        }
    }

    private static async Task<string?> SizeAsync(IDatabase db, RedisKey key, string type)
    {
        var (cmd, unit) = type switch
        {
            "string" => ("STRLEN", "bytes"),
            "hash" => ("HLEN", "fields"),
            "list" => ("LLEN", "items"),
            "set" => ("SCARD", "members"),
            "zset" => ("ZCARD", "members"),
            "stream" => ("XLEN", "entries"),
            "vectorset" => ("VCARD", "elements"),
            _ => ((string?)null, ""),
        };
        if (cmd is null)
        {
            return null;
        }

        var value = await TryAsync(() => db.ExecuteAsync(cmd, key));
        return value is null ? null : $"{value} {unit}";
    }

    private static Panel StringBody(RedisValue value)
    {
        var text = value.ToString();
        var trimmed = text.TrimStart();
        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            var json = JsonBody(text);
            if (json is not null)
            {
                return json;
            }
        }

        return new Panel(T(text)).Header("value").Border(BoxBorder.Rounded).Expand();
    }

    private static Panel? JsonBody(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var pretty = JsonSerializer.Serialize(doc.RootElement, InspectorJsonContext.Default.JsonElement);
            return new Panel(T(pretty)).Header("value (JSON)").Border(BoxBorder.Rounded).Expand();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<IRenderable> HashBody(IDatabase db, RedisKey key)
    {
        var table = new Table().Border(TableBorder.Rounded).AddColumn("field").AddColumn("value");
        var count = 0;
        await foreach (var entry in db.HashScanAsync(key, pageSize: MaxItems))
        {
            table.AddRow(T(entry.Name.ToString(), new Style(Color.Yellow)), T(entry.Value.ToString()));
            if (++count >= MaxItems)
            {
                table.Caption($"first {MaxItems} fields");
                break;
            }
        }

        return table;
    }

    private static Table ListBody(RedisValue[] items)
    {
        var table = new Table().Border(TableBorder.Rounded).AddColumn(new TableColumn("index").RightAligned()).AddColumn("value");
        for (var i = 0; i < items.Length; i++)
        {
            table.AddRow(T(i.ToString(CultureInfo.InvariantCulture), new Style(Color.Grey)), T(items[i].ToString()));
        }

        if (items.Length == MaxItems)
        {
            table.Caption($"first {MaxItems} items");
        }

        return table;
    }

    private static async Task<IRenderable> SetBody(IDatabase db, RedisKey key)
    {
        var table = new Table().Border(TableBorder.Rounded).AddColumn("member");
        var count = 0;
        await foreach (var member in db.SetScanAsync(key, pageSize: MaxItems))
        {
            table.AddRow(T(member.ToString()));
            if (++count >= MaxItems)
            {
                table.Caption($"first {MaxItems} members");
                break;
            }
        }

        return table;
    }

    private static Table ZSetBody(SortedSetEntry[] entries)
    {
        var table = new Table().Border(TableBorder.Rounded).AddColumn(new TableColumn("rank").RightAligned())
            .AddColumn("member").AddColumn(new TableColumn("score").RightAligned());
        for (var i = 0; i < entries.Length; i++)
        {
            table.AddRow(
                T(i.ToString(CultureInfo.InvariantCulture), new Style(Color.Grey)),
                T(entries[i].Element.ToString()),
                T(entries[i].Score.ToString("R", CultureInfo.InvariantCulture), new Style(Color.Fuchsia)));
        }

        if (entries.Length == MaxItems)
        {
            table.Caption($"first {MaxItems} members");
        }

        return table;
    }

    private static Table StreamBody(StreamEntry[] entries)
    {
        var table = new Table().Border(TableBorder.Rounded).AddColumn("id").AddColumn("fields");
        foreach (var e in entries)
        {
            table.AddRow(
                T(e.Id.ToString(), new Style(Color.Grey)),
                T(string.Join("\n", e.Values.Select(v => $"{v.Name} = {v.Value}"))));
        }

        if (entries.Length == 20)
        {
            table.Caption("first 20 entries");
        }

        return table;
    }

    private static Text Generic(RedisResult result) => new(new ResultFormatter(OutputFormat.Text, color: false).Render(result));

    /// <summary>Text from Redis, with terminal control characters neutralized.</summary>
    private static Text T(string text, Style? style = null) => new(Sanitize.ForTerminal(text), style ?? Style.Plain);

    private static async Task<string?> TryAsync(Func<Task<RedisResult>> action)
    {
        try
        {
            var r = await action();
            return r.IsNull ? null : r.ToString();
        }
        catch (RedisException)
        {
            return null;
        }
    }

    internal static string FormatTtl(TimeSpan t) =>
        t.TotalDays >= 1 ? $"{(int)t.TotalDays}d {t.Hours}h {t.Minutes}m"
        : t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes}m {t.Seconds}s"
        : t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes}m {t.Seconds}s"
        : $"{t.TotalSeconds:0.###}s";

    internal static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KiB",
        _ => $"{bytes / (1024.0 * 1024):0.#} MiB",
    };
}

[System.Text.Json.Serialization.JsonSourceGenerationOptions(WriteIndented = true)]
[System.Text.Json.Serialization.JsonSerializable(typeof(JsonElement))]
internal sealed partial class InspectorJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
