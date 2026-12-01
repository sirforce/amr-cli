using System.Diagnostics;
using System.Text.Json;
using Amr.Commands;
using Amr.Config;
using Amr.Connection;
using Amr.Output;
using StackExchange.Redis;

namespace Amr.Cli;

/// <summary>
/// Runs commands and writes their results; shared by interactive mode and one-shot / scripted mode.
/// Tracks the worst exit code so scripts can detect failures.
/// </summary>
public sealed class CommandHost
{
    private readonly Ui _ui;
    private readonly bool _interactive;
    private ResultFormatter _formatter;

    public CommandHost(RedisSession session, Ui ui, OutputFormat format, bool readOnly, bool assumeYes, bool interactive)
    {
        Session = session;
        _ui = ui;
        _interactive = interactive;
        AssumeYes = assumeYes;
        Runner = new CommandRunner(session, ConfirmDangerous) { ReadOnly = readOnly };
        _formatter = new ResultFormatter(ResolveFormat(format), ui.StdoutColor);
    }

    public RedisSession Session { get; }

    public CommandRunner Runner { get; }

    public bool AssumeYes { get; }

    public bool ShowTiming { get; set; }

    /// <summary>Send every command to all primary nodes instead of routing it (--all-shards).</summary>
    public bool AllShards { get; set; }

    public int ExitCode { get; private set; } = ExitCodes.Success;

    public OutputFormat Format
    {
        get => _formatter.Format;
        set => _formatter = new ResultFormatter(ResolveFormat(value), _ui.StdoutColor);
    }

    /// <summary>Resolves <see cref="OutputFormat.Auto"/>: text on a terminal, raw when piped (like redis-cli).</summary>
    public static OutputFormat ResolveFormat(OutputFormat format) =>
        format != OutputFormat.Auto ? format : Console.IsOutputRedirected ? OutputFormat.Raw : OutputFormat.Text;

    /// <summary>Runs one command. Returns false if it failed (the failure has already been reported).</summary>
    public async Task<bool> RunAsync(IReadOnlyList<CommandToken> tokens, CancellationToken ct)
    {
        if (tokens.Count == 0)
        {
            return true;
        }

        var stopwatch = Stopwatch.StartNew();
        try
        {
            if (CommandRunner.IsSubscription(tokens[0].Text))
            {
                await SubscribeAsync(tokens, ct).ConfigureAwait(false);
                return true;
            }

            if (AllShards)
            {
                if (Session.Primaries.Count == 1 && Connection.HostNames.IsAzure(Session.Settings.Host) && !_shardNoteShown)
                {
                    _shardNoteShown = true;
                    _ui.Status("This cache exposes a single endpoint (Enterprise clustering policy or non-clustered), so results are already aggregated across shards.");
                }

                var shardResults = await Runner.ExecuteOnAllShardsAsync(tokens, ct).ConfigureAwait(false);
                WriteShardResults(shardResults);
                if (ShowTiming)
                {
                    _ui.Status($"({stopwatch.Elapsed.TotalMilliseconds:0.##} ms)");
                }

                return shardResults.All(r => r.Error is null);
            }

            var words = tokens.Select(t => t.Text).ToList();
            if (Session.IsCluster && CommandRunner.IsPerShardCommand(words[0]) && _perShardHints.Add(words[0].ToUpperInvariant()))
            {
                _ui.Warn($"{words[0].ToUpperInvariant()} on a cluster only covers one shard. Use --all-shards (or :all / :keys / :dbsize interactively) for every shard.");
            }

            var result = await Runner.ExecuteAsync(tokens, ct).ConfigureAwait(false);
            WriteResult(result, words);
            if (ShowTiming)
            {
                _ui.Status($"({stopwatch.Elapsed.TotalMilliseconds:0.##} ms)");
            }

            return true;
        }
        catch (Exception ex) when (ex is RedisServerException or CommandErrorException)
        {
            ReportError(ex.Message, ExitCodes.CommandError);
        }
        catch (RedisCommandException ex)
        {
            // Raised by the client before sending, e.g. keys in different cluster slots.
            ReportError(ex.Message.StartsWith("Multi-key", StringComparison.Ordinal) ? $"CROSSSLOT {ex.Message}" : $"ERR {ex.Message}", ExitCodes.CommandError);
        }
        catch (RedisTimeoutException ex)
        {
            ReportError($"Timed out waiting for a reply ({FirstLine(ex.Message)}). Increase --timeout for slow commands.", ExitCodes.CommandError);
        }
        catch (RedisConnectionException ex)
        {
            ReportError($"Connection problem: {FirstLine(ex.Message)}", ExitCodes.Connection);
        }
        catch (AmrException ex)
        {
            ReportError(ex.Message, ex.ExitCode);
        }
        catch (OperationCanceledException)
        {
            _ui.Warn("Cancelled.");
            ExitCode = Math.Max(ExitCode, ExitCodes.Cancelled);
        }

        return false;
    }

    /// <summary>Reports a failure that happened before a command could run (e.g. a parse error in a script).</summary>
    public void Fail(string message, int exitCode) => ReportError(message, exitCode);

    private void ReportError(string message, int exitCode)
    {
        ExitCode = ExitCode == ExitCodes.Success ? exitCode : Math.Max(ExitCode, exitCode);
        if (Format == OutputFormat.Json)
        {
            // Keep JSON output one document per command so streams stay aligned with input.
            Console.Out.WriteLine(_formatter.RenderError(message));
        }
        else if (_interactive)
        {
            Console.Out.WriteLine(_formatter.RenderError(message));
        }
        else
        {
            _ui.Error(message);
        }
    }

    private static readonly HashSet<string> PlainTextCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "INFO", "CLIENT LIST", "CLIENT INFO", "CLUSTER NODES", "CLUSTER INFO", "CLUSTER REPLICAS", "CLUSTER SLAVES",
        "MEMORY DOCTOR", "MEMORY MALLOC-STATS", "LATENCY DOCTOR", "LATENCY GRAPH", "LOLWUT", "FT.EXPLAIN", "FT.EXPLAINCLI",
    };

    private readonly HashSet<string> _perShardHints = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _outputLock = new();
    private bool _shardNoteShown;

    private void WriteResult(RedisResult result, IReadOnlyList<string> words)
    {
        if (Format == OutputFormat.Raw)
        {
            using var buffer = new MemoryStream();
            ResultFormatter.WriteRaw(result, buffer, escapeControl: Stdout.IsTerminal);
            Stdout.Write(buffer.ToArray());
            return;
        }

        var isPlain = Format == OutputFormat.Text
                      && (PlainTextCommands.Contains(words[0]) || (words.Count > 1 && PlainTextCommands.Contains($"{words[0]} {words[1]}")));
        Console.Out.WriteLine(isPlain ? _formatter.RenderPlainText(result) : _formatter.Render(result));
    }

    private void WriteShardResults(IReadOnlyList<ShardResult> results)
    {
        if (results.Any(r => r.Error is not null))
        {
            ExitCode = Math.Max(ExitCode, ExitCodes.CommandError);
        }

        switch (Format)
        {
            case OutputFormat.Json:
                using (var stream = new MemoryStream())
                {
                    using (var w = new Utf8JsonWriter(stream, ResultFormatter.JsonOptions))
                    {
                        w.WriteStartObject();
                        foreach (var r in results)
                        {
                            w.WritePropertyName(r.Endpoint);
                            if (r.Error is not null)
                            {
                                w.WriteStartObject();
                                w.WriteString("error", r.Error);
                                w.WriteEndObject();
                            }
                            else
                            {
                                ResultFormatter.WriteJson(r.Result!, w);
                            }
                        }

                        w.WriteEndObject();
                    }

                    Console.Out.WriteLine(System.Text.Encoding.UTF8.GetString(stream.ToArray()));
                }

                break;

            case OutputFormat.Raw:
                // endpoint<TAB>value per line: easy to grep, sort and aggregate in a shell pipeline.
                foreach (var r in results)
                {
                    var body = r.Error is not null ? Sanitize.ForTerminal(r.Error) : _formatter.Render(r.Result!);
                    foreach (var line in body.Split('\n'))
                    {
                        Console.Out.WriteLine($"{r.Endpoint}\t{line}");
                    }
                }

                break;

            default:
                foreach (var r in results)
                {
                    Console.Out.WriteLine(_ui.StdoutColor ? $"\e[2m── {r.Endpoint} ──\e[0m" : $"── {r.Endpoint} ──");
                    Console.Out.WriteLine(r.Error is not null ? _formatter.RenderError(r.Error) : _formatter.Render(r.Result!));
                }

                break;
        }
    }

    private bool ConfirmDangerous(string reason)
    {
        if (AssumeYes)
        {
            return true;
        }

        if (!Ui.CanPrompt)
        {
            throw new AmrException($"{reason} Re-run with --yes to allow it in non-interactive mode.", ExitCodes.Blocked);
        }

        _ui.Warn(reason);
        return _ui.Confirm("Run it anyway?");
    }

    private async Task SubscribeAsync(IReadOnlyList<CommandToken> tokens, CancellationToken ct)
    {
        var kind = tokens[0].Text.ToUpperInvariant();
        if (tokens.Count < 2)
        {
            throw new CommandErrorException($"ERR wrong number of arguments for '{kind.ToLowerInvariant()}' command");
        }

        var subscriber = Session.Multiplexer.GetSubscriber();
        var channels = tokens.Skip(1).Select(t => kind switch
        {
            "PSUBSCRIBE" => RedisChannel.Pattern(t.Bytes),
            "SSUBSCRIBE" => RedisChannel.Sharded(t.Bytes),
            _ => RedisChannel.Literal(t.Bytes),
        }).ToList();

        var queues = new List<ChannelMessageQueue>();
        try
        {
            foreach (var channel in channels)
            {
                var queue = await subscriber.SubscribeAsync(channel).WaitAsync(ct).ConfigureAwait(false);
                queue.OnMessage(message => WriteMessage(kind, message));
                queues.Add(queue);
            }

            _ui.Status($"Subscribed to {channels.Count} channel(s). Press Ctrl+C to stop.");
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (!_interactive)
            {
                ExitCode = Math.Max(ExitCode, ExitCodes.Cancelled);
            }

            // Normal way to end a subscription.
        }
        finally
        {
            foreach (var queue in queues)
            {
                await queue.UnsubscribeAsync().ConfigureAwait(false);
            }
        }
    }

    private void WriteMessage(string kind, ChannelMessage message)
    {
        var line = Format switch
        {
            OutputFormat.Raw => Stdout.IsTerminal ? Sanitize.ForTerminal(message.Message.ToString()) : message.Message.ToString(),
            OutputFormat.Json => JsonMessage(kind, message),
            _ => _formatter.Render(RedisResult.Create(kind == "PSUBSCRIBE"
                ? [(RedisValue)"pmessage", (RedisValue)message.SubscriptionChannel.ToString(), (RedisValue)message.Channel.ToString(), message.Message]
                : [(RedisValue)"message", (RedisValue)message.Channel.ToString(), message.Message])),
        };
        lock (_outputLock)
        {
            Console.Out.WriteLine(line);
        }
    }

    private static string JsonMessage(string kind, ChannelMessage message)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, ResultFormatter.JsonOptions))
        {
            w.WriteStartObject();
            w.WriteString("channel", message.Channel.ToString());
            if (kind == "PSUBSCRIBE")
            {
                w.WriteString("pattern", message.SubscriptionChannel.ToString());
            }

            w.WriteString("message", message.Message.ToString());
            w.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string FirstLine(string text) => text.Split('\n', 2)[0].Trim();
}
