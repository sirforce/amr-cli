using System.Globalization;
using Amr.Connection;
using StackExchange.Redis;

namespace Amr.Commands;

/// <summary>
/// Executes tokenized commands against a <see cref="RedisSession"/>. Responsibilities beyond a raw
/// passthrough: key-aware routing for clusters, client-side handling of SELECT and MULTI/EXEC on a
/// multiplexed connection, clear errors for unsupported commands, and the safety policy.
/// </summary>
public sealed class CommandRunner(RedisSession session, Func<string, bool> confirm)
{
    private static readonly RedisResult Ok = RedisResult.Create((RedisValue)"OK", ResultType.SimpleString);
    private static readonly RedisResult Queued = RedisResult.Create((RedisValue)"QUEUED", ResultType.SimpleString);

    private ITransaction? _transaction;
    private List<Task<RedisResult>>? _queued;
    private string? _transactionError;

    public bool ReadOnly { get; set; }

    public bool InTransaction => _transaction is not null;

    public static bool IsSubscription(string name) =>
        name.Equals("SUBSCRIBE", StringComparison.OrdinalIgnoreCase)
        || name.Equals("PSUBSCRIBE", StringComparison.OrdinalIgnoreCase)
        || name.Equals("SSUBSCRIBE", StringComparison.OrdinalIgnoreCase);

    public async Task<RedisResult> ExecuteAsync(IReadOnlyList<CommandToken> tokens, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfZero(tokens.Count);
        var words = tokens.Select(t => t.Text).ToArray();
        var name = words[0].ToUpperInvariant();
        if (name.StartsWith(':'))
        {
            throw new CommandErrorException($"ERR built-in command {words[0]} is only available in interactive mode");
        }

        session.ThrowIfIdentityChanged();
        var spec = session.Catalog.Resolve(words);
        EnforceSafety(words);

        switch (name)
        {
            case "SELECT":
                if (words.Length != 2 || !int.TryParse(words[1], NumberStyles.None, CultureInfo.InvariantCulture, out var db))
                {
                    throw new CommandErrorException("ERR value is not an integer or out of range");
                }

                session.ValidateDatabase(db);
                if (_transaction is not null)
                {
                    throw new CommandErrorException("ERR SELECT inside MULTI is not supported by amr; select the database before MULTI");
                }

                session.Select(db);
                return Ok;

            case "MULTI":
                if (_transaction is not null)
                {
                    throw new CommandErrorException("ERR MULTI calls can not be nested");
                }

                _transaction = session.Database.CreateTransaction();
                _queued = [];
                _transactionError = null;
                return Ok;

            case "EXEC":
                return await ExecTransactionAsync(ct).ConfigureAwait(false);

            case "DISCARD":
                if (_transaction is null)
                {
                    throw new CommandErrorException("ERR DISCARD without MULTI");
                }

                _transaction = null;
                _queued = null;
                _transactionError = null;
                return Ok;

            case "WATCH" or "UNWATCH":
                throw new CommandErrorException(
                    "ERR WATCH is not supported by amr because commands share a multiplexed connection; use a Lua script (EVAL) for optimistic locking");

            case "MONITOR":
                throw new CommandErrorException("ERR MONITOR is not supported by amr (and is disabled on Azure Managed Redis)");

            case "AUTH":
            case "HELLO" when words.Any(w => w.Equals("AUTH", StringComparison.OrdinalIgnoreCase)):
                throw new CommandErrorException("ERR authenticate with amr's connection options instead (--auth, --access-key, --credential)");

            case "QUIT" or "RESET":
                throw new CommandErrorException($"ERR {name} is not supported inside amr; use :quit to exit");
        }

        if (IsSubscription(name))
        {
            throw new InvalidOperationException("Subscriptions must be run through SubscriptionRunner.");
        }

        var args = BuildArguments(tokens, spec);
        if (_transaction is not null)
        {
            if (name is "MULTI" or "EXEC")
            {
                throw new CommandErrorException($"ERR {name} inside MULTI is not allowed");
            }

            // Like Redis, reject unknown commands and wrong arity at queue time and abort the transaction at EXEC.
            var queueError = spec is null ? $"ERR unknown command '{words[0]}'"
                : !ArityMatches(spec, tokens.Count) ? $"ERR wrong number of arguments for '{spec.Name.ToLowerInvariant()}' command"
                : null;
            if (queueError is not null)
            {
                _transactionError = queueError;
                throw new CommandErrorException(queueError);
            }

            _queued!.Add(_transaction.ExecuteAsync(tokens[0].Text, args));
            return Queued;
        }

        if (spec is not null && spec.Flags.Contains("blocking"))
        {
            // Blocking commands get their own connection so a timeout or Ctrl+C really abandons them
            // (closing the socket unblocks the server) instead of silently consuming data later.
            return await session.ExecuteBlockingAsync(tokens[0].Text, args, ct).ConfigureAwait(false);
        }

        if (session.IsCluster && spec is not null && spec.FirstKey == 0 && !spec.Flags.Contains("movablekeys"))
        {
            // Keyless commands (DBSIZE, SCAN, RANDOMKEY, ...) would otherwise go to a random shard on every call,
            // which breaks SCAN cursors. Pin them to one node; --all-shards covers every node.
            return await session.Primaries[0].ExecuteAsync(session.Db, tokens[0].Text, args).WaitAsync(ct).ConfigureAwait(false);
        }

        return await session.Database.ExecuteAsync(tokens[0].Text, args).WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Keyless commands whose result on a cluster covers only one shard (worth a hint to the user).</summary>
    public static bool IsPerShardCommand(string name) =>
        name.ToUpperInvariant() is "DBSIZE" or "KEYS" or "SCAN" or "RANDOMKEY" or "FLUSHDB" or "FLUSHALL" or "MEMORY STATS" or "INFO";

    private static bool ArityMatches(CommandSpec spec, int count) =>
        spec.Arity == 0 || (spec.Arity > 0 ? count == spec.Arity : count >= -spec.Arity);

    /// <summary>
    /// Runs a command on every primary node (each shard in OSS-cluster mode), e.g. <c>DBSIZE</c>,
    /// <c>INFO memory</c> or <c>SCAN</c>, returning each node's reply or error.
    /// </summary>
    public async Task<IReadOnlyList<ShardResult>> ExecuteOnAllShardsAsync(IReadOnlyList<CommandToken> tokens, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfZero(tokens.Count);
        var words = tokens.Select(t => t.Text).ToArray();
        var name = words[0].ToUpperInvariant();
        if (name is "SELECT" or "MULTI" or "EXEC" or "DISCARD" or "WATCH" or "UNWATCH" or "MONITOR" or "AUTH" or "HELLO" or "QUIT" or "RESET"
            || IsSubscription(name))
        {
            throw new CommandErrorException($"ERR {name} cannot be sent to all shards");
        }

        if (_transaction is not null)
        {
            throw new CommandErrorException("ERR all-shards commands cannot run inside MULTI");
        }

        session.ThrowIfIdentityChanged();
        EnforceSafety(words);

        // Arguments go as plain values: the command is deliberately sent to each node, not routed by key.
        var args = tokens.Skip(1).Select(t => (object)t.ToRedisValue()).ToList();
        var primaries = session.Primaries;
        var tasks = primaries.Select(async server =>
        {
            var endpoint = EndPointCollection.ToString(server.EndPoint);
            try
            {
                var result = await server.ExecuteAsync(session.Db, tokens[0].Text, args).WaitAsync(ct).ConfigureAwait(false);
                return new ShardResult(endpoint, result, null);
            }
            catch (RedisServerException ex)
            {
                return new ShardResult(endpoint, null, ex.Message);
            }
        });
        return [.. (await Task.WhenAll(tasks).ConfigureAwait(false)).OrderBy(r => r.Endpoint, StringComparer.Ordinal)];
    }

    private void EnforceSafety(string[] words)
    {
        // Safety decisions use amr's embedded metadata so a server cannot relax them; module commands the
        // embedded catalog does not know fall back to the server's description.
        var spec = CommandCatalog.Embedded.Resolve(words) ?? session.Catalog.Resolve(words);
        var decision = SafetyPolicy.Evaluate(words, spec, ReadOnly);
        if (decision.Verdict == SafetyVerdict.Block)
        {
            throw new AmrException(decision.Reason!, ExitCodes.Blocked);
        }

        if (decision.Verdict == SafetyVerdict.Confirm && !confirm(decision.Reason!))
        {
            throw new AmrException($"{words[0].ToUpperInvariant()} was not run.", ExitCodes.Blocked);
        }
    }

    /// <summary>
    /// Converts arguments to RedisValue, marking key positions as RedisKey so StackExchange.Redis
    /// routes the command to the shard that owns the key (OSS cluster policy).
    /// </summary>
    internal static List<object> BuildArguments(IReadOnlyList<CommandToken> tokens, CommandSpec? spec)
    {
        var args = new List<object>(tokens.Count - 1);
        for (var i = 1; i < tokens.Count; i++)
        {
            args.Add(spec is not null && spec.IsKeyPosition(i, tokens.Count)
                ? tokens[i].ToRedisKey()
                : tokens[i].ToRedisValue());
        }

        return args;
    }

    private async Task<RedisResult> ExecTransactionAsync(CancellationToken ct)
    {
        if (_transaction is null)
        {
            throw new CommandErrorException("ERR EXEC without MULTI");
        }

        var transaction = _transaction;
        var queued = _queued!;
        var queueError = _transactionError;
        _transaction = null;
        _queued = null;
        _transactionError = null;
        if (queueError is not null)
        {
            throw new CommandErrorException("EXECABORT Transaction discarded because of previous errors.");
        }

        var committed = await transaction.ExecuteAsync().WaitAsync(ct).ConfigureAwait(false);
        if (!committed)
        {
            return RedisResult.Create(RedisValue.Null);
        }

        var results = new RedisResult[queued.Count];
        for (var i = 0; i < queued.Count; i++)
        {
            try
            {
                results[i] = await queued[i].ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is RedisServerException or CommandErrorException)
            {
                results[i] = RedisResult.Create((RedisValue)ex.Message, ResultType.Error);
            }
        }

        return RedisResult.Create(results);
    }
}

/// <summary>An error reply produced by amr itself (formatted like a Redis error).</summary>
public sealed class CommandErrorException(string message) : Exception(message);

/// <summary>One node's reply to an all-shards command.</summary>
public sealed record ShardResult(string Endpoint, RedisResult? Result, string? Error);
