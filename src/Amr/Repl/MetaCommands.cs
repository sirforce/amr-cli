namespace Amr.Repl;

/// <summary>A built-in amr command (prefixed with ':' so it never collides with a Redis command).</summary>
public sealed record MetaCommand(string Name, string Syntax, string Description, IReadOnlyList<string>? Values = null);

public static class MetaCommands
{
    public static readonly IReadOnlyList<MetaCommand> All =
    [
        new(":help", "[command]", "Show help for amr, or the syntax and summary of a Redis command"),
        new(":keys", "[pattern] [type] [limit]", "List keys matching a pattern across all shards using SCAN (safe for production)"),
        new(":inspect", "<key>", "Show a key's type, TTL, size and contents, formatted by type"),
        new(":dbsize", "", "Count keys across all shards"),
        new(":all", "<command> [args...]", "Run a Redis command on every primary node (each shard) and show each reply"),
        new(":info", "", "Show connection, identity and server details"),
        new(":output", "<auto|text|raw|json>", "Change the result format", ["auto", "text", "raw", "json"]),
        new(":readonly", "[on|off]", "Block commands that can modify data", ["on", "off"]),
        new(":timing", "[on|off]", "Show how long each command takes", ["on", "off"]),
        new(":history", "[count]", "Show recent commands"),
        new(":refresh", "", "Reload command documentation from the server"),
        new(":clear", "", "Clear the screen"),
        new(":quit", "", "Exit amr (also :exit, quit, exit, Ctrl+D)"),
    ];

    public static MetaCommand? Find(string name) =>
        name.Equals(":exit", StringComparison.OrdinalIgnoreCase) ? All[^1]
        : All.FirstOrDefault(m => m.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
}
