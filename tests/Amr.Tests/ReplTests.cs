using System.Text;
using Amr.Cli;
using Amr.Commands;
using Amr.Config;
using Amr.Connection;
using Amr.Repl;
using Azure;
using Azure.Identity;
using PrettyPrompt;
using PrettyPrompt.Consoles;
using PrettyPrompt.Documents;
using StackExchange.Redis;

namespace Amr.Tests;

/// <summary>Interactive-mode behaviour against a real server (built-in commands, inspector, subscriptions).</summary>
[Collection("Console")]
public sealed class ReplTests : IAsyncLifetime
{
    private readonly string _prefix = $"amr-repl-test:{Guid.NewGuid():N}:";
    private readonly StringWriter _out = new();
    private readonly StringWriter _err = new();
    private TextWriter? _oldOut;
    private TextWriter? _oldErr;
    private CliHarness? _env;
    private RedisSession? _session;
    private CommandHost? _host;
    private ReplSession? _repl;

    public async ValueTask InitializeAsync()
    {
        if (TestServers.Standalone is not { } server)
        {
            return;
        }

        _env = new CliHarness();
        _oldOut = Console.Out;
        _oldErr = Console.Error;
        Console.SetOut(_out);
        Console.SetError(_err);
        var ui = new Ui(noColor: true, quiet: false, verbose: false);
        var (host, port) = HostNames.SplitHostPort(server);
        _session = await RedisSession.ConnectAsync(new ConnectionSettings { Host = host, Port = port ?? 6379, Auth = AuthMode.None }, ui, CancellationToken.None);
        _host = new CommandHost(_session, ui, OutputFormat.Text, readOnly: false, assumeYes: true, interactive: true);
        _repl = new ReplSession(_session, _host, ui, useHistory: true);
    }

    public async ValueTask DisposeAsync()
    {
        if (_oldOut is not null)
        {
            Console.SetOut(_oldOut);
            Console.SetError(_oldErr!);
        }

        if (_session is not null)
        {
            await foreach (var key in _session.ScanAsync(_prefix + "*", null, 1000, CancellationToken.None))
            {
                await _session.Database.KeyDeleteAsync(key);
            }

            await _session.DisposeAsync();
        }

        _env?.Dispose();
    }

    private async Task<string> Meta(string line)
    {
        TestServers.RequireStandalone();
        _out.GetStringBuilder().Clear();
        _err.GetStringBuilder().Clear();
        await _repl!.RunLineAsync(line);
        return _out + _err.ToString();
    }

    [Fact]
    public async Task Help_shows_built_ins_and_command_docs()
    {
        Assert.Contains(":inspect", await Meta(":help"), StringComparison.Ordinal);
        var set = await Meta(":help SET");
        Assert.Contains("SET key value", set, StringComparison.Ordinal);
        Assert.Contains("redis.io/docs/latest/commands/set/", set, StringComparison.Ordinal);
        Assert.Contains("CONFIG GET", await Meta(":help CONFIG"), StringComparison.Ordinal);
        Assert.Contains("asks for confirmation", await Meta(":help FLUSHALL"), StringComparison.Ordinal);
        Assert.Contains("Run a Redis command on every primary", await Meta(":help :all"), StringComparison.Ordinal);
        Assert.Contains("Unknown command", await Meta(":help NOPE"), StringComparison.Ordinal);
        Assert.Contains("Unknown command", await Meta(":nope"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Keys_and_dbsize_scan_all_shards()
    {
        TestServers.RequireStandalone();
        await _session!.Database.StringSetAsync(_prefix + "a", "1");
        await _session.Database.HashSetAsync(_prefix + "h", "f", "v");
        var keys = await Meta($":keys {_prefix}*");
        Assert.Contains("2 key(s)", keys, StringComparison.Ordinal);
        Assert.Contains("1 key(s)", await Meta($":keys {_prefix}* hash"), StringComparison.Ordinal);
        Assert.Contains("Stopped after 1", await Meta($":keys {_prefix}* * 1"), StringComparison.Ordinal);
        Assert.Matches(@"\d+ key\(s\) across 1 shard", await Meta(":dbsize"));
    }

    [Theory]
    [InlineData("string", "SET {0} \"hello world\"", "hello world")]
    [InlineData("json-string", "SET {0} \"{{\\\"a\\\":[1,2]}}\"", "value (JSON)")]
    [InlineData("hash", "HSET {0} field1 v1", "field1")]
    [InlineData("list", "RPUSH {0} x y", "index")]
    [InlineData("set", "SADD {0} m1", "member")]
    [InlineData("zset", "ZADD {0} 1.5 m1", "score")]
    [InlineData("stream", "XADD {0} * f v", "fields")]
    [InlineData("ReJSON-RL", "JSON.SET {0} $ \"{{\\\"n\\\":1}}\"", "value (JSON)")]
    [InlineData("TSDB-TYPE", "TS.CREATE {0}", "totalSamples")]
    [InlineData("MBbloom--", "BF.ADD {0} item", "Capacity")]
    [InlineData("vectorset", "VADD {0} VALUES 2 0.1 0.2 e1", "vector-dim")]
    public async Task Inspect_formats_each_type(string type, string setup, string expected)
    {
        TestServers.RequireStandalone();
        var key = _prefix + type;
        Assert.True(await _host!.RunAsync(CommandTokenizer.Tokenize(string.Format(System.Globalization.CultureInfo.InvariantCulture, setup, key)).Tokens, CancellationToken.None));
        await _session!.Database.KeyExpireAsync(key, TimeSpan.FromHours(2));
        var output = await Meta($":inspect {key}");
        Assert.Contains(expected, output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ttl", output, StringComparison.Ordinal);
        Assert.Matches(@"ttl\s+(1h 59m|2h 0m)", output);
    }

    [Fact]
    public async Task Inspect_handles_missing_keys_and_usage() =>
        Assert.Contains("does not exist", await Meta($":inspect {_prefix}missing"), StringComparison.Ordinal);

    [Fact]
    public async Task Settings_can_be_toggled()
    {
        Assert.Contains("Output format: json", await Meta(":output json"), StringComparison.Ordinal);
        Assert.Equal(OutputFormat.Json, _host!.Format);
        Assert.Contains("Usage", await Meta(":output xml"), StringComparison.Ordinal);

        Assert.Contains("Read-only mode on", await Meta(":readonly on"), StringComparison.Ordinal);
        Assert.Contains("read-only mode is on", await Meta($"SET {_prefix}x 1"), StringComparison.Ordinal);
        Assert.Contains("Read-only mode off", await Meta(":readonly"), StringComparison.Ordinal);

        Assert.Contains("Timing on", await Meta(":timing on"), StringComparison.Ordinal);
        Assert.Matches(@"\(\d+(\.\d+)? ms\)", await Meta("PING"));
    }

    [Fact]
    public async Task Info_refresh_and_all()
    {
        var info = await Meta(":info");
        Assert.Contains("endpoint", info, StringComparison.Ordinal);
        Assert.Contains("Redis", info, StringComparison.Ordinal);
        Assert.Contains("Loaded", await Meta(":refresh"), StringComparison.Ordinal);
        Assert.Contains("PONG", await Meta(":all PING"), StringComparison.Ordinal);
        Assert.False(_host!.AllShards);
        Assert.Contains("Usage", await Meta(":all"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Parse_errors_and_transactions_in_the_prompt()
    {
        Assert.Contains("Unbalanced quotes", await Meta("SET \"x"), StringComparison.Ordinal);
        await Meta("MULTI");
        Assert.Contains("QUEUED", await Meta($"INCR {_prefix}n"), StringComparison.Ordinal);
        Assert.Contains("(TX)", _repl!.BuildPrompt().Text, StringComparison.Ordinal);
        Assert.Contains("(integer) 1", await Meta("EXEC"), StringComparison.Ordinal);
        Assert.DoesNotContain("(TX)", _repl.BuildPrompt().Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task History_is_shown_and_secrets_are_scrubbed()
    {
        TestServers.RequireStandalone();
        static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s));
        AppPaths.EnsureDirectoryFor(AppPaths.HistoryFile);
        await File.WriteAllLinesAsync(AppPaths.HistoryFile, [B64("GET a"), B64("AUTH hunter2"), B64("SET b \"two words\"")]);

        _repl!.ScrubHistory("AUTH hunter2");
        var decoded = (await File.ReadAllLinesAsync(AppPaths.HistoryFile)).Select(l => Encoding.UTF8.GetString(Convert.FromBase64String(l))).ToArray();
        Assert.Equal(["GET a", "SET b \"two words\""], decoded);

        var shown = await Meta(":history 5");
        Assert.Contains("SET b \"two words\"", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", shown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Key_suggestions_use_scan_with_escaped_prefix()
    {
        TestServers.RequireStandalone();
        await _session!.Database.StringSetAsync(_prefix + "user:1", "1");
        await _session.Database.StringSetAsync(_prefix + "user*weird", "1");
        var keys = await _repl!.SuggestKeysAsync(_prefix + "user*", CancellationToken.None);
        Assert.Equal([_prefix + "user*weird"], keys);
    }

    [Theory]
    [InlineData(OutputFormat.Text, "\"hello\"")]
    [InlineData(OutputFormat.Raw, "hello")]
    [InlineData(OutputFormat.Json, "\"message\":\"hello\"")]
    public async Task Subscribe_streams_messages_until_cancelled(OutputFormat format, string expected)
    {
        TestServers.RequireStandalone();
        _host!.Format = format;
        _out.GetStringBuilder().Clear();
        var channel = _prefix + "chan";
        using var cts = new CancellationTokenSource();
        var running = _host.RunAsync(CommandTokenizer.Tokenize($"SUBSCRIBE {channel}").Tokens, cts.Token);

        var publisher = _session!.Multiplexer.GetSubscriber();
        for (var i = 0; i < 50 && !_out.ToString().Contains(expected, StringComparison.Ordinal); i++)
        {
            await publisher.PublishAsync(RedisChannel.Literal(channel), "hello");
            await Task.Delay(100);
        }

        await cts.CancelAsync();
        Assert.True(await running);
        Assert.Contains(expected, _out.ToString(), StringComparison.Ordinal);
    }
}

public class PromptCallbackTests
{
    private static IPromptCallbacks Callbacks() =>
        new AmrPromptCallbacks(new CompletionEngine(() => CommandCatalog.Embedded), color: true);

    private static KeyPress Key(ConsoleKey key, char ch = '\0', ConsoleModifiers mods = 0) =>
        new(new ConsoleKeyInfo(ch, key, mods.HasFlag(ConsoleModifiers.Shift), mods.HasFlag(ConsoleModifiers.Alt), mods.HasFlag(ConsoleModifiers.Control)), null);

    [Fact]
    public async Task Tab_opens_completion_when_closed_and_commits_when_open()
    {
        var cb = Callbacks();
        var opened = await cb.TransformKeyPressAsync("ge", 2, Key(ConsoleKey.Tab, '\t'), CancellationToken.None);
        Assert.Equal(ConsoleKey.Spacebar, opened.ConsoleKeyInfo.Key);
        Assert.True(opened.ConsoleKeyInfo.Modifiers.HasFlag(ConsoleModifiers.Control));

        await cb.CompletionWindowOpenedAsync("ge", 2, CancellationToken.None);
        var commit = await cb.TransformKeyPressAsync("ge", 2, Key(ConsoleKey.Tab, '\t'), CancellationToken.None);
        Assert.Equal(ConsoleKey.Tab, commit.ConsoleKeyInfo.Key);

        await cb.CompletionWindowClosedAsync("get", 3, CancellationToken.None);
        var reopened = await cb.TransformKeyPressAsync("get", 3, Key(ConsoleKey.Tab, '\t'), CancellationToken.None);
        Assert.Equal(ConsoleKey.Spacebar, reopened.ConsoleKeyInfo.Key);
    }

    [Fact]
    public async Task Completion_items_and_span()
    {
        var cb = Callbacks();
        var span = await cb.GetSpanToReplaceByCompletionAsync("SET k v e", 9, CancellationToken.None);
        Assert.Equal(new TextSpan(8, 1), span);

        var items = await cb.GetCompletionItemsAsync("hgeta", 5, new TextSpan(0, 5), CancellationToken.None);
        var item = Assert.Single(items, i => i.ReplacementText == "hgetall");
        Assert.Contains("HGETALL key", (await item.GetExtendedDescriptionAsync(CancellationToken.None)).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Highlighting_and_signature_help()
    {
        var cb = Callbacks();
        var spans = await cb.HighlightCallbackAsync("SET k \"v\" EX 10", CancellationToken.None);
        Assert.Equal(5, spans.Count);

        var (overloads, _) = await cb.GetOverloadsAsync("SET k", 5, CancellationToken.None);
        Assert.StartsWith("SET key value", Assert.Single(overloads).Signature.Text, StringComparison.Ordinal);
        Assert.Empty((await cb.GetOverloadsAsync("NOPE", 4, CancellationToken.None)).Item1);
    }

    [Fact]
    public async Task No_color_means_no_highlighting()
    {
        IPromptCallbacks cb = new AmrPromptCallbacks(new CompletionEngine(() => CommandCatalog.Embedded), color: false);
        Assert.Empty(await cb.HighlightCallbackAsync("SET k v", CancellationToken.None));
    }

    [Fact]
    public async Task Ctrl_d_exits_only_on_an_empty_line()
    {
        var cb = Callbacks();
        var ctrlD = new ConsoleKeyInfo('\u0004', ConsoleKey.D, false, false, true);
        Assert.True(cb.TryGetKeyPressCallbacks(ctrlD, out var handler));
        var onEmpty = await handler!("", 0, CancellationToken.None);
        Assert.Equal(AmrPromptCallbacks.ExitSignal, onEmpty!.Output);
        Assert.Null(await handler("GET", 3, CancellationToken.None));
    }
}

public class CredentialAndErrorTests
{
    [Theory]
    [InlineData(EntraCredentialKind.Auto, typeof(ChainedTokenCredential))]
    [InlineData(EntraCredentialKind.Default, typeof(DefaultAzureCredential))]
    [InlineData(EntraCredentialKind.AzureCli, typeof(AzureCliCredential))]
    [InlineData(EntraCredentialKind.AzureDeveloperCli, typeof(AzureDeveloperCliCredential))]
    [InlineData(EntraCredentialKind.AzurePowerShell, typeof(AzurePowerShellCredential))]
    [InlineData(EntraCredentialKind.ManagedIdentity, typeof(ManagedIdentityCredential))]
    [InlineData(EntraCredentialKind.WorkloadIdentity, typeof(WorkloadIdentityCredential))]
    [InlineData(EntraCredentialKind.Environment, typeof(EnvironmentCredential))]
    public void Creates_the_requested_credential(EntraCredentialKind kind, Type expected)
    {
        Assert.IsType(expected, CredentialFactory.Create(new EntraOptions(kind, "tenant", "00000000-0000-0000-0000-000000000001")));
        Assert.False(string.IsNullOrWhiteSpace(CredentialFactory.Describe(kind)));
    }

    [Theory]
    [InlineData(EntraCredentialKind.Browser)]
    [InlineData(EntraCredentialKind.DeviceCode)]
    public void Interactive_credentials_are_wrapped_for_persistent_sign_in(EntraCredentialKind kind) =>
        Assert.Equal("CachedInteractiveCredential", CredentialFactory.Create(new EntraOptions(kind)).GetType().Name);

    [Fact]
    public void Service_principal_requires_tenant_client_and_secret_or_certificate()
    {
        var missing = Assert.Throws<AmrException>(() => CredentialFactory.Create(new EntraOptions(EntraCredentialKind.ServicePrincipal)));
        Assert.Equal(ExitCodes.Usage, missing.ExitCode);

        var withCert = CredentialFactory.Create(new EntraOptions(EntraCredentialKind.ServicePrincipal, "t", "c", "/nonexistent/cert.pem"));
        Assert.IsType<ClientCertificateCredential>(withCert);
    }

    [Fact]
    public async Task Azure_failures_become_actionable_messages()
    {
        var unavailable = await Assert.ThrowsAsync<AmrException>(() =>
            RedisSession.WithAuthErrors<int>(() => throw new CredentialUnavailableException("no az")));
        Assert.Contains("az login", unavailable.Message, StringComparison.Ordinal);
        Assert.Equal(ExitCodes.Connection, unavailable.ExitCode);

        var failed = await Assert.ThrowsAsync<AmrException>(() =>
            RedisSession.WithAuthErrors<int>(() => throw new AuthenticationFailedException("AADSTS70043: expired\nmore")));
        Assert.Equal("Entra ID sign-in failed: AADSTS70043: expired", failed.Message);

        var arm = await Assert.ThrowsAsync<AmrException>(() =>
            RedisSession.WithAuthErrors<int>(() => throw new RequestFailedException(403, "Forbidden", "AuthorizationFailed", null)));
        Assert.Contains("403", arm.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("c.eastus.redis.azure.net", 6379, true, "port 10000")]
    [InlineData("c.eastus.redis.azure.net", 10000, false, "require TLS")]
    [InlineData("c.redis.cache.windows.net", 6380, true, "firewall")]
    public void Connection_failures_include_azure_hints(string host, int port, bool tls, string hint)
    {
        var ex = new RedisConnectionException(ConnectionFailureType.UnableToConnect, "It was not possible to connect. To allow this multiplexer to continue retrying...");
        var message = RedisSession.ExplainConnectionFailure(ex, new ConnectionSettings { Host = host, Port = port, Tls = tls, Auth = AuthMode.Entra });
        Assert.Contains(hint, message, StringComparison.Ordinal);
        Assert.DoesNotContain("multiplexer", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(AuthMode.Entra, "data access policy")]
    [InlineData(AuthMode.Key, "access key is wrong")]
    public void Authentication_failures_explain_the_fix(AuthMode auth, string expected)
    {
        var ex = new RedisConnectionException(ConnectionFailureType.AuthenticationFailure, "WRONGPASS invalid username-password pair");
        Assert.Contains(expected, RedisSession.ExplainConnectionFailure(ex, new ConnectionSettings { Host = "h", Auth = auth }), StringComparison.Ordinal);
    }

    [Fact]
    public void Formatting_helpers()
    {
        Assert.Equal("1d 2h 3m", KeyInspector.FormatTtl(new TimeSpan(1, 2, 3, 4)));
        Assert.Equal("2h 0m 5s", KeyInspector.FormatTtl(TimeSpan.FromSeconds(7205)));
        Assert.Equal("1m 30s", KeyInspector.FormatTtl(TimeSpan.FromSeconds(90)));
        Assert.Equal("1.5s", KeyInspector.FormatTtl(TimeSpan.FromMilliseconds(1500)));
        Assert.Equal("512 B", KeyInspector.FormatBytes(512));
        Assert.Equal("1.5 KiB", KeyInspector.FormatBytes(1536));
        Assert.Equal("2 MiB", KeyInspector.FormatBytes(2 * 1024 * 1024));
    }
}
