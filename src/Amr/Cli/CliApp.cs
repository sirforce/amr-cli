using System.CommandLine;
using System.CommandLine.Help;
using System.CommandLine.Invocation;
using System.Text;
using Amr.Commands;
using Amr.Config;
using Amr.Connection;
using Amr.Repl;

namespace Amr.Cli;

/// <summary>Builds the command line and runs the selected mode.</summary>
public static class CliApp
{
    private const string RootHelp = """

        Running commands:
          amr [options] <redis command> [args...]   Run one command and exit
          amr [options]                             Interactive shell, or run stdin
          Put -- before arguments that start with '-' (negative numbers are fine).

        Examples:
          amr -H mycache.eastus.redis.azure.net        Interactive, Entra ID sign-in
          amr -R mycache -g my-rg                      Find the cache in Azure
          amr -P prod GET user:42                      One command, saved profile
          amr -h localhost SET greeting "hello world"  Local Redis, no auth
          amr -P prod -o json HGETALL user:42 | jq .   JSON for scripts
          amr -P prod --all-shards --raw DBSIZE        Every shard: endpoint<TAB>value
          cat cmds.txt | amr -P dev                    One command per stdin line
          cat cfg.json | amr -P dev -x SET app:cfg     Stdin as the last argument

        Interactive mode: Tab completes commands, keywords and key names; Up/Down
        browse history; :help lists built-in commands.

        Exit codes: 0 ok, 1 command error, 2 usage, 3 connection or sign-in,
        4 blocked (read-only or declined confirmation), 130 cancelled.
        """;

    private static readonly Dictionary<string, string> SubcommandExamples = new(StringComparer.Ordinal)
    {
        ["profile"] = """

            Examples:
              amr profile add prod -H prod.eastus.redis.azure.net --read-only --default
              amr profile add ci -H ci.eastus.redis.azure.net --auth key --store-key
              amr profile list
              amr -P prod INFO memory
            """,
        ["add"] = """

            Examples:
              amr profile add prod -H prod.eastus.redis.azure.net --read-only --default
              amr profile add dev -R dev-cache -g dev-rg --credential device-code
              amr profile add legacy -H old.redis.cache.windows.net --auth key --store-key
              amr profile add ci -H ci.eastus.redis.azure.net --auth key --access-key-env CI_KEY
            """,
        ["set-key"] = """

            Examples:
              amr profile set-key legacy                 Prompt for the key (hidden)
              printf '%s' "$KEY" | amr profile set-key legacy --stdin
              amr profile set-key prod --from-azure      Fetch it with your Entra identity
            """,
        ["azure"] = """

            Examples:
              amr azure list
              amr azure list -s "My Subscription" -g my-rg -o json
              amr azure clear-cache
            """,
        ["completion"] = """

            Examples:
              eval "$(amr completion bash)"                          # ~/.bashrc
              eval "$(amr completion zsh)"                           # ~/.zshrc
              amr completion pwsh | Out-String | Invoke-Expression   # $PROFILE
              amr completion fish | source                           # config.fish
            """,
    };

    /// <summary>Source of standard input (replaceable so tests can drive scripted mode in-process).</summary>
    internal static Func<Stream> OpenStdin { get; set; } = Console.OpenStandardInput;

    /// <summary>Overrides interactive-mode detection for tests (null = detect from the console).</summary>
    internal static bool? InputRedirectedOverride { get; set; }

    private static bool InputRedirected => InputRedirectedOverride ?? Console.IsInputRedirected;

    public static async Task<int> RunAsync(string[] args)
    {
        var root = BuildRootCommand();
        var parseResult = root.Parse(TranslateRedisCliHost(args));
        if (parseResult.Action is ParseErrorAction parseError)
        {
            // Show the specific problem rather than the full help text, on stderr, with the documented usage exit code.
            parseError.ShowHelp = false;
            await parseResult.InvokeAsync(new InvocationConfiguration { Output = Console.Error, Error = Console.Error });
            await Console.Error.WriteLineAsync("Run 'amr --help' for usage.");
            return ExitCodes.Usage;
        }

        return await parseResult.InvokeAsync(new InvocationConfiguration { EnableDefaultExceptionHandler = false });
    }

    /// <summary>
    /// redis-cli users type <c>-h host</c>. Treat <c>-h</c> followed by a value as <c>-H</c>; a bare <c>-h</c>
    /// (or one followed by another option) still shows help.
    /// </summary>
    internal static string[] TranslateRedisCliHost(string[] args)
    {
        var result = (string[])args.Clone();
        for (var i = 0; i < result.Length - 1; i++)
        {
            if (result[i] == "--")
            {
                break;
            }

            if (result[i] == "-h" && !result[i + 1].StartsWith('-') && !result[i + 1].StartsWith('['))
            {
                result[i] = "-H";
            }
        }

        return result;
    }

    public static RootCommand BuildRootCommand()
    {
        var global = new GlobalOptions();
        var run = new RunOptions();

        var root = new RootCommand(
            "amr — a modern command-line client for Azure Managed Redis (and any Redis server), " +
            "with Microsoft Entra ID, access key and connection string authentication.");
        foreach (var option in global.All)
        {
            root.Options.Add(option);
        }

        root.Options.Add(run.File);
        root.Options.Add(run.StdinArg);
        root.Options.Add(run.AllShards);
        root.Options.Add(run.Repeat);
        root.Options.Add(run.Interval);
        root.Arguments.Add(run.Command);

        root.Subcommands.Add(ProfileCommands.Build(global));
        root.Subcommands.Add(AzureCommands.Build(global));
        root.Subcommands.Add(ShellCompletion.Build());
        root.Subcommands.Add(BuildCatalogCommand(global));
        root.Subcommands.Add(BuildLogoutCommand(global));

        var help = root.Options.OfType<HelpOption>().First();
        help.Aliases.Remove("/?");
        help.Aliases.Remove("/h");
        help.Action = new HelpWithExamplesAction((HelpAction)help.Action!);

        root.SetAction((parseResult, ct) => Guard(global.CreateUi(parseResult), () => RunRootAsync(parseResult, global, run, ct)));
        return root;
    }

    /// <summary>Turns expected failures into a clean message and exit code.</summary>
    internal static async Task<int> Guard(Ui ui, Func<Task<int>> action)
    {
        try
        {
            return await action();
        }
        catch (AmrException ex)
        {
            ui.Error(ex.Message);
            if (ui.Verbose && ex.InnerException is not null)
            {
                Console.Error.WriteLine(ex.InnerException);
            }

            return ex.ExitCode;
        }
        catch (OperationCanceledException)
        {
            return ExitCodes.Cancelled;
        }
        catch (Exception ex)
        {
            ui.Error($"Unexpected error: {ex.Message}");
            if (ui.Verbose)
            {
                Console.Error.WriteLine(ex);
            }
            else
            {
                ui.Status("Run with --verbose for details.");
            }

            return ExitCodes.CommandError;
        }
    }

    private static async Task<int> RunRootAsync(ParseResult parseResult, GlobalOptions global, RunOptions run, CancellationToken ct)
    {
        var settings = SettingsResolver.Default.Resolve(global.ToConnectionOptions(parseResult));

        var command = parseResult.GetValue(run.Command) ?? [];
        var file = parseResult.GetValue(run.File);
        var stdinArg = parseResult.GetValue(run.StdinArg);
        var interactive = command.Length == 0 && file is null && !InputRedirected;

        // In scripts, progress messages are noise: show only results and errors unless --verbose.
        var verbose = parseResult.GetValue(global.Verbose);
        var ui = new Ui(parseResult.GetValue(global.NoColor), parseResult.GetValue(global.Quiet) || (!interactive && !verbose), verbose);

        if (stdinArg && command.Length == 0)
        {
            throw new AmrException("--stdin-arg (-x) needs a command to append stdin to.", ExitCodes.Usage);
        }

        if (file is not null && file.Name != "-" && !file.Exists)
        {
            throw new AmrException($"File not found: {file.FullName}", ExitCodes.Usage);
        }

        settings = EnsureHost(settings, ui, interactive);

        await using var session = await RedisSession.ConnectAsync(settings, ui, ct);
        var host = new CommandHost(session, ui, settings.Output, settings.ReadOnly, parseResult.GetValue(global.Yes), interactive)
        {
            AllShards = parseResult.GetValue(run.AllShards),
        };

        if (interactive)
        {
            return await new ReplSession(session, host, ui, useHistory: !parseResult.GetValue(global.NoHistory)).RunAsync();
        }

        if (command.Length > 0)
        {
            var tokens = command.Select(CommandToken.FromText).ToList();
            if (stdinArg)
            {
                using var stdin = new MemoryStream();
                await OpenStdin().CopyToAsync(stdin, ct);
                tokens.Add(new CommandToken(stdin.ToArray(), 0, 0, false));
            }

            await RepeatAsync(host, tokens, parseResult.GetValue(run.Repeat), parseResult.GetValue(run.Interval), ct);
            return ct.IsCancellationRequested ? ExitCodes.Cancelled : host.ExitCode;
        }

        using var reader = file is null || file.Name == "-"
            ? new StreamReader(OpenStdin(), Encoding.UTF8)
            : OpenScript(file);
        await RunScriptAsync(host, reader, ct);
        return ct.IsCancellationRequested ? ExitCodes.Cancelled : host.ExitCode;
    }

    private static StreamReader OpenScript(FileInfo file) => file.Exists
        ? new StreamReader(file.FullName, Encoding.UTF8)
        : throw new AmrException($"File not found: {file.FullName}", ExitCodes.Usage);

    /// <summary>Prompts for a host in interactive mode when none was given (remembering the last one).</summary>
    private static ConnectionSettings EnsureHost(ConnectionSettings settings, Ui ui, bool interactive)
    {
        if (settings.Host is not null)
        {
            if (interactive)
            {
                SaveLastHost(settings.Host + (settings.PortExplicit ? $":{settings.Port}" : ""));
            }

            return settings;
        }

        if (settings.ConnectionString is not null || settings.Resource is not null)
        {
            return settings;
        }

        if (!interactive || !Ui.CanPrompt)
        {
            throw new AmrException(
                "No server specified. Use --host, --resource, --connection-string, --profile, or set AMR_HOST.", ExitCodes.Usage);
        }

        var last = File.Exists(AppPaths.LastHostFile) ? File.ReadAllText(AppPaths.LastHostFile).Trim() : null;
        var answer = ui.Ask("Redis host [grey](e.g. mycache.eastus.redis.azure.net)[/]:", last);
        if (string.IsNullOrWhiteSpace(answer))
        {
            throw new AmrException("No server specified.", ExitCodes.Usage);
        }

        if (HostNames.LooksLikeConnectionString(answer))
        {
            return SettingsResolver.Default.Resolve(new CliConnectionOptions { ConnectionString = answer, Profile = settings.ProfileName })
                with { ReadOnly = settings.ReadOnly, Output = settings.Output };
        }

        SaveLastHost(answer);
        var (host, port) = HostNames.SplitHostPort(answer);
        return settings.WithHost(host, port);
    }

    private static void SaveLastHost(string host)
    {
        try
        {
            SecureFile.WriteAllText(AppPaths.LastHostFile, host);
        }
        catch (IOException)
        {
            // Convenience only.
        }
    }

    private static async Task RepeatAsync(CommandHost host, IReadOnlyList<CommandToken> tokens, int repeat, double interval, CancellationToken ct)
    {
        for (var i = 0; (repeat < 0 || i < repeat) && !ct.IsCancellationRequested; i++)
        {
            if (i > 0 && interval > 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(interval), ct);
            }

            await host.RunAsync(tokens, ct);
            if (ct.IsCancellationRequested)
            {
                break;
            }
        }
    }

    internal static async Task RunScriptAsync(CommandHost host, TextReader reader, CancellationToken ct)
    {
        var lineNumber = 0;
        while (!ct.IsCancellationRequested && await reader.ReadLineAsync(ct) is { } line)
        {
            lineNumber++;
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                continue;
            }

            var parsed = CommandTokenizer.Tokenize(trimmed);
            if (!parsed.Success)
            {
                host.Fail($"line {lineNumber}: {parsed.Error}", ExitCodes.Usage);
                continue;
            }

            await host.RunAsync(parsed.Tokens, ct);
        }
    }

    private static Command BuildLogoutCommand(GlobalOptions global)
    {
        var command = new Command("logout", "Forget interactive Entra ID sign-ins (browser and device code). The next connection signs in again.");
        command.SetAction((r, _) => Guard(global.CreateUi(r), () =>
        {
            var ui = global.CreateUi(r);
            var removed = 0;
            if (Directory.Exists(AppPaths.StateDirectory))
            {
                foreach (var file in Directory.EnumerateFiles(AppPaths.StateDirectory, "auth-*.json"))
                {
                    File.Delete(file);
                    removed++;
                }
            }

            ui.Success(removed == 0 ? "No saved sign-ins." : $"Forgot {removed} saved sign-in(s).");
            ui.Status("Sessions from 'az login' or 'azd auth login' are managed by those tools.");
            return Task.FromResult(ExitCodes.Success);
        }));
        return command;
    }

    private static Command BuildCatalogCommand(GlobalOptions global)
    {
        var output = new Argument<FileInfo>("output") { Description = "Where to write the catalog JSON." };
        var command = new Command("__catalog", "Generate the embedded command catalog from a live server (maintainers only).")
        {
            Hidden = true,
        };
        command.Arguments.Add(output);
        command.SetAction((r, ct) => Guard(global.CreateUi(r), async () =>
        {
            var ui = global.CreateUi(r);
            var settings = SettingsResolver.Default.Resolve(global.ToConnectionOptions(r));
            await using var session = await RedisSession.ConnectAsync(settings, ui, ct);
            var server = session.Primaries[0];
            var catalog = await CommandCatalog.LoadFromServerAsync(session.Database, $"Redis {server.Version}");
            var path = r.GetValue(output)!.FullName;
            await File.WriteAllTextAsync(path, catalog.ToJson(), ct);
            ui.Success($"Wrote {catalog.Count} commands to {path}");
            return ExitCodes.Success;
        }));
        return command;
    }

    private sealed class HelpWithExamplesAction(HelpAction inner) : SynchronousCommandLineAction
    {
        public override int Invoke(ParseResult parseResult)
        {
            var result = inner.Invoke(parseResult);
            var command = parseResult.CommandResult.Command;
            var extra = command is RootCommand ? RootHelp : SubcommandExamples.GetValueOrDefault(command.Name);
            if (extra is not null)
            {
                parseResult.InvocationConfiguration.Output.WriteLine(extra);
            }

            return result;
        }
    }
}
