using System.CommandLine;
using Amr.Commands;
using Amr.Config;
using Amr.Connection;

namespace Amr.Cli;

/// <summary>Options shared by the root command and the subcommands that need them.</summary>
public sealed class GlobalOptions
{
    // ---- connection --------------------------------------------------------------------
    public Option<string?> Host { get; } = new("--host", "-H")
    {
        Description = "Server host name, host:port, or redis:// URI. Azure Managed Redis hosts (*.redis.azure.net) default to TLS on port 10000. [env: AMR_HOST]",
        HelpName = "host",
    };

    public Option<int?> Port { get; } = IntOption("--port", "-p",
        "Server port. Default: 10000 for Azure Managed Redis, 6380 for Azure Cache for Redis, otherwise 6379.", "port", 1, 65535);

    public Option<bool?> Tls { get; } = new("--tls")
    {
        Description = "Use TLS. Default: on for Azure hosts and whenever a key or token is sent to another machine; off for localhost.",
        Arity = ArgumentArity.ZeroOrOne,
    };

    public Option<bool> NoTls { get; } = new("--no-tls") { Description = "Disable TLS." };

    public Option<string?> ConnectionString { get; } = new("--connection-string", "-c", "-u", "--uri")
    {
        Description = "Connection string (as shown in the Azure portal) or redis[s]://[user:password@]host[:port][/db] URI. [env: AMR_CONNECTION_STRING]",
        HelpName = "value",
    };

    public Option<string?> AccessKey { get; } = new("--access-key", "-a")
    {
        Description = "Access key (password). Visible in your shell history and process list; prefer AMR_ACCESS_KEY, --ask-key or --resource. [env: AMR_ACCESS_KEY, REDISCLI_AUTH]",
        HelpName = "key",
    };

    public Option<bool> AskKey { get; } = new("--ask-key") { Description = "Prompt for the access key without echoing it." };

    public Option<string?> User { get; } = new("--user")
    {
        Description = "ACL user name to use with an access key.",
        HelpName = "name",
    };

    public Option<AuthMode?> Auth { get; } = EnumOption<AuthMode>("--auth", null,
        "Authentication method. 'auto' uses a connection string or access key if given, otherwise Entra ID for Azure hosts. [env: AMR_AUTH]",
        "mode");

    public Option<EntraCredentialKind?> Credential { get; } = EnumOption<EntraCredentialKind>("--credential", null,
        "Entra ID sign-in method. 'auto' tries Azure CLI, then Azure Developer CLI, then an interactive browser (remembered between runs). [env: AMR_CREDENTIAL]",
        "method");

    public Option<string?> Tenant { get; } = new("--tenant", "--tenant-id")
    {
        Description = "Entra ID tenant (directory) ID or domain.",
        HelpName = "id",
    };

    public Option<string?> ClientId { get; } = new("--client-id")
    {
        Description = "Client ID of a user-assigned managed identity, service principal, workload identity, or custom app registration.",
        HelpName = "id",
    };

    public Option<string?> ClientCertificate { get; } = new("--client-certificate")
    {
        Description = "PEM/PFX certificate for service principal sign-in (otherwise AZURE_CLIENT_SECRET is used).",
        HelpName = "path",
    };

    // ---- azure resource ----------------------------------------------------------------
    public Option<string?> Resource { get; } = new("--resource", "-R")
    {
        Description = "Azure Managed Redis (or Azure Cache for Redis) resource name; the endpoint is looked up with Azure Resource Manager.",
        HelpName = "name",
    };

    public Option<string?> ResourceGroup { get; } = new("--resource-group", "-g")
    {
        Description = "Resource group of --resource (speeds up the lookup).",
        HelpName = "name",
    };

    public Option<string?> Subscription { get; } = new("--subscription", "-s")
    {
        Description = "Subscription ID or name for --resource. [env: AZURE_SUBSCRIPTION_ID]",
        HelpName = "id",
    };

    public Option<bool> Refresh { get; } = new("--refresh")
    {
        Description = "Ignore the cached Azure lookup for --resource and query Azure Resource Manager again.",
    };

    public Option<string?> AzureDatabase { get; } = new("--azure-database")
    {
        Description = "Azure Managed Redis database resource name (default: 'default').",
        HelpName = "name",
        Hidden = true,
    };

    // ---- session -----------------------------------------------------------------------
    public Option<string?> Profile { get; } = new("--profile", "-P")
    {
        Description = "Use a saved connection profile (see 'amr profile'). [env: AMR_PROFILE]",
        HelpName = "name",
    };

    public Option<int?> Db { get; } = IntOption("--db", "-n", "Database number (Azure Managed Redis and clusters support only 0).", "number", 0, 1_000_000);

    public Option<int?> Resp { get; } = IntOption("--resp", null,
        "Protocol version: 2 (default, like redis-cli) or 3 (adds maps, sets, doubles and booleans).", "2|3", 2, 3);

    public Option<int?> Timeout { get; } = IntOption("--timeout", null,
        "Connect timeout in seconds (default 15; commands may take twice as long).", "seconds", 1, 3600);

    // ---- behaviour ---------------------------------------------------------------------
    public Option<OutputFormat?> Output { get; } = EnumOption<OutputFormat>("--output", "-o",
        "Result format. 'auto' is text on a terminal and raw when piped.");

    public Option<bool> Raw { get; } = new("--raw") { Description = "Same as --output raw (redis-cli compatible)." };

    public Option<bool> ReadOnly { get; } = new("--read-only")
    {
        Description = "Refuse commands that can modify data or the server.",
    };

    public Option<bool> Yes { get; } = new("--yes", "-y")
    {
        Description = "Don't ask for confirmation before dangerous commands (FLUSHALL, KEYS, CONFIG SET, ...).",
    };

    public Option<bool> NoColor { get; } = new("--no-color") { Description = "Disable colored output. [env: NO_COLOR]" };

    public Option<bool> NoHistory { get; } = new("--no-history") { Description = "Don't read or save interactive command history." };

    public Option<bool> Quiet { get; } = new("--quiet", "-q") { Description = "Only print results and errors." };

    public Option<bool> Verbose { get; } = new("--verbose", "-v") { Description = "Print connection and sign-in diagnostics." };

    /// <summary>Options that select and authenticate a server.</summary>
    public IEnumerable<Option> Connection =>
    [
        Host, Port, Tls, NoTls, ConnectionString, AccessKey, AskKey, User,
        Auth, Credential, Tenant, ClientId, ClientCertificate,
        Resource, ResourceGroup, Subscription, AzureDatabase, Refresh,
        Profile, Db, Resp, Timeout,
    ];

    /// <summary>Options for signing in to Azure and scoping Azure Resource Manager queries.</summary>
    public IEnumerable<Option> Azure => [Credential, Tenant, ClientId, ClientCertificate, Subscription, ResourceGroup, AzureDatabase];

    /// <summary>Options that change how commands run and print.</summary>
    public IEnumerable<Option> Behavior => [Output, Raw, ReadOnly, Yes, NoHistory];

    /// <summary>Output and diagnostics options, available on every command.</summary>
    public IEnumerable<Option> Display => [NoColor, Quiet, Verbose];

    public IEnumerable<Option> All => [.. Connection, .. Behavior, .. Display];

    public GlobalOptions()
    {
        foreach (var option in Display)
        {
            option.Recursive = true;
        }

        Profile.CompletionSources.Add(_ =>
        {
            try
            {
                return ProfileStore.Default.Load().Profiles.Keys.Select(k => new System.CommandLine.Completions.CompletionItem(k));
            }
            catch (AmrException)
            {
                return [];
            }
        });
    }

    public Ui CreateUi(ParseResult r) => new(r.GetValue(NoColor), r.GetValue(Quiet), r.GetValue(Verbose));

    /// <summary>Reads options a command may or may not define (missing ones read as their defaults).</summary>
    public CliConnectionOptions ToConnectionOptions(ParseResult r) => new()
    {
        Host = V(r, Host),
        Port = V(r, Port),
        Tls = V(r, NoTls) ? false : r.GetResult(Tls) is null ? null : V(r, Tls) ?? true,
        ConnectionString = V(r, ConnectionString),
        AccessKey = V(r, AccessKey),
        AskKey = V(r, AskKey),
        User = V(r, User),
        Auth = V(r, Auth),
        Credential = V(r, Credential),
        TenantId = V(r, Tenant),
        ClientId = V(r, ClientId),
        ClientCertificatePath = V(r, ClientCertificate),
        Resource = V(r, Resource),
        ResourceGroup = V(r, ResourceGroup),
        Subscription = V(r, Subscription),
        AzureDatabase = V(r, AzureDatabase),
        Db = V(r, Db),
        Profile = V(r, Profile),
        ReadOnly = V(r, ReadOnly) ? true : null,
        Output = V(r, Raw) ? OutputFormat.Raw : V(r, Output),
        Resp = V(r, Resp),
        TimeoutSeconds = V(r, Timeout),
        RefreshAzure = V(r, Refresh),
    };

    private static T? V<T>(ParseResult r, Option<T> option) => r.GetResult(option) is null ? default : r.GetValue(option);

    /// <summary>A whole-number option with a friendly parse error and range check.</summary>
    internal static Option<int?> IntOption(string name, string? alias, string description, string helpName, int min, int max)
    {
        var option = alias is null ? new Option<int?>(name) : new Option<int?>(name, alias);
        option.Description = description;
        option.HelpName = helpName;
        option.CustomParser = result =>
        {
            var text = result.Tokens.Count > 0 ? result.Tokens[^1].Value : "";
            if (int.TryParse(text, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var value)
                && value >= min && value <= max)
            {
                return value;
            }

            result.AddError($"'{text}' is not valid for {name}: expected a whole number from {min} to {max}.");
            return null;
        };
        return option;
    }

    /// <summary>An option for an enum, accepting the kebab-case names used throughout amr.</summary>
    private static Option<T?> EnumOption<T>(string name, string? alias, string description, string? helpName = null) where T : struct, Enum
    {
        var option = alias is null ? new Option<T?>(name) : new Option<T?>(name, alias);
        option.Description = helpName is null ? description : $"{description}\nValues: {string.Join(", ", EnumNames<T>.All)}.";
        option.HelpName = helpName ?? string.Join('|', EnumNames<T>.All);
        option.CustomParser = result =>
        {
            var text = result.Tokens.Count > 0 ? result.Tokens[^1].Value : null;
            if (EnumNames<T>.TryParse(text, out var value))
            {
                return value;
            }

            result.AddError($"'{text}' is not a valid value for {name}. Expected one of: {string.Join(", ", EnumNames<T>.All)}.");
            return null;
        };
        option.CompletionSources.Clear(); // drop the default (C# member names) in favour of kebab-case values
        option.CompletionSources.Add(EnumNames<T>.All.ToArray());
        return option;
    }
}

/// <summary>Options for running commands non-interactively (root command only).</summary>
public sealed class RunOptions
{
    public Argument<string[]> Command { get; } = new("command")
    {
        Description = "A Redis command and its arguments, e.g. GET mykey. Omit to start interactive mode, or pipe commands on stdin. Put -- before arguments that start with '-'.",
        Arity = ArgumentArity.ZeroOrMore,
        HelpName = "command",

        // Described in the root help text instead, so subcommand usage lines stay clean.
        Hidden = true,
    };

    public Option<FileInfo?> File { get; } = new("--file", "-f")
    {
        Description = "Run commands from a file, one per line ('#' starts a comment). Use '-' for stdin.",
        HelpName = "path",
    };

    public Option<bool> AllShards { get; } = new("--all-shards")
    {
        Description = "Send the command to every primary node (each shard of a clustered cache) and show each node's reply, e.g. amr --all-shards DBSIZE.",
    };

    public Option<bool> StdinArg { get; } = new("--stdin-arg", "-x")
    {
        Description = "Read stdin and append it as the last argument (e.g. cat config.json | amr -x SET config).",
    };

    public Option<int> Repeat { get; } = new("--repeat", "-r")
    {
        Description = "Run the command N times; -1 repeats until Ctrl+C (like redis-cli -r).",
        DefaultValueFactory = _ => 1,
        HelpName = "N",
    };

    public Option<double> Interval { get; } = new("--interval", "-i")
    {
        Description = "Seconds to wait between repeats.",
        HelpName = "seconds",
    };

    public RunOptions()
    {
        // Unknown options would otherwise be taken as the Redis command name (no Redis command starts with '-').
        Command.Validators.Add(r =>
        {
            var first = r.Tokens.Count > 0 ? r.Tokens[0].Value : null;
            if (first is { Length: > 1 } && first[0] == '-')
            {
                r.AddError($"Unrecognized option '{first}'.");
            }
        });

        Repeat.Validators.Add(r =>
        {
            if (r.GetValueOrDefault<int>() is var n && n != -1 && n < 1)
            {
                r.AddError("--repeat must be a positive number, or -1 to repeat until Ctrl+C.");
            }
        });

        Command.CompletionSources.Add(ctx =>
        {
            // Complete Redis command names for the first word only. The parse may contain errors while the user is
            // still typing (e.g. a partial option), so never throw from here.
            try
            {
                var typed = ctx.ParseResult.GetResult(Command)?.Tokens.Count ?? 0;
                var word = ctx.WordToComplete ?? "";
                if (typed > 1 || (typed == 1 && word.Length == 0))
                {
                    return [];
                }

                return CommandCatalog.Embedded.TopLevel
                    .Where(c => c.Name.StartsWith(word, StringComparison.OrdinalIgnoreCase))
                    .Select(c => new System.CommandLine.Completions.CompletionItem(c.Name, detail: c.Summary));
            }
            catch (InvalidOperationException)
            {
                return [];
            }
        });
    }
}
