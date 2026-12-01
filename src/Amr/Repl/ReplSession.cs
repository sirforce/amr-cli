using System.Globalization;
using System.Reflection;
using Amr.Cli;
using Amr.Commands;
using Amr.Config;
using Amr.Connection;
using Amr.Output;
using PrettyPrompt;
using PrettyPrompt.Consoles;
using PrettyPrompt.Highlighting;
using Spectre.Console;
using StackExchange.Redis;

namespace Amr.Repl;

/// <summary>The interactive read-eval-print loop.</summary>
public sealed class ReplSession(RedisSession session, CommandHost host, Ui ui, bool useHistory)
{
    private readonly string? _historyPath = useHistory ? AppPaths.HistoryFile : null;

    public async Task<int> RunAsync()
    {
        PrintBanner();
        _ = session.RefreshCatalogAsync();

        if (_historyPath is not null)
        {
            // History can contain sensitive data: create it owner-only before PrettyPrompt appends to it.
            if (!File.Exists(_historyPath))
            {
                SecureFile.Create(_historyPath).Dispose();
            }

            SecureFile.Restrict(_historyPath);
        }

        var engine = new CompletionEngine(() => session.Catalog, SuggestKeysAsync);
        var configuration = new PromptConfiguration(
            keyBindings: new KeyBindings(
                // Enter always runs the command; Tab (or Ctrl+Space) is for completion.
                commitCompletion: new KeyPressPatterns([new KeyPressPattern(ConsoleKey.Tab)]),
                triggerOverloadList: new KeyPressPatterns([new KeyPressPattern(ConsoleKey.F1)])),
            maxCompletionItemsCount: 12);

        await using var prompt = new Prompt(_historyPath, new AmrPromptCallbacks(engine, ui.StdoutColor), configuration: configuration);
        while (true)
        {
            configuration.Prompt = BuildPrompt();
            var input = await prompt.ReadLineAsync();
            if (input is KeyPressCallbackResult { Output: AmrPromptCallbacks.ExitSignal })
            {
                break;
            }

            if (!input.IsSuccess)
            {
                continue; // Ctrl+C clears the line, like a shell.
            }

            if (input.Text.Split('\n').Any(l => SafetyPolicy.ContainsSecret(CommandTokenizer.Tokenize(l).Tokens.Select(t => t.Text).ToList())))
            {
                ScrubHistory(input.Text);
            }

            // Pasting several lines runs each as its own command, like redis-cli.
            foreach (var rawLine in input.Text.Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.Length == 0)
                {
                    continue;
                }

                if (IsExit(line))
                {
                    return ExitCodes.Success;
                }

                await RunLineAsync(line);
            }
        }

        return ExitCodes.Success;
    }

    internal async Task RunLineAsync(string line)
    {
        var parsed = CommandTokenizer.Tokenize(line);
        if (!parsed.Success)
        {
            ui.Error(parsed.Error!);
            return;
        }

        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        Console.CancelKeyPress += onCancel;
        try
        {
            if (parsed.Tokens[0].Text.StartsWith(':'))
            {
                await RunMetaAsync(parsed.Tokens, cts.Token);
            }
            else
            {
                await host.RunAsync(parsed.Tokens, cts.Token);
            }
        }
        catch (OperationCanceledException)
        {
            ui.Warn("Cancelled.");
        }
        catch (RedisException ex)
        {
            ui.Error(ex.Message);
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
    }

    private static bool IsExit(string line) =>
        line.Equals("quit", StringComparison.OrdinalIgnoreCase) || line.Equals("exit", StringComparison.OrdinalIgnoreCase)
        || line.Equals(":quit", StringComparison.OrdinalIgnoreCase) || line.Equals(":exit", StringComparison.OrdinalIgnoreCase)
        || line.Equals(":q", StringComparison.OrdinalIgnoreCase);

    internal FormattedString BuildPrompt()
    {
        var s = session.Settings;
        var name = Sanitize.ForTerminal(s.ProfileName ?? ShortHost(s), keepNewlines: false);
        var suffix = (session.Db != 0 ? $"[{session.Db}]" : "")
                     + (host.Runner.ReadOnly ? " (ro)" : "")
                     + (host.Runner.InTransaction ? " (TX)" : "");
        var text = $"{name}{suffix}> ";
        if (!ui.StdoutColor)
        {
            return new FormattedString(text);
        }

        return new FormattedString(text,
            new FormatSpan(0, name.Length, new ConsoleFormat(Foreground: AnsiColor.BrightCyan, Bold: true)),
            new FormatSpan(name.Length, suffix.Length, new ConsoleFormat(Foreground: host.Runner.InTransaction ? AnsiColor.Yellow : AnsiColor.BrightBlack)));
    }

    /// <summary>Azure host names are long; the first label is the cache name.</summary>
    private static string ShortHost(ConnectionSettings s) =>
        HostNames.IsAzure(s.Host) ? s.Host!.Split('.')[0] : s.DisplayName;

    internal void PrintBanner()
    {
        if (ui.Quiet)
        {
            return;
        }

        var version = typeof(ReplSession).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0];
        var s = session.Settings;
        var details = new List<string> { session.ServerSummary, session.AuthDescription };
        if (s.ProfileName is not null)
        {
            details.Add($"profile {s.ProfileName}");
        }

        var err = ui.Err;
        err.MarkupLine($"[bold]amr[/] [grey]{version}[/] — connected to [cyan]{Ui.Safe(s.DisplayName)}[/]{(s.Tls ? " [grey](TLS)[/]" : " [yellow](no TLS)[/]")}");
        err.MarkupLine($"[grey]{string.Join(" · ", details.Select(Ui.Safe))}[/]" + (host.Runner.ReadOnly ? " [yellow]· read-only[/]" : ""));
        err.MarkupLine("[grey]Type [/][magenta]:help[/][grey] for help, [/]Tab[grey] to complete, [/]↑/↓[grey] for history, [/][magenta]:quit[/][grey] to exit.[/]");
    }

    internal async Task RunMetaAsync(IReadOnlyList<CommandToken> tokens, CancellationToken ct)
    {
        var name = tokens[0].Text.ToLowerInvariant();
        var args = tokens.Skip(1).Select(t => t.Text).ToList();
        var console = ui.Out;
        switch (name)
        {
            case ":help" or ":h" or ":?":
                if (args.Count == 0)
                {
                    HelpPrinter.PrintReplHelp(console);
                }
                else if (!HelpPrinter.PrintCommandHelp(console, session.Catalog, args))
                {
                    ui.Error($"Unknown command '{string.Join(' ', args)}'.");
                }

                break;

            case ":keys":
                await ListKeysAsync(args, ct);
                break;

            case ":inspect":
                if (tokens.Count != 2)
                {
                    ui.Error("Usage: :inspect <key>");
                    break;
                }

                await KeyInspector.InspectAsync(session, console, tokens[1], ct);
                break;

            case ":dbsize":
                long total = 0;
                foreach (var server in session.Primaries)
                {
                    total += await server.DatabaseSizeAsync(session.Db).WaitAsync(ct);
                }

                console.WriteLine($"{total} key(s) across {session.Primaries.Count} shard(s)");
                break;

            case ":info":
                PrintInfo(console);
                break;

            case ":all":
                if (tokens.Count < 2)
                {
                    ui.Error("Usage: :all <command> [args...]   e.g. :all INFO memory");
                    break;
                }

                host.AllShards = true;
                try
                {
                    await host.RunAsync(tokens.Skip(1).ToList(), ct);
                }
                finally
                {
                    host.AllShards = false;
                }

                break;

            case ":output":
                if (args.Count == 1 && EnumNames<OutputFormat>.TryParse(args[0], out var format))
                {
                    host.Format = format;
                    ui.Success($"Output format: {EnumNames<OutputFormat>.ToName(host.Format)}");
                }
                else
                {
                    ui.Error($"Usage: :output <{string.Join('|', EnumNames<OutputFormat>.All)}>");
                }

                break;

            case ":readonly":
                host.Runner.ReadOnly = Toggle(args, host.Runner.ReadOnly);
                ui.Success($"Read-only mode {(host.Runner.ReadOnly ? "on" : "off")}");
                break;

            case ":timing":
                host.ShowTiming = Toggle(args, host.ShowTiming);
                ui.Success($"Timing {(host.ShowTiming ? "on" : "off")}");
                break;

            case ":history":
                PrintHistory(args.Count > 0 && int.TryParse(args[0], CultureInfo.InvariantCulture, out var n) ? n : 20);
                break;

            case ":refresh":
                await session.RefreshCatalogAsync().WaitAsync(ct);
                ui.Success($"Loaded {session.Catalog.Count} commands from {session.Catalog.Source}");
                break;

            case ":clear" or ":cls":
                Console.Clear();
                break;

            default:
                ui.Error($"Unknown command '{tokens[0].Text}'. Type :help for a list of built-in commands.");
                break;
        }
    }

    private static bool Toggle(List<string> args, bool current) => args.Count == 0
        ? !current
        : args[0].Equals("on", StringComparison.OrdinalIgnoreCase) || args[0] == "1" || args[0].Equals("true", StringComparison.OrdinalIgnoreCase);

    private async Task ListKeysAsync(List<string> args, CancellationToken ct)
    {
        var pattern = args.Count > 0 ? args[0] : "*";
        var type = args.Count > 1 && args[1] != "*" ? args[1] : null;
        var limit = args.Count > 2 && int.TryParse(args[2], CultureInfo.InvariantCulture, out var l) ? l : 1000;
        var count = 0;
        await foreach (var key in session.ScanAsync(pattern, type, 1000, ct))
        {
            Console.Out.WriteLine(host.Format == OutputFormat.Raw ? Sanitize.ForTerminal(key.ToString()) : Output.ResultFormatter.QuoteBytes((byte[]?)key ?? []));
            if (++count >= limit)
            {
                ui.Status($"Stopped after {limit} keys. Use ':keys {pattern} {type ?? "*"} <limit>' to see more.");
                return;
            }
        }

        ui.Status($"{count} key(s)");
    }

    private void PrintInfo(IAnsiConsole console)
    {
        var s = session.Settings;
        var grid = new Grid().AddColumn(new GridColumn().NoWrap()).AddColumn();
        void Row(string label, string? value)
        {
            if (!string.IsNullOrEmpty(value))
            {
                grid.AddRow(new Markup($"[grey]{label}[/]"), new Text(value));
            }
        }

        Row("endpoint", $"{s.Host}:{s.Port}");
        Row("tls", s.Tls ? "yes" : "no");
        Row("host type", HostNames.Classify(s.Host) switch
        {
            HostKind.AzureManagedRedis => "Azure Managed Redis",
            HostKind.AzureCacheForRedis => "Azure Cache for Redis",
            _ => "Redis",
        });
        Row("server", session.ServerSummary);
        Row("nodes", string.Join(", ", session.Primaries.Select(p => EndPointCollection.ToString(p.EndPoint))));
        Row("auth", session.AuthDescription);
        Row("object id", session.Identity?.ObjectId);
        Row("tenant", session.Identity?.TenantId);
        Row("profile", s.ProfileName);
        Row("database", session.Db.ToString(CultureInfo.InvariantCulture));
        Row("read-only", host.Runner.ReadOnly ? "yes" : "no");
        Row("output", EnumNames<OutputFormat>.ToName(host.Format));
        Row("commands", $"{session.Catalog.Count} known ({session.Catalog.Source})");
        Row("history", _historyPath ?? "disabled");
        Row("config", AppPaths.ConfigFile);
        console.Write(grid);
    }

    internal void PrintHistory(int count)
    {
        if (_historyPath is null || !File.Exists(_historyPath))
        {
            ui.Status("No history.");
            return;
        }

        var lines = ReadHistory();
        var start = Math.Max(0, lines.Length - count);
        for (var i = start; i < lines.Length; i++)
        {
            ui.Out.MarkupLine($"[grey]{i + 1,5}[/]  {Ui.Safe(lines[i])}");
        }
    }

    internal async Task<IReadOnlyList<string>> SuggestKeysAsync(string prefix, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromMilliseconds(800));
        var keys = new SortedSet<string>(StringComparer.Ordinal);
        try
        {
            await foreach (var key in session.ScanAsync(CompletionEngine.EscapeGlob(prefix) + "*", null, 500, cts.Token))
            {
                keys.Add(key.ToString());
                if (keys.Count >= 100)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Time budget exhausted: return what we have.
        }

        return [.. keys];
    }

    private string[] ReadHistory() =>
        File.ReadAllLines(_historyPath!).Select(DecodeHistoryLine).OfType<string>().ToArray();

    private static string? DecodeHistoryLine(string line)
    {
        try
        {
            return System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(line));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>Removes a line containing secrets (e.g. AUTH) from the persisted history.</summary>
    internal void ScrubHistory(string line)
    {
        if (_historyPath is null || !File.Exists(_historyPath))
        {
            return;
        }

        try
        {
            // PrettyPrompt stores one base64-encoded entry per line.
            var kept = File.ReadAllLines(_historyPath).Where(l => DecodeHistoryLine(l)?.Trim() != line.Trim()).ToArray();
            SecureFile.WriteAllText(_historyPath, string.Join('\n', kept) + (kept.Length > 0 ? "\n" : ""));
        }
        catch (IOException ex)
        {
            ui.Debug($"Could not scrub history: {ex.Message}");
        }
    }
}
