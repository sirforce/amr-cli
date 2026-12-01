using Amr.Cli;
using Amr.Commands;
using Amr.Config;
using Amr.Connection;
using Azure.Core;
using StackExchange.Redis;

namespace Amr.Tests;

/// <summary>
/// End-to-end tests against a real server. Set AMR_TEST_REDIS to host:port of a disposable Redis 8
/// (e.g. <c>docker run -d -p 6399:6379 redis:8</c> and <c>AMR_TEST_REDIS=localhost:6399</c>).
/// </summary>
public sealed class IntegrationTests : IAsyncLifetime
{
    private static readonly string? Server = Environment.GetEnvironmentVariable("AMR_TEST_REDIS");
    private readonly string _prefix = $"amr-test:{Guid.NewGuid():N}:";
    private RedisSession? _session;

    public async ValueTask InitializeAsync()
    {
        if (Server is null)
        {
            return;
        }

        var (host, port) = HostNames.SplitHostPort(Server);
        var settings = new ConnectionSettings { Host = host, Port = port ?? 6379, Auth = AuthMode.None };
        _session = await RedisSession.ConnectAsync(settings, new Ui(noColor: true, quiet: true, verbose: false), CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        if (_session is not null)
        {
            await foreach (var key in _session.ScanAsync(_prefix + "*", null, 1000, CancellationToken.None))
            {
                await _session.Database.KeyDeleteAsync(key);
            }

            await _session.DisposeAsync();
        }
    }

    private RedisSession Session
    {
        get
        {
            Assert.SkipWhen(Server is null, "Set AMR_TEST_REDIS=host:port to run integration tests.");
            return _session!;
        }
    }

    private static async Task<RedisResult> Run(CommandRunner runner, string line) =>
        await runner.ExecuteAsync(CommandTokenizer.Tokenize(line).Tokens, CancellationToken.None);

    [Fact]
    public async Task Runs_commands_with_quoted_arguments()
    {
        var runner = new CommandRunner(Session, _ => true);
        await Run(runner, $"SET {_prefix}greeting \"hello world\"");
        Assert.Equal("hello world", (await Run(runner, $"GET {_prefix}greeting")).ToString());
    }

    [Fact]
    public async Task Transactions_queue_and_execute()
    {
        var runner = new CommandRunner(Session, _ => true);
        await Run(runner, "MULTI");
        Assert.True(runner.InTransaction);
        Assert.Equal("QUEUED", (await Run(runner, $"SET {_prefix}tx 1")).ToString());
        await Run(runner, $"INCR {_prefix}tx");
        var results = (RedisResult[])(await Run(runner, "EXEC"))!;
        Assert.Equal(2, (long)results[1]);
        Assert.False(runner.InTransaction);
    }

    [Fact]
    public async Task Select_switches_database()
    {
        var runner = new CommandRunner(Session, _ => true);
        await Run(runner, "SELECT 2");
        Assert.Equal(2, Session.Db);
        await Run(runner, "SELECT 0");
    }

    [Fact]
    public async Task Read_only_mode_blocks_writes()
    {
        var runner = new CommandRunner(Session, _ => true) { ReadOnly = true };
        var ex = await Assert.ThrowsAsync<AmrException>(() => Run(runner, $"SET {_prefix}x 1"));
        Assert.Equal(ExitCodes.Blocked, ex.ExitCode);
    }

    [Fact]
    public async Task Declined_confirmation_blocks_dangerous_commands()
    {
        var runner = new CommandRunner(Session, _ => false);
        await Assert.ThrowsAsync<AmrException>(() => Run(runner, "FLUSHDB"));
    }

    [Fact]
    public async Task Scan_finds_keys_by_pattern_and_type()
    {
        await Session.Database.StringSetAsync(_prefix + "s1", "v");
        await Session.Database.HashSetAsync(_prefix + "h1", "f", "v");

        var all = new List<string>();
        await foreach (var k in Session.ScanAsync(_prefix + "*", null, 100, CancellationToken.None))
        {
            all.Add(k.ToString());
        }

        var hashes = new List<string>();
        await foreach (var k in Session.ScanAsync(_prefix + "*", "hash", 100, CancellationToken.None))
        {
            hashes.Add(k.ToString());
        }

        Assert.Equal(2, all.Count);
        Assert.Equal([_prefix + "h1"], hashes);
    }

    [Fact]
    public async Task Live_catalog_loads_from_server()
    {
        var catalog = await CommandCatalog.LoadFromServerAsync(Session.Database, "test");
        Assert.True(catalog.Count > 200);
        Assert.Equal("CLIENT LIST", catalog.Resolve(["client", "list"])!.Name);
    }

    /// <summary>
    /// Exercises the Entra ID path (Microsoft.Azure.StackExchangeRedis + StackExchange.Redis 3.x): the token's
    /// object id becomes the Redis user name and the token the password. A local ACL user stands in for Azure.
    /// </summary>
    [Fact]
    public async Task Entra_token_authentication_uses_object_id_as_user()
    {
        const string oid = "00000000-0000-0000-0000-00000000a3c1";
        await Session.Database.ExecuteAsync("ACL", "SETUSER", oid, "on", "nopass", "~*", "&*", "+@all");
        try
        {
            var options = new ConfigurationOptions { EndPoints = { Session.Primaries[0].EndPoint } };
            options = await options.ConfigureForAzureWithTokenCredentialAsync(new FakeCredential(oid));
            options.Ssl = false; // the local test server has no TLS; Azure always does
            await using var mux = await ConnectionMultiplexer.ConnectAsync(options);
            var whoami = await mux.GetDatabase().ExecuteAsync("ACL", "WHOAMI");
            Assert.Equal(oid, whoami.ToString());
        }
        finally
        {
            await Session.Database.ExecuteAsync("ACL", "DELUSER", oid);
        }
    }

    private sealed class FakeCredential(string oid) : TokenCredential
    {
        private AccessToken Token() => new(
            HostNamesAndIdentityTests.Jwt($$"""{"oid":"{{oid}}","upn":"test@example.com","exp":{{DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()}}}"""),
            DateTimeOffset.UtcNow.AddHours(1));

        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => Token();

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) => new(Token());
    }
}
