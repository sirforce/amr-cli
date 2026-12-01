using System.Text.Json;
using Amr.Cli;
using Amr.Commands;
using Amr.Config;
using Amr.Connection;

namespace Amr.Tests;

/// <summary>
/// Tests against a Redis Cluster (OSS cluster policy, like Azure Managed Redis "OSS cluster").
/// Set AMR_TEST_REDIS_CLUSTER to one node, e.g. localhost:7101 (see CONTRIBUTING.md for a docker command).
/// </summary>
[Collection("Console")]
public sealed class ClusterTests : IAsyncLifetime
{
    private readonly string _tag = $"amr-cluster-test:{Guid.NewGuid():N}";
    private RedisSession? _session;
    private CliHarness? _cli;

    public async ValueTask InitializeAsync()
    {
        if (TestServers.Cluster is not { } node)
        {
            return;
        }

        var (host, port) = HostNames.SplitHostPort(node);
        _session = await RedisSession.ConnectAsync(
            new ConnectionSettings { Host = host, Port = port ?? 6379, Auth = AuthMode.None },
            new Ui(noColor: true, quiet: true, verbose: false), CancellationToken.None);
        _cli = new CliHarness();
    }

    public async ValueTask DisposeAsync()
    {
        _cli?.Dispose();
        if (_session is not null)
        {
            await foreach (var key in _session.ScanAsync(_tag + "*", null, 1000, CancellationToken.None))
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
            TestServers.RequireCluster();
            return _session!;
        }
    }

    private string[] Cli(params string[] args) => ["-H", TestServers.RequireCluster(), .. args];

    [Fact]
    public void Each_shard_is_counted_once()
    {
        var primaries = Session.Primaries;
        Assert.True(primaries.Count >= 3);
        Assert.Equal(primaries.Count, primaries.Select(p => p.EndPoint.ToString()).Distinct().Count());
    }

    [Fact]
    public async Task Keys_are_routed_to_their_shards()
    {
        var runner = new CommandRunner(Session, _ => true);
        for (var i = 0; i < 50; i++)
        {
            await runner.ExecuteAsync(CommandTokenizer.Tokenize($"SET {_tag}:{i} {i}").Tokens, CancellationToken.None);
        }

        for (var i = 0; i < 50; i += 7)
        {
            var value = await runner.ExecuteAsync(CommandTokenizer.Tokenize($"GET {_tag}:{i}").Tokens, CancellationToken.None);
            Assert.Equal(i.ToString(System.Globalization.CultureInfo.InvariantCulture), value.ToString());
        }

        // Keys spread over more than one shard and SCAN sees each exactly once.
        var keys = new List<string>();
        await foreach (var k in Session.ScanAsync(_tag + ":*", null, 100, CancellationToken.None))
        {
            keys.Add(k.ToString());
        }

        Assert.Equal(50, keys.Count);
        Assert.Equal(50, keys.Distinct().Count());

        var perShard = await runner.ExecuteOnAllShardsAsync(CommandTokenizer.Tokenize("DBSIZE").Tokens, CancellationToken.None);
        Assert.True(perShard.Count(r => (long)r.Result! > 0) > 1);
    }

    [Fact]
    public async Task Hash_tags_allow_multi_key_commands()
    {
        var runner = new CommandRunner(Session, _ => true);
        await runner.ExecuteAsync(CommandTokenizer.Tokenize($"MSET {{{_tag}}}a 1 {{{_tag}}}b 2").Tokens, CancellationToken.None);
        var values = await runner.ExecuteAsync(CommandTokenizer.Tokenize($"MGET {{{_tag}}}a {{{_tag}}}b").Tokens, CancellationToken.None);
        Assert.Equal(2, values.Length);
        await runner.ExecuteAsync(CommandTokenizer.Tokenize($"DEL {{{_tag}}}a {{{_tag}}}b").Tokens, CancellationToken.None);
    }

    [Fact]
    public async Task Cross_slot_commands_report_crossslot()
    {
        TestServers.RequireCluster();
        var run = await _cli!.Run(Cli("MGET", $"{_tag}:a", $"{_tag}:zzz"));
        Assert.Equal(ExitCodes.CommandError, run.ExitCode);
        Assert.Contains("CROSSSLOT", run.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task All_shards_output_has_one_entry_per_shard()
    {
        TestServers.RequireCluster();
        var json = await _cli!.Run(Cli("--all-shards", "-o", "json", "DBSIZE"));
        Assert.Equal(0, json.ExitCode);
        using var doc = JsonDocument.Parse(json.Stdout);
        Assert.Equal(Session.Primaries.Count, doc.RootElement.EnumerateObject().Count());

        var raw = await _cli.Run(Cli("--all-shards", "-o", "raw", "PING"));
        Assert.Equal(Session.Primaries.Count, raw.Lines.Length);
        Assert.All(raw.Lines, l => Assert.EndsWith("\tPONG", l, StringComparison.Ordinal));

        var text = await _cli.Run(Cli("--all-shards", "-o", "text", "PING"));
        Assert.Equal(Session.Primaries.Count, text.Lines.Count(l => l.StartsWith("── ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task All_shards_refuses_connection_state_commands()
    {
        TestServers.RequireCluster();
        var run = await _cli!.Run(Cli("--all-shards", "SELECT", "0"));
        Assert.Equal(ExitCodes.CommandError, run.ExitCode);
    }
}
