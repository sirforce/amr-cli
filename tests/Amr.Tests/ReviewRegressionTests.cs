using System.Text;
using System.Text.Json;
using Amr.Cli;
using Amr.Commands;
using Amr.Config;
using Amr.Connection;
using Amr.Output;
using Amr.Security;
using StackExchange.Redis;

namespace Amr.Tests;

/// <summary>Regression tests for findings from the Redis, QA and security reviews (RV-*, QA-*, SEC-*).</summary>
public class SafetyRegressionTests
{
    private static SafetyDecision Check(string line, bool readOnly)
    {
        var words = CommandTokenizer.Tokenize(line).Tokens.Select(t => t.Text).ToList();
        return SafetyPolicy.Evaluate(words, CommandCatalog.Embedded.Resolve(words), readOnly);
    }

    [Theory] // RV-1, SEC-1, QA-1: scripts can write, so read-only mode refuses them
    [InlineData("EVAL \"return redis.call('del',KEYS[1])\" 1 k", "EVAL_RO")]
    [InlineData("EVALSHA abc 0", "EVALSHA_RO")]
    [InlineData("FCALL f 0", "FCALL_RO")]
    public void Read_only_blocks_scripts_that_can_write(string line, string hint)
    {
        var decision = Check(line, readOnly: true);
        Assert.Equal(SafetyVerdict.Block, decision.Verdict);
        Assert.Contains(hint, decision.Reason, StringComparison.Ordinal);
    }

    [Theory] // RV-2, SEC-1, QA-2: side effects without the write flag
    [InlineData("REPLICAOF NO ONE")]
    [InlineData("SAVE")]
    [InlineData("BGSAVE")]
    [InlineData("SLOWLOG RESET")]
    [InlineData("LATENCY RESET")]
    [InlineData("CLIENT NO-EVICT on")]
    [InlineData("MEMORY PURGE")]
    [InlineData("SCRIPT LOAD \"return 1\"")]
    [InlineData("PUBLISH ch msg")]
    [InlineData("FAILOVER")]
    [InlineData("ACL LOAD")]
    [InlineData("MODULE LOAD /x.so")]
    [InlineData("CLUSTER FORGET abc")]
    [InlineData("CONFIG SET maxmemory 1")]
    public void Read_only_is_an_allow_list(string line) =>
        Assert.Equal(SafetyVerdict.Block, Check(line, readOnly: true).Verdict);

    [Theory]
    [InlineData("EVAL_RO \"return 1\" 0")]
    [InlineData("FCALL_RO f 0")]
    [InlineData("INFO memory")]
    [InlineData("CONFIG GET maxmemory")]
    [InlineData("CLIENT LIST")]
    [InlineData("SLOWLOG GET 5")]
    [InlineData("CLUSTER NODES")]
    [InlineData("PING")]
    [InlineData("SUBSCRIBE ch")]
    [InlineData("MULTI")]
    [InlineData("SCAN 0")]
    [InlineData("XREAD STREAMS s 0")]
    [InlineData("OBJECT FREQ k")]
    [InlineData("CLIENT HELP")]
    public void Read_only_still_allows_reads(string line) =>
        Assert.Equal(SafetyVerdict.Allow, Check(line, readOnly: true).Verdict);

    [Theory] // RV-3, QA-2: replication, topology and other admin changes need confirmation
    [InlineData("REPLICAOF 127.0.0.1 1")]
    [InlineData("SLAVEOF 127.0.0.1 1")]
    [InlineData("FAILOVER")]
    [InlineData("CLUSTER FAILOVER")]
    [InlineData("CLUSTER SETSLOT 1 NODE x")]
    [InlineData("MODULE LOAD /x.so")]
    [InlineData("ACL LOAD")]
    [InlineData("SAVE")]
    [InlineData("SLOWLOG RESET")]
    [InlineData("CLIENT NO-EVICT on")]
    [InlineData("LATENCY RESET")]
    public void Administrative_changes_need_confirmation(string line) =>
        Assert.Equal(SafetyVerdict.Confirm, Check(line, readOnly: false).Verdict);

    [Theory]
    [InlineData("CONFIG GET maxmemory")]
    [InlineData("CLIENT LIST")]
    [InlineData("SLOWLOG GET")]
    [InlineData("EVAL \"return 1\" 0")]
    public void Ordinary_admin_reads_and_scripts_run_without_prompting(string line) =>
        Assert.Equal(SafetyVerdict.Allow, Check(line, readOnly: false).Verdict);

    [Theory] // SEC-5: history scrubbing bypasses
    [InlineData("config set masterauth s3cret")]
    [InlineData(":all ACL SETUSER bob on >s3cret")]
    [InlineData("EVAL \"redis.call('ACL','SETUSER','eve','>s3cret')\" 0")]
    [InlineData("SENTINEL SET m auth-pass s3cret")]
    [InlineData("ACL SETUSER bob >pw")]
    [InlineData("hello 3 auth u p")]
    public void Secrets_are_detected_for_history(string line) =>
        Assert.True(SafetyPolicy.ContainsSecret(CommandTokenizer.Tokenize(line).Tokens.Select(t => t.Text).ToList()));
}

public class OutputRegressionTests
{
    private static RedisResult Str(byte[] b) => RedisResult.Create((RedisValue)b, ResultType.BulkString);

    private static RedisResult Str(string s) => RedisResult.Create((RedisValue)s, ResultType.BulkString);

    private static byte[] Raw(RedisResult r, bool escape = false)
    {
        using var stream = new MemoryStream();
        ResultFormatter.WriteRaw(r, stream, escape);
        return stream.ToArray();
    }

    [Fact] // RV-4, QA-4: raw output is byte-exact
    public void Raw_preserves_binary_bytes()
    {
        var bytes = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
        Assert.Equal([.. bytes, (byte)'\n'], Raw(Str(bytes)));
    }

    [Fact]
    public void Raw_keeps_trailing_newlines_empty_values_and_nils()
    {
        Assert.Equal("hello\n\n"u8.ToArray(), Raw(Str("hello\n")));
        Assert.Equal("a\n\n"u8.ToArray(), Raw(RedisResult.Create([Str("a"), Str("")])));
        Assert.Equal("1\n\n\n"u8.ToArray(), Raw(RedisResult.Create([Str("1"), RedisResult.Create(RedisValue.Null), RedisResult.Create(RedisValue.Null)])));
    }

    [Fact] // SEC-3: control characters never reach a terminal raw
    public void Terminal_output_escapes_control_characters()
    {
        const string evil = "A\e]52;c;SGVsbG8=\aB\e[2JC\u009b";
        Assert.Equal("A\\x1b]52;c;SGVsbG8=\\x07B\\x1b[2JC\\x9b", Sanitize.ForTerminal(evil));
        Assert.Equal("line1\nline2\ttab", Sanitize.ForTerminal("line1\nline2\ttab"));
        Assert.Equal("a\\x0ab", Sanitize.ForTerminal("a\nb", keepNewlines: false));
        Assert.DoesNotContain('\e', Encoding.UTF8.GetString(Raw(Str(evil), escape: true)));

        var text = new ResultFormatter(OutputFormat.Text, color: false);
        Assert.DoesNotContain('\e', text.Render(RedisResult.Create((RedisValue)evil, ResultType.SimpleString)));
        Assert.DoesNotContain('\e', text.Render(RedisResult.Create((RedisValue)evil, ResultType.Error)));
        Assert.DoesNotContain('\e', text.RenderError(evil));
        Assert.DoesNotContain('\e', text.Render(Str(evil)));
        Assert.DoesNotContain('\e', Ui.Safe(evil));
    }

    [Fact] // RV-7: verbatim strings drop their format prefix and print as plain text
    public void Verbatim_and_document_replies_print_as_plain_text()
    {
        var text = new ResultFormatter(OutputFormat.Text, color: false);
        var verbatim = RedisResult.Create((RedisValue)"txt:# Server\r\nredis_version:8\r\n", ResultType.VerbatimString);
        Assert.Equal("# Server\nredis_version:8", text.Render(verbatim));
        Assert.Equal("# Server\nredis_version:8", text.RenderPlainText(Str("# Server\r\nredis_version:8\r\n")));
        Assert.Equal("\"# Server\\r\\n\"", text.Render(Str("# Server\r\n")));
    }

    [Fact] // SEC-12: deeply nested replies don't overflow the stack
    public void Deep_nesting_is_cut_off()
    {
        var r = Str("leaf");
        for (var i = 0; i < 500; i++)
        {
            r = RedisResult.Create([r]);
        }

        Assert.Contains("nested too deeply", new ResultFormatter(OutputFormat.Text, false).Render(r), StringComparison.Ordinal);
        Assert.Contains("nested too deeply", new ResultFormatter(OutputFormat.Json, false).Render(r), StringComparison.Ordinal);
        Assert.Contains("nested too deeply", Encoding.UTF8.GetString(Raw(r)), StringComparison.Ordinal);
    }
}

public sealed class SettingsRegressionTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("amr-reg-").FullName;
    private readonly Dictionary<string, string> _env = [];
    private readonly FakeSecretStore _secrets = new();

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private ProfileStore Store => new(Path.Combine(_dir, "config.json"));

    private ConnectionSettings Resolve(CliConnectionOptions o) =>
        new SettingsResolver(n => _env.GetValueOrDefault(n), Store, _secrets).Resolve(o);

    private void Save(string name, ConnectionProfile p, bool isDefault = false) =>
        Store.Save(new AmrConfig { DefaultProfile = isDefault ? name : null, Profiles = { [name] = p } });

    [Fact] // QA-6: an explicit -P beats ambient environment
    public void Explicit_profile_beats_environment()
    {
        Save("prod", new ConnectionProfile { Host = "prod.eastus.redis.azure.net", Auth = AuthMode.Entra });
        _env["AMR_HOST"] = "other.example.com";
        _env["AMR_AUTH"] = "none";
        var s = Resolve(new() { Profile = "prod" });
        Assert.Equal(("prod.eastus.redis.azure.net", AuthMode.Entra), (s.Host, s.Auth));
        Assert.Equal("cli.example.com", Resolve(new() { Profile = "prod", Host = "cli.example.com", Auth = AuthMode.None }).Host);
    }

    [Fact]
    public void Environment_beats_the_implicit_default_profile()
    {
        Save("dev", new ConnectionProfile { Host = "dev.westus.redis.azure.net" }, isDefault: true);
        _env["AMR_HOST"] = "localhost";
        Assert.Equal("localhost", Resolve(new()).Host);
    }

    [Fact] // SEC-6: a stored key is only sent to its profile's server
    public void Stored_key_is_bound_to_the_profile_host()
    {
        Save("prod", new ConnectionProfile { Host = "prod.eastus.redis.azure.net", AccessKeyInKeychain = true });
        _secrets.Set(SecretNames.ProfileAccessKey("prod"), "k");

        var ex = Assert.Throws<AmrException>(() => Resolve(new() { Profile = "prod", Host = "attacker.example.com" }));
        Assert.Contains("refusing to send it", ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, _secrets.Reads);

        Assert.Equal("k", Resolve(new() { Profile = "prod", Host = "PROD.eastus.redis.azure.net" }).AccessKey);
        Assert.Null(Resolve(new() { Profile = "prod", Host = "other.example.com", AskKey = true }).AccessKey);
    }

    [Theory] // SEC-4: credentials default to TLS unless the server is on this machine
    [InlineData("10.0.0.5", AuthMode.Key, true)]
    [InlineData("redis.internal", AuthMode.Entra, true)]
    [InlineData("localhost", AuthMode.Key, false)]
    [InlineData("127.0.0.1", AuthMode.Key, false)]
    [InlineData("::1", AuthMode.Key, false)]
    [InlineData("redis.internal", AuthMode.None, false)]
    [InlineData("c.eastus.redis.azure.net", AuthMode.None, true)]
    public void Tls_default_follows_credentials(string host, AuthMode auth, bool tls) =>
        Assert.Equal(tls, HostNames.DefaultTls(host, auth));

    [Fact]
    public void Tls_default_applies_to_resolved_settings()
    {
        Assert.True(Resolve(new() { Host = "10.0.0.5", AccessKey = "k" }).Tls);
        Assert.False(Resolve(new() { Host = "10.0.0.5", AccessKey = "k", Tls = false }).Tls);
        Assert.False(Resolve(new() { Host = "localhost", AccessKey = "k" }).Tls);
    }

    [Fact] // QA-19: environment-variable keys are only required when they are used
    public void Profile_key_env_is_read_lazily()
    {
        Save("ci", new ConnectionProfile { Host = "ci.eastus.redis.azure.net", AccessKeyEnv = "CI_KEY" });
        Assert.Equal(AuthMode.Key, Resolve(new() { Profile = "ci", AskKey = true }).Auth);
        Assert.Equal(AuthMode.Entra, Resolve(new() { Profile = "ci", Auth = AuthMode.Entra }).Auth);
        var ex = Assert.Throws<AmrException>(() => Resolve(new() { Profile = "ci" }));
        Assert.Contains("CI_KEY", ex.Message, StringComparison.Ordinal);
        _env["CI_KEY"] = "k";
        Assert.Equal("k", Resolve(new() { Profile = "ci" }).AccessKey);
    }

    [Fact] // QA-14: protocol and timeout are saved in profiles
    public void Profiles_carry_protocol_and_timeout()
    {
        Save("p", new ConnectionProfile { Host = "localhost", Resp = 3, TimeoutSeconds = 40 });
        var s = Resolve(new() { Profile = "p" });
        Assert.Equal(RedisProtocol.Resp3, s.Protocol);
        Assert.Equal(TimeSpan.FromSeconds(40), s.Timeout);
        Assert.Equal(TimeSpan.FromSeconds(5), Resolve(new() { Profile = "p", TimeoutSeconds = 5 }).Timeout);
    }

    [Fact] // SEC-10: distinct names never share a secret file
    public void Translate_redis_cli_host_flag()
    {
        Assert.Equal(["-H", "localhost", "PING"], CliApp.TranslateRedisCliHost(["-h", "localhost", "PING"]));
        Assert.Equal(["-h"], CliApp.TranslateRedisCliHost(["-h"]));
        Assert.Equal(["-h", "--verbose"], CliApp.TranslateRedisCliHost(["-h", "--verbose"]));
        Assert.Equal(["--", "-h", "x"], CliApp.TranslateRedisCliHost(["--", "-h", "x"]));
    }
}

/// <summary>Command-line behaviour from the QA review (no server needed unless noted).</summary>
[Collection("Console")]
public sealed class CliRegressionTests : IDisposable
{
    private readonly CliHarness _cli = new();
    private readonly string _key = $"amr-reg:{Guid.NewGuid():N}";

    public void Dispose() => _cli.Dispose();

    private static string[] Server(params string[] args)
    {
        var (host, port) = HostNames.SplitHostPort(TestServers.RequireStandalone());
        return ["-H", host, "-p", (port ?? 6379).ToString(System.Globalization.CultureInfo.InvariantCulture), .. args];
    }

    [Fact] // QA-3: completing a partial option must not crash
    public async Task Completing_a_partial_option_lists_matches()
    {
        var run = await _cli.Run("[suggest:5]", "--cre");
        Assert.Equal(0, run.ExitCode);
        Assert.Contains("--credential", run.Lines);
        Assert.DoesNotContain("/?", run.Lines);
    }

    [Fact] // QA-18: command-name suggestions match by prefix
    public async Task Command_suggestions_match_by_prefix()
    {
        var run = await _cli.Run("[suggest:3]", "pro");
        Assert.Contains("profile", run.Lines);
        Assert.DoesNotContain("CMS.INITBYPROB", run.Lines);
    }

    [Theory] // QA-11, QA-17: friendly validation errors
    [InlineData("'abc' is not valid for --db", "-n", "abc", "PING")]
    [InlineData("--repeat must be a positive number", "--repeat", "0", "PING")]
    [InlineData("Unrecognized option", "--bogus")]
    public async Task Validation_errors_are_friendly_and_go_to_stderr(string expected, params string[] args)
    {
        var run = await _cli.Run(["-H", "localhost", .. args]);
        Assert.Equal(ExitCodes.Usage, run.ExitCode);
        Assert.Contains(expected, run.Stderr, StringComparison.Ordinal);
        Assert.Equal("", run.Stdout);
    }

    [Fact] // QA-16: a missing script file is reported before connecting
    public async Task Missing_file_is_reported_before_connecting()
    {
        var run = await _cli.Run("-H", "127.0.0.1", "-p", "1", "-f", "/nonexistent/x.redis");
        Assert.Equal(ExitCodes.Usage, run.ExitCode);
        Assert.Contains("File not found", run.Stderr, StringComparison.Ordinal);
    }

    [Fact] // QA-5: subcommand help only shows relevant options, with examples
    public async Task Subcommand_help_is_focused()
    {
        var list = await _cli.Run("profile", "list", "--help");
        Assert.DoesNotContain("--host", list.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("<command>", list.Stdout, StringComparison.Ordinal);

        var add = await _cli.Run("profile", "add", "--help");
        Assert.Contains("--host", add.Stdout, StringComparison.Ordinal);
        Assert.Contains("Examples:", add.Stdout, StringComparison.Ordinal);

        var root = await _cli.Run("--help");
        Assert.Contains("amr [options] <redis command>", root.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("/?", root.Stdout, StringComparison.Ordinal);
        Assert.All(root.Stdout.Split('\n').SkipWhile(l => !l.Contains("Running commands", StringComparison.Ordinal)), l => Assert.True(l.Length <= 80, l));
    }

    [Fact] // QA-8, SEC-8/9/10: profile names are validated
    public async Task Profile_names_are_validated()
    {
        foreach (var bad in new[] { "bad name!", "x;touch", "[link=x]y[/]", "../up", "*" })
        {
            Assert.Equal(ExitCodes.Usage, (await _cli.Run("profile", "add", bad, "-H", "localhost")).ExitCode);
        }

        Assert.Equal(0, (await _cli.Run("profile", "add", "ok.name_1-a", "-H", "localhost")).ExitCode);
    }

    [Fact] // QA-7: overwriting a profile keeps or deletes its stored key deliberately
    public async Task Force_overwrite_keeps_key_for_same_server_and_deletes_it_otherwise()
    {
        await _cli.Run("profile", "add", "p", "-H", "a.redis.azure.net");
        await _cli.RunWithInput("k", "profile", "set-key", "p", "--stdin");

        await _cli.Run("profile", "add", "p", "-H", "a.redis.azure.net", "--read-only", "--force");
        Assert.Single(_cli.Secrets.Secrets);
        Assert.Contains("\"accessKeyInKeychain\": true", File.ReadAllText(Path.Combine(_cli.Home, "config.json")), StringComparison.Ordinal);

        await _cli.Run("profile", "add", "p", "-H", "b.redis.azure.net", "--force");
        Assert.Empty(_cli.Secrets.Secrets);
    }

    [Fact] // QA-13, QA-15
    public async Task Profile_list_json_and_quiet_default()
    {
        await _cli.Run("profile", "add", "p", "-H", "localhost", "--read-only");
        using var doc = JsonDocument.Parse((await _cli.Run("profile", "list", "-o", "json")).Stdout);
        var first = doc.RootElement[0];
        Assert.Equal("p", first.GetProperty("name").GetString());
        Assert.True(first.GetProperty("readOnly").GetBoolean());

        await _cli.Run("profile", "default", "--clear");
        var none = await _cli.Run("profile", "default");
        Assert.Equal("", none.Stdout);
        Assert.Contains("No default profile", none.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Logout_and_version()
    {
        Assert.Equal(0, (await _cli.Run("logout")).ExitCode);
        var version = await _cli.Run("--version");
        Assert.DoesNotContain("+", version.Stdout, StringComparison.Ordinal);
    }

    [Fact] // SEC-7: files are owner-only
    public async Task Files_are_created_owner_only()
    {
        await _cli.Run("profile", "add", "p", "-H", "localhost");
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(Path.Combine(_cli.Home, "config.json"));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
        }
    }

    // ---- against a server ---------------------------------------------------------------

    [Fact] // RV-1 end to end
    public async Task Read_only_eval_cannot_delete_data()
    {
        await _cli.Run(Server("SET", _key, "v"));
        var run = await _cli.Run(Server("--read-only", "EVAL", "return redis.call('del',KEYS[1])", "1", _key));
        Assert.Equal(ExitCodes.Blocked, run.ExitCode);
        Assert.Equal("v", (await _cli.Run(Server("--raw", "GET", _key))).Stdout.TrimEnd('\n'));
        Assert.Equal(0, (await _cli.Run(Server("--read-only", "EVAL_RO", "return redis.call('get',KEYS[1])", "1", _key))).ExitCode);
        await _cli.Run(Server("DEL", _key));
    }

    [Fact] // RV-3 end to end (never actually runs REPLICAOF)
    public async Task Replicaof_requires_confirmation()
    {
        var run = await _cli.Run(Server("REPLICAOF", "127.0.0.1", "1"));
        Assert.Equal(ExitCodes.Blocked, run.ExitCode);
        Assert.Contains("--yes", run.Stderr, StringComparison.Ordinal);
    }

    [Fact] // RV-4 end to end
    public async Task Raw_round_trips_binary_values()
    {
        var bytes = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
        Assert.Equal(0, (await _cli.RunWithInput(bytes, Server("-x", "SET", _key))).ExitCode);
        var get = await _cli.Run(Server("--raw", "GET", _key));
        Assert.Equal([.. bytes, (byte)'\n'], get.StdoutBytes);

        await _cli.Run(Server("DEL", _key));
        await _cli.Run(Server("RPUSH", _key, "a", ""));
        Assert.Equal("a\n\n", (await _cli.Run(Server("--raw", "LRANGE", _key, "0", "-1"))).Stdout);
        Assert.Equal("\n\n", (await _cli.Run(Server("--raw", "MGET", _key + "x", _key + "y"))).Stdout);
        await _cli.Run(Server("DEL", _key));
    }

    [Fact] // RV-7, RV-8, QA-10: RESP2 by default, INFO as plain text
    public async Task Resp2_is_the_default_and_info_is_plain_text()
    {
        await _cli.Run(Server("HSET", _key, "a", "1"));
        Assert.Equal("[\"a\",\"1\"]", (await _cli.Run(Server("-o", "json", "HGETALL", _key))).Stdout.Trim());
        Assert.Equal("{\"a\":\"1\"}", (await _cli.Run(Server("--resp", "3", "-o", "json", "HGETALL", _key))).Stdout.Trim());

        var info = await _cli.Run(Server("-o", "text", "INFO", "server"));
        Assert.StartsWith("# Server\n", info.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("txt:", info.Stdout, StringComparison.Ordinal);
        var info3 = await _cli.Run(Server("--resp", "3", "-o", "text", "INFO", "server"));
        Assert.StartsWith("# Server\n", info3.Stdout, StringComparison.Ordinal);
        await _cli.Run(Server("DEL", _key));
    }

    [Fact] // RV-10
    public async Task Select_validates_the_database()
    {
        Assert.Equal(ExitCodes.CommandError, (await _cli.Run(Server("SELECT", "99"))).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await _cli.Run(Server("-n", "99", "PING"))).ExitCode);
        Assert.Equal(0, (await _cli.Run(Server("-n", "1", "PING"))).ExitCode);
    }

    [Fact] // RV-11
    public async Task Queue_time_errors_abort_the_transaction()
    {
        var run = await _cli.RunWithInput($"MULTI\nSET {_key}\nSET {_key} ok\nEXEC\nEXISTS {_key}\n", Server("-o", "raw"));
        Assert.Contains("wrong number of arguments", run.Stderr, StringComparison.Ordinal);
        Assert.Contains("EXECABORT", run.Stderr, StringComparison.Ordinal);
        Assert.Equal("0", run.Lines[^1]);
    }

    [Fact] // SEC-3 end to end
    public async Task Stored_escape_sequences_are_not_emitted_in_text_mode()
    {
        await _cli.Run(Server("SET", _key, "A\e]52;c;SGVsbG8=\aB"));
        var text = await _cli.Run(Server("-o", "text", "GET", _key));
        Assert.DoesNotContain('\e', text.Stdout);
        await _cli.Run(Server("DEL", _key));
    }

    [Fact] // QA-9: redis-cli style -h host, -r repeat and --raw
    public async Task Redis_cli_flags_work()
    {
        var (host, port) = HostNames.SplitHostPort(TestServers.RequireStandalone());
        var run = await _cli.Run("-h", host, "-p", $"{port ?? 6379}", "-r", "2", "--raw", "PING");
        Assert.Equal(["PONG", "PONG"], run.Lines);
    }
}

/// <summary>Session-level behaviour from the reviews that needs a real server.</summary>
[Collection("Console")]
public sealed class SessionRegressionTests : IAsyncLifetime
{
    private readonly string _key = $"amr-sess:{Guid.NewGuid():N}";
    private RedisSession? _session;

    public async ValueTask InitializeAsync()
    {
        if (TestServers.Standalone is { } server)
        {
            _session = await Connect(server, null, null);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_session is not null)
        {
            await _session.Database.KeyDeleteAsync(_key);
            await _session.DisposeAsync();
        }
    }

    private static async Task<RedisSession> Connect(string server, string? user, string? key)
    {
        var (host, port) = HostNames.SplitHostPort(server);
        var settings = new ConnectionSettings
        {
            Host = host, Port = port ?? 6379, Auth = key is null ? AuthMode.None : AuthMode.Key, User = user, AccessKey = key,
        };
        return await RedisSession.ConnectAsync(settings, new Ui(noColor: true, quiet: true, verbose: false), CancellationToken.None);
    }

    private RedisSession Session
    {
        get
        {
            TestServers.RequireStandalone();
            return _session!;
        }
    }

    [Fact] // RV-6: a cancelled BLPOP must not consume data afterwards
    public async Task Cancelled_blocking_command_does_not_consume_later_data()
    {
        var runner = new CommandRunner(Session, _ => true);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            runner.ExecuteAsync(CommandTokenizer.Tokenize($"BLPOP {_key} 0").Tokens, cts.Token));

        await Task.Delay(300);
        await Session.Database.ListRightPushAsync(_key, "item");
        await Task.Delay(300);
        Assert.Equal(1, await Session.Database.ListLengthAsync(_key));
    }

    [Fact]
    public async Task Blocking_command_returns_on_timeout_and_on_data()
    {
        var runner = new CommandRunner(Session, _ => true);
        var timedOut = await runner.ExecuteAsync(CommandTokenizer.Tokenize($"BLPOP {_key} 1").Tokens, CancellationToken.None);
        Assert.True(timedOut.IsNull);

        await Session.Database.ListRightPushAsync(_key, "x");
        var popped = (RedisResult[])(await runner.ExecuteAsync(CommandTokenizer.Tokenize($"BLPOP {_key} 1").Tokens, CancellationToken.None))!;
        Assert.Equal("x", popped[1].ToString());
    }

    [Fact] // RV-5: cancellation stops a script before the next command
    public async Task Cancelled_scripts_stop_sending_commands()
    {
        var host = new CommandHost(Session, new Ui(true, true, false), OutputFormat.Raw, readOnly: false, assumeYes: true, interactive: false);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await CliApp.RunScriptAsync(host, new StringReader($"INCR {_key}\nINCR {_key}\n"), cts.Token);
        Assert.False(await Session.Database.KeyExistsAsync(_key));
    }

    [Fact] // SEC-2: a reconnect that comes back as another user stops the session
    public async Task Identity_change_after_reconnect_stops_commands()
    {
        var user = $"amr-sess-{Guid.NewGuid():N}"[..22];
        await Session.Database.ExecuteAsync("ACL", "SETUSER", user, "on", ">pw1", "~*", "+@all");
        try
        {
            await using var alice = await Connect(TestServers.Standalone!, user, "pw1");
            var runner = new CommandRunner(alice, _ => true);
            Assert.Equal(user, (await runner.ExecuteAsync(CommandTokenizer.Tokenize("ACL WHOAMI").Tokens, CancellationToken.None)).ToString());

            // Change the password and drop the connection; the client reconnects with the stale password.
            await Session.Database.ExecuteAsync("ACL", "SETUSER", user, "resetpass", ">pw2");
            await Session.Database.ExecuteAsync("CLIENT", "KILL", "USER", user);

            AmrException? stopped = null;
            for (var i = 0; i < 50 && stopped is null; i++)
            {
                await Task.Delay(200);
                try
                {
                    await runner.ExecuteAsync(CommandTokenizer.Tokenize("PING").Tokens, CancellationToken.None);
                }
                catch (AmrException ex)
                {
                    stopped = ex;
                }
                catch (RedisException)
                {
                    // Still reconnecting.
                }
            }

            Assert.NotNull(stopped);
            Assert.Contains("After reconnecting", stopped.Message, StringComparison.Ordinal);
        }
        finally
        {
            await Session.Database.ExecuteAsync("ACL", "DELUSER", user);
        }
    }

    [Fact] // SEC-2: wrong password is refused even when the default user needs none
    public async Task Wrong_password_is_refused()
    {
        var user = $"amr-sess-{Guid.NewGuid():N}"[..22];
        await Session.Database.ExecuteAsync("ACL", "SETUSER", user, "on", ">right", "~*", "+@all");
        try
        {
            var ex = await Assert.ThrowsAsync<AmrException>(() => Connect(TestServers.Standalone!, user, "wrong"));
            Assert.Equal(ExitCodes.Connection, ex.ExitCode);
        }
        finally
        {
            await Session.Database.ExecuteAsync("ACL", "DELUSER", user);
        }
    }
}

/// <summary>Cluster behaviour from the Redis review (RV-9, RV-10).</summary>
[Collection("Console")]
public sealed class ClusterRegressionTests : IDisposable
{
    private readonly CliHarness _cli = new();

    public void Dispose() => _cli.Dispose();

    [Fact]
    public async Task Keyless_commands_are_pinned_and_explained()
    {
        var node = TestServers.RequireCluster();
        var counts = new HashSet<string>();
        for (var i = 0; i < 4; i++)
        {
            var run = await _cli.Run("-H", node, "--raw", "DBSIZE");
            counts.Add(run.Stdout.Trim());
            Assert.Contains("--all-shards", run.Stderr, StringComparison.Ordinal);
        }

        Assert.Single(counts);
    }

    [Fact]
    public async Task Select_is_refused_on_a_cluster()
    {
        var node = TestServers.RequireCluster();
        var run = await _cli.Run("-H", node, "SELECT", "1");
        Assert.Equal(ExitCodes.CommandError, run.ExitCode);
        Assert.Contains("cluster mode", run.Stderr, StringComparison.Ordinal);
    }
}
