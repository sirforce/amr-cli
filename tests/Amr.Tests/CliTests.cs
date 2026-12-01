using System.Text.Json;
using Amr.Security;

namespace Amr.Tests;

/// <summary>End-to-end tests of the command line, run in-process.</summary>
[Collection("Console")]
public sealed class CliTests : IDisposable
{
    private readonly CliHarness _cli = new();

    public void Dispose() => _cli.Dispose();

    // ---- no server needed -------------------------------------------------------------

    [Fact]
    public async Task Help_lists_options_examples_and_exit_codes()
    {
        var run = await _cli.Run("--help");
        Assert.Equal(0, run.ExitCode);
        Assert.Contains("--credential <method>", run.Stdout, StringComparison.Ordinal);
        Assert.Contains("--all-shards", run.Stdout, StringComparison.Ordinal);
        Assert.Contains("Examples:", run.Stdout, StringComparison.Ordinal);
        Assert.Contains("Exit codes", run.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Version_is_printed()
    {
        var run = await _cli.Run("--version");
        Assert.Equal(0, run.ExitCode);
        Assert.Matches(@"^\d+\.\d+\.\d+", run.Stdout);
    }

    [Theory]
    [InlineData("--bogus")]
    [InlineData("--auth", "magic")]
    [InlineData("--output", "xml")]
    [InlineData("--resp", "4")]
    [InlineData("--port", "notanumber")]
    public async Task Invalid_arguments_exit_with_usage_code(params string[] args)
    {
        var run = await _cli.Run(args);
        Assert.Equal(ExitCodes.Usage, run.ExitCode);
        Assert.Contains("amr --help", run.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("Options:", run.Stdout + run.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Missing_server_is_a_usage_error()
    {
        var run = await _cli.Run("GET", "k");
        Assert.Equal(ExitCodes.Usage, run.ExitCode);
        Assert.Contains("No server specified", run.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Stdin_arg_requires_a_command()
    {
        var run = await _cli.Run("-H", "localhost", "-x");
        Assert.Equal(ExitCodes.Usage, run.ExitCode);
    }

    [Fact]
    public async Task Unknown_profile_is_a_usage_error()
    {
        var run = await _cli.Run("-P", "nope", "PING");
        Assert.Equal(ExitCodes.Usage, run.ExitCode);
        Assert.Contains("amr profile list", run.Stderr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("bash", "complete -o default -o nospace -F _amr_complete amr")]
    [InlineData("zsh", "compdef _amr_complete amr")]
    [InlineData("pwsh", "Register-ArgumentCompleter")]
    [InlineData("fish", "complete -c amr")]
    public async Task Completion_scripts_are_generated(string shell, string expected)
    {
        var run = await _cli.Run("completion", shell);
        Assert.Equal(0, run.ExitCode);
        Assert.Contains(expected, run.Stdout, StringComparison.Ordinal);
        Assert.Contains("[suggest:", run.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Suggest_directive_completes_redis_commands()
    {
        // In-process the executable is the test host, so the line is passed without the leading "amr".
        var commands = await _cli.Run("[suggest:4]", "HGET");
        Assert.True(commands.Lines.Contains("HGETALL"), commands.ToString());
    }

    [Fact]
    public async Task Suggest_directive_completes_option_values()
    {
        var auth = await _cli.Run("[suggest:11]", "amr --auth ");
        Assert.Equal(["auto", "connection-string", "entra", "key", "none"], auth.Lines);
    }

    [Fact]
    public async Task Profile_lifecycle()
    {
        Assert.Equal(0, (await _cli.Run("profile", "add", "dev", "-H", "dev.westus.redis.azure.net", "--credential", "device-code", "--read-only")).ExitCode);
        Assert.Equal(0, (await _cli.Run("profile", "add", "local", "-H", "localhost:6399", "--description", "docker")).ExitCode);

        var list = await _cli.Run("profile", "list", "-o", "text");
        Assert.Contains("dev (default)", list.Stdout, StringComparison.Ordinal);
        Assert.Contains("local", list.Stdout, StringComparison.Ordinal);

        var show = await _cli.Run("profile", "show", "dev");
        using (var doc = JsonDocument.Parse(show.Stdout))
        {
            Assert.Equal("device-code", doc.RootElement.GetProperty("credential").GetString());
            Assert.True(doc.RootElement.GetProperty("readOnly").GetBoolean());
        }

        Assert.Equal(ExitCodes.Usage, (await _cli.Run("profile", "add", "dev", "-H", "x")).ExitCode);
        Assert.Equal(0, (await _cli.Run("profile", "add", "dev", "-H", "x", "--force")).ExitCode);

        Assert.Equal(0, (await _cli.Run("profile", "default", "local")).ExitCode);
        Assert.Equal("local", (await _cli.Run("profile", "default")).Stdout.Trim());

        Assert.Equal(0, (await _cli.Run("profile", "remove", "local")).ExitCode);
        Assert.Equal("", (await _cli.Run("profile", "default")).Stdout.Trim());
        Assert.Equal(ExitCodes.Usage, (await _cli.Run("profile", "remove", "local")).ExitCode);
    }

    [Theory]
    [InlineData("-a", "secret")]
    [InlineData("-c", "localhost,password=secret")]
    public async Task Profiles_refuse_secrets(string option, string value)
    {
        var run = await _cli.Run("profile", "add", "p", "-H", "localhost", option, value);
        Assert.Equal(ExitCodes.Usage, run.ExitCode);
        Assert.False(File.Exists(Path.Combine(_cli.Home, "config.json")));
    }

    [Fact]
    public async Task Profile_keys_go_to_the_secret_store_never_to_config()
    {
        await _cli.Run("profile", "add", "prod", "-H", "prod.eastus.redis.azure.net");
        var set = await _cli.RunWithInput("k3y-from-stdin\n", "profile", "set-key", "prod", "--stdin");
        Assert.Equal(0, set.ExitCode);
        Assert.Equal("k3y-from-stdin", _cli.Secrets.Secrets[SecretNames.ProfileAccessKey("prod")]);

        var config = File.ReadAllText(Path.Combine(_cli.Home, "config.json"));
        Assert.Contains("\"accessKeyInKeychain\": true", config, StringComparison.Ordinal);
        Assert.DoesNotContain("k3y", config, StringComparison.Ordinal);
        Assert.Contains("key in keychain", (await _cli.Run("profile", "list", "-o", "text")).Stdout, StringComparison.Ordinal);

        Assert.Equal(0, (await _cli.Run("profile", "remove-key", "prod")).ExitCode);
        Assert.Empty(_cli.Secrets.Secrets);

        await _cli.RunWithInput("again", "profile", "set-key", "prod", "--stdin");
        await _cli.Run("profile", "remove", "prod");
        Assert.Empty(_cli.Secrets.Secrets);
    }

    [Fact]
    public async Task Set_key_rejects_empty_input_and_unknown_profiles()
    {
        await _cli.Run("profile", "add", "prod", "-H", "h");
        Assert.Equal(ExitCodes.Usage, (await _cli.RunWithInput("  \n", "profile", "set-key", "prod", "--stdin")).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await _cli.RunWithInput("k", "profile", "set-key", "nope", "--stdin")).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await _cli.Run("profile", "set-key", "prod", "--from-azure")).ExitCode);
    }

    [Fact]
    public async Task Azure_clear_cache_succeeds() =>
        Assert.Equal(0, (await _cli.Run("azure", "clear-cache")).ExitCode);

    [Fact]
    public async Task Connection_refused_exits_with_connection_code()
    {
        var run = await _cli.Run("-H", "127.0.0.1", "-p", "1", "--timeout", "2", "PING");
        Assert.Equal(ExitCodes.Connection, run.ExitCode);
        Assert.Contains("Could not connect", run.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("abortConnect", run.Stderr, StringComparison.Ordinal);
    }

    // ---- against a real server --------------------------------------------------------

    private string[] Server(params string[] args)
    {
        var (host, port) = Connection.HostNames.SplitHostPort(TestServers.RequireStandalone());
        return ["-H", host, "-p", (port ?? 6379).ToString(System.Globalization.CultureInfo.InvariantCulture), .. args];
    }

    private readonly string _key = $"amr-cli-test:{Guid.NewGuid():N}";

    [Fact]
    public async Task One_shot_commands_preserve_arguments_with_spaces()
    {
        Assert.Equal(0, (await _cli.Run(Server("SET", _key, "hello world"))).ExitCode);
        var get = await _cli.Run(Server("-o", "raw", "GET", _key));
        Assert.Equal("hello world", get.Stdout.TrimEnd());
        await _cli.Run(Server("DEL", _key));
    }

    [Fact]
    public async Task Output_formats()
    {
        await _cli.Run(Server("RPUSH", _key, "a", "b c"));
        Assert.Equal("1) \"a\"\n2) \"b c\"", (await _cli.Run(Server("-o", "text", "LRANGE", _key, "0", "-1"))).Stdout.TrimEnd());
        Assert.Equal(["a", "b c"], (await _cli.Run(Server("-o", "raw", "LRANGE", _key, "0", "-1"))).Lines);
        Assert.Equal("[\"a\",\"b c\"]", (await _cli.Run(Server("-o", "json", "LRANGE", _key, "0", "-1"))).Stdout.TrimEnd());
        Assert.Equal("(integer) 2", (await _cli.Run(Server("-o", "text", "LLEN", _key))).Stdout.TrimEnd());
        await _cli.Run(Server("DEL", _key));
    }

    [Fact]
    public async Task Redis_errors_exit_1_and_go_to_stderr_or_json()
    {
        var text = await _cli.Run(Server("NOTACOMMAND"));
        Assert.Equal(ExitCodes.CommandError, text.ExitCode);
        Assert.Contains("unknown command", text.Stderr, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("", text.Stdout);

        var json = await _cli.Run(Server("-o", "json", "NOTACOMMAND"));
        Assert.Equal(ExitCodes.CommandError, json.ExitCode);
        Assert.StartsWith("{\"error\":", json.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Negative_numbers_are_arguments_not_options()
    {
        Assert.Equal(0, (await _cli.Run(Server("ZADD", _key, "-1", "m"))).ExitCode);
        Assert.Equal("-1", (await _cli.Run(Server("-o", "raw", "ZSCORE", _key, "m"))).Stdout.TrimEnd());
        await _cli.Run(Server("DEL", _key));
    }

    [Fact]
    public async Task Read_only_blocks_writes_with_exit_4()
    {
        var run = await _cli.Run(Server("--read-only", "SET", _key, "v"));
        Assert.Equal(ExitCodes.Blocked, run.ExitCode);
        Assert.Equal(0, (await _cli.Run(Server("--read-only", "GET", _key))).ExitCode);
    }

    [Fact]
    public async Task Dangerous_commands_need_yes_when_not_interactive()
    {
        var pattern = $"{_key}:nomatch*";
        var blocked = await _cli.Run(Server("KEYS", pattern));
        Assert.Equal(ExitCodes.Blocked, blocked.ExitCode);
        Assert.Contains("--yes", blocked.Stderr, StringComparison.Ordinal);

        Assert.Equal(0, (await _cli.Run(Server("--yes", "KEYS", pattern))).ExitCode);
    }

    [Fact]
    public async Task Stdin_can_be_the_last_argument()
    {
        var payload = "{\"a\": 1,\n \"b\": \"x y\"}";
        Assert.Equal(0, (await _cli.RunWithInput(payload, Server("-x", "SET", _key))).ExitCode);
        Assert.Equal(payload, (await _cli.Run(Server("-o", "raw", "GET", _key))).Stdout.TrimEnd('\n'));
        await _cli.Run(Server("DEL", _key));
    }

    [Fact]
    public async Task Scripts_run_line_by_line_and_report_bad_lines()
    {
        var script = $"# setup\nSET {_key} 1\n\nINCR {_key}\nSET \"broken\nGET {_key}\nDEL {_key}\n";
        var run = await _cli.RunWithInput(script, Server("-o", "raw"));
        Assert.Equal(ExitCodes.Usage, run.ExitCode);
        Assert.Equal(["OK", "2", "2", "1"], run.Lines);
        Assert.Contains("line 5", run.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Script_files_are_supported()
    {
        var file = Path.Combine(_cli.Home, "seed.redis");
        await File.WriteAllTextAsync(file, $"SET {_key} from-file\nGET {_key}\nDEL {_key}\n");
        var run = await _cli.Run(Server("-o", "raw", "-f", file));
        Assert.Equal(["OK", "from-file", "1"], run.Lines);

        Assert.Equal(ExitCodes.Usage, (await _cli.Run(Server("-f", Path.Combine(_cli.Home, "missing.redis")))).ExitCode);
    }

    [Fact]
    public async Task Json_scripts_emit_one_document_per_command()
    {
        var run = await _cli.RunWithInput($"SET {_key} 1\nNOTACOMMAND\nDEL {_key}\n", Server("-o", "json"));
        Assert.Equal(3, run.Lines.Length);
        Assert.All(run.Lines, l => JsonDocument.Parse(l).Dispose());
        Assert.Equal(ExitCodes.CommandError, run.ExitCode);
    }

    [Fact]
    public async Task Repeat_runs_the_command_n_times()
    {
        var run = await _cli.Run(Server("-o", "raw", "--repeat", "3", "INCR", _key));
        Assert.Equal(["1", "2", "3"], run.Lines);
        await _cli.Run(Server("DEL", _key));
    }

    [Fact]
    public async Task All_shards_on_a_standalone_server_shows_one_node()
    {
        var run = await _cli.Run(Server("--all-shards", "-o", "raw", "PING"));
        Assert.Equal(0, run.ExitCode);
        Assert.Single(run.Lines);
        Assert.EndsWith("\tPONG", run.Lines[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Built_in_commands_are_rejected_in_scripts()
    {
        var run = await _cli.RunWithInput(":keys *\n", Server());
        Assert.Equal(ExitCodes.CommandError, run.ExitCode);
        Assert.Contains("interactive mode", run.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Access_key_profiles_authenticate_from_the_secret_store()
    {
        var (host, port) = Connection.HostNames.SplitHostPort(TestServers.RequireStandalone());
        var user = $"amr-test-{Guid.NewGuid():N}"[..20];
        Assert.Equal(0, (await _cli.Run(Server("--yes", "ACL", "SETUSER", user, "on", ">pa55 word", "~*", "+@all"))).ExitCode);
        try
        {
            await _cli.Run("profile", "add", "acl", "-H", $"{host}:{port}", "--user", user, "--auth", "key");
            await _cli.RunWithInput("pa55 word", "profile", "set-key", "acl", "--stdin");
            var whoami = await _cli.Run("-P", "acl", "-o", "raw", "ACL", "WHOAMI");
            Assert.Equal(user, whoami.Stdout.Trim());

            _cli.Secrets.Set(SecretNames.ProfileAccessKey("acl"), "wrong");
            var rejected = await _cli.Run("-P", "acl", "PING");
            Assert.Equal(ExitCodes.Connection, rejected.ExitCode);
            Assert.Contains("rejected", rejected.Stderr, StringComparison.Ordinal);
        }
        finally
        {
            await _cli.Run(Server("--yes", "ACL", "DELUSER", user));
        }
    }
}
