namespace Amr.Commands;

/// <summary>Outcome of checking a command against the safety policy.</summary>
public enum SafetyVerdict
{
    Allow,

    /// <summary>Allowed only after the user confirms (or <c>--yes</c> is given).</summary>
    Confirm,

    /// <summary>Refused (read-only mode).</summary>
    Block,
}

public sealed record SafetyDecision(SafetyVerdict Verdict, string? Reason = null)
{
    public static readonly SafetyDecision Allowed = new(SafetyVerdict.Allow);
}

/// <summary>
/// Guards against accidents on shared or production caches.
/// <list type="bullet">
/// <item>Destructive, replication, cluster-topology and other administrative commands require confirmation.</item>
/// <item>Read-only mode is an allow-list: only commands Redis flags <c>readonly</c>, plus a small set of
/// side-effect-free server and connection commands, may run. Scripts must use <c>EVAL_RO</c> / <c>FCALL_RO</c>.</item>
/// </list>
/// Callers should pass the embedded catalog's entry (see <see cref="CommandCatalog.Embedded"/>) so that a server
/// cannot weaken these decisions by reporting different flags.
/// </summary>
public static class SafetyPolicy
{
    private static readonly Dictionary<string, string> Dangerous = new(StringComparer.OrdinalIgnoreCase)
    {
        ["FLUSHALL"] = "deletes every key in every database",
        ["FLUSHDB"] = "deletes every key in the current database",
        ["KEYS"] = "blocks the server while it walks the entire keyspace; prefer SCAN or :keys",
        ["SHUTDOWN"] = "stops the server",
        ["DEBUG"] = "can crash or stall the server",
        ["SWAPDB"] = "swaps entire databases",
        ["MIGRATE"] = "moves keys to another server",
        ["REPLICAOF"] = "turns the server into a replica, replacing its whole dataset",
        ["SLAVEOF"] = "turns the server into a replica, replacing its whole dataset",
        ["FAILOVER"] = "fails the primary over to a replica",
        ["SAVE"] = "blocks the server while it writes a snapshot",
        ["BGSAVE"] = "forks the server to write a snapshot",
        ["BGREWRITEAOF"] = "forks the server to rewrite the append-only file",
        ["CONFIG SET"] = "changes live server configuration",
        ["CONFIG RESETSTAT"] = "resets server statistics",
        ["CONFIG REWRITE"] = "rewrites the server configuration file",
        ["SCRIPT FLUSH"] = "removes all cached Lua scripts",
        ["SCRIPT KILL"] = "kills the running Lua script",
        ["FUNCTION FLUSH"] = "deletes all functions",
        ["FUNCTION DELETE"] = "deletes a function library",
        ["FUNCTION RESTORE"] = "replaces function libraries",
        ["FUNCTION KILL"] = "kills the running function",
        ["CLIENT KILL"] = "disconnects clients",
        ["CLIENT PAUSE"] = "pauses all clients",
        ["CLUSTER RESET"] = "resets cluster state",
        ["CLUSTER FLUSHSLOTS"] = "removes all slot assignments",
        ["CLUSTER FAILOVER"] = "fails a shard over to its replica",
        ["CLUSTER FORGET"] = "removes a node from the cluster",
        ["CLUSTER MEET"] = "joins another node to the cluster",
        ["CLUSTER SETSLOT"] = "changes slot ownership",
        ["CLUSTER DELSLOTS"] = "removes slot assignments",
        ["CLUSTER DELSLOTSRANGE"] = "removes slot assignments",
        ["CLUSTER REPLICATE"] = "makes this node a replica",
        ["ACL DELUSER"] = "deletes ACL users",
        ["ACL SETUSER"] = "changes ACL users",
        ["ACL LOAD"] = "replaces all ACL users from the ACL file",
        ["MODULE LOAD"] = "loads native code into the server",
        ["MODULE LOADEX"] = "loads native code into the server",
        ["MODULE UNLOAD"] = "unloads a module",
        ["MEMORY PURGE"] = "asks the allocator to release memory",
        ["FT.DROPINDEX"] = "deletes a search index",
        ["FT.DROP"] = "deletes a search index",
    };

    /// <summary>Commands without Redis' <c>readonly</c> flag that are still safe in read-only mode.</summary>
    private static readonly HashSet<string> SafeInReadOnly = new(StringComparer.OrdinalIgnoreCase)
    {
        "PING", "ECHO", "TIME", "INFO", "ROLE", "LASTSAVE", "HELLO", "SELECT", "QUIT", "RESET", "ASKING",
        "READONLY", "READWRITE", "MULTI", "EXEC", "DISCARD", "WATCH", "UNWATCH",
        "SUBSCRIBE", "PSUBSCRIBE", "SSUBSCRIBE", "UNSUBSCRIBE", "PUNSUBSCRIBE", "SUNSUBSCRIBE",
        "PUBSUB CHANNELS", "PUBSUB NUMPAT", "PUBSUB NUMSUB", "PUBSUB SHARDCHANNELS", "PUBSUB SHARDNUMSUB",
        "ACL CAT", "ACL WHOAMI", "ACL USERS", "ACL LIST", "ACL GETUSER", "ACL DRYRUN", "ACL GENPASS",
        "CLIENT GETNAME", "CLIENT GETREDIR", "CLIENT ID", "CLIENT INFO", "CLIENT LIST", "CLIENT TRACKINGINFO",
        "CLIENT SETNAME", "CLIENT SETINFO",
        "CLUSTER COUNTKEYSINSLOT", "CLUSTER GETKEYSINSLOT", "CLUSTER INFO", "CLUSTER KEYSLOT", "CLUSTER LINKS",
        "CLUSTER MYID", "CLUSTER MYSHARDID", "CLUSTER NODES", "CLUSTER REPLICAS", "CLUSTER SLAVES", "CLUSTER SHARDS",
        "CLUSTER SLOT-STATS", "CLUSTER SLOTS", "CLUSTER COUNT-FAILURE-REPORTS",
        "COMMAND", "COMMAND COUNT", "COMMAND DOCS", "COMMAND GETKEYS", "COMMAND GETKEYSANDFLAGS", "COMMAND INFO", "COMMAND LIST",
        "CONFIG GET",
        "FUNCTION DUMP", "FUNCTION LIST", "FUNCTION STATS", "SCRIPT EXISTS",
        "LATENCY DOCTOR", "LATENCY GRAPH", "LATENCY HISTOGRAM", "LATENCY HISTORY", "LATENCY LATEST",
        "MEMORY DOCTOR", "MEMORY MALLOC-STATS", "MEMORY STATS", "MODULE LIST",
        "SLOWLOG GET", "SLOWLOG LEN", "HOTKEYS GET",
    };

    public static bool IsDangerous(string commandName) => Dangerous.ContainsKey(commandName);

    /// <param name="words">The command words (at least the first two, for subcommands).</param>
    /// <param name="spec">Catalog entry, if the command is known. Prefer the embedded catalog's entry.</param>
    /// <param name="readOnly">Whether read-only mode is active.</param>
    public static SafetyDecision Evaluate(IReadOnlyList<string> words, CommandSpec? spec, bool readOnly)
    {
        if (words.Count == 0)
        {
            return SafetyDecision.Allowed;
        }

        var name = spec?.Name ?? words[0].ToUpperInvariant();
        var twoWord = words.Count > 1 ? $"{words[0]} {words[1]}".ToUpperInvariant() : null;
        var dangerKey = Dangerous.ContainsKey(name) ? name.ToUpperInvariant()
            : twoWord is not null && Dangerous.ContainsKey(twoWord) ? twoWord
            : null;
        var isHelp = name.EndsWith(" HELP", StringComparison.OrdinalIgnoreCase);

        if (readOnly)
        {
            if (spec is null)
            {
                return new SafetyDecision(SafetyVerdict.Block,
                    $"{words[0].ToUpperInvariant()} is not a known command, so read-only mode cannot verify it is safe.");
            }

            if (!spec.Flags.Contains("readonly") && !SafeInReadOnly.Contains(spec.Name) && !isHelp)
            {
                var hint = spec.Name switch
                {
                    "EVAL" or "EVALSHA" => " Use EVAL_RO or EVALSHA_RO for read-only scripts.",
                    "FCALL" => " Use FCALL_RO for read-only functions.",
                    _ => "",
                };
                return new SafetyDecision(SafetyVerdict.Block, $"{spec.Name} can change data or the server and read-only mode is on.{hint}");
            }
        }

        if (dangerKey is not null)
        {
            return new SafetyDecision(SafetyVerdict.Confirm, $"{dangerKey} {Dangerous[dangerKey]}.");
        }

        if (spec is not null && spec.Flags.Contains("admin") && !SafeInReadOnly.Contains(spec.Name) && !isHelp)
        {
            return new SafetyDecision(SafetyVerdict.Confirm, $"{spec.Name} is an administrative command that changes server state.");
        }

        return SafetyDecision.Allowed;
    }

    /// <summary>Commands whose arguments include secrets and must never be written to history.</summary>
    public static bool ContainsSecret(IReadOnlyList<string> words)
    {
        // ":all ACL SETUSER ..." and similar built-in prefixes wrap a real command.
        var w = words.SkipWhile(x => x.StartsWith(':')).ToList();
        if (w.Count == 0)
        {
            return false;
        }

        bool Has(string token) => w.Any(x => x.Equals(token, StringComparison.OrdinalIgnoreCase));
        bool Mentions(params string[] fragments) =>
            w.Skip(1).Any(x => fragments.Any(f => x.Contains(f, StringComparison.OrdinalIgnoreCase)));

        return w[0].ToUpperInvariant() switch
        {
            "AUTH" => true,
            "HELLO" => Has("AUTH"),
            "MIGRATE" => Has("AUTH") || Has("AUTH2"),
            "ACL" => w.Count > 1 && (w[1].Equals("SETUSER", StringComparison.OrdinalIgnoreCase) || Mentions(">", "#")),
            "CONFIG" => Mentions("pass", "auth", "secret"),
            "SENTINEL" => Mentions("pass", "auth"),
            "EVAL" or "EVALSHA" or "EVAL_RO" or "EVALSHA_RO" or "FCALL" or "FCALL_RO" or "FUNCTION" =>
                Mentions("auth", "setuser", "pass", "secret"),
            _ => false,
        };
    }
}
