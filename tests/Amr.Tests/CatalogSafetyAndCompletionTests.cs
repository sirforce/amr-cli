using Amr.Commands;
using Amr.Repl;

namespace Amr.Tests;

public class CatalogTests
{
    private static CommandCatalog Catalog => CommandCatalog.Embedded;

    [Fact]
    public void Embedded_catalog_includes_core_and_module_commands()
    {
        Assert.True(Catalog.Count > 500);
        Assert.NotNull(Catalog.Find("GET"));
        Assert.NotNull(Catalog.Find("json.set"));
        Assert.NotNull(Catalog.Find("FT.SEARCH"));
    }

    [Fact]
    public void Resolves_subcommands()
    {
        Assert.Equal("CONFIG GET", Catalog.Resolve(["config", "get", "maxmemory"])!.Name);
        Assert.Equal("GET", Catalog.Resolve(["get", "k"])!.Name);
        Assert.True(Catalog.Find("CLIENT")!.IsContainer);
    }

    [Fact]
    public void Syntax_uses_redis_documentation_notation()
    {
        var set = Catalog.Find("SET")!;
        Assert.StartsWith("key value", set.Syntax, StringComparison.Ordinal);
        Assert.Contains("[EX seconds", set.Syntax, StringComparison.Ordinal);
        Assert.Contains("EX", set.Tokens);
    }

    [Theory]
    [InlineData("GET", 1, 2, true)]
    [InlineData("GET", 0, 2, false)]
    [InlineData("SET", 2, 3, false)]
    [InlineData("MSET", 3, 5, true)]
    [InlineData("MSET", 2, 5, false)]
    [InlineData("DEL", 4, 5, true)]
    public void Knows_key_positions(string command, int index, int total, bool isKey) =>
        Assert.Equal(isKey, Catalog.Find(command)!.IsKeyPosition(index, total));

    [Fact]
    public void Key_arguments_become_redis_keys_for_cluster_routing()
    {
        var tokens = CommandTokenizer.Tokenize("MSET a 1 b 2").Tokens;
        var args = CommandRunner.BuildArguments(tokens, Catalog.Find("MSET"));
        Assert.IsType<StackExchange.Redis.RedisKey>(args[0]);
        Assert.IsType<StackExchange.Redis.RedisValue>(args[1]);
        Assert.IsType<StackExchange.Redis.RedisKey>(args[2]);
    }
}

public class SafetyPolicyTests
{
    private static SafetyDecision Check(string line, bool readOnly = false)
    {
        var words = CommandTokenizer.Tokenize(line).Tokens.Select(t => t.Text).ToList();
        return SafetyPolicy.Evaluate(words, CommandCatalog.Embedded.Resolve(words), readOnly);
    }

    [Theory]
    [InlineData("FLUSHALL")]
    [InlineData("flushdb ASYNC")]
    [InlineData("KEYS *")]
    [InlineData("CONFIG SET maxmemory 1gb")]
    public void Dangerous_commands_need_confirmation(string line) =>
        Assert.Equal(SafetyVerdict.Confirm, Check(line).Verdict);

    [Theory]
    [InlineData("GET k")]
    [InlineData("CONFIG GET maxmemory")]
    [InlineData("SET k v")]
    public void Ordinary_commands_are_allowed(string line) =>
        Assert.Equal(SafetyVerdict.Allow, Check(line).Verdict);

    [Theory]
    [InlineData("SET k v")]
    [InlineData("DEL k")]
    [InlineData("JSON.SET k $ 1")]
    [InlineData("FLUSHALL")]
    [InlineData("NOTACOMMAND x")]
    public void Read_only_blocks_writes_and_unknown_commands(string line) =>
        Assert.Equal(SafetyVerdict.Block, Check(line, readOnly: true).Verdict);

    [Theory]
    [InlineData("GET k")]
    [InlineData("HGETALL h")]
    [InlineData("INFO memory")]
    [InlineData("CONFIG GET maxmemory")]
    public void Read_only_allows_reads(string line) =>
        Assert.Equal(SafetyVerdict.Allow, Check(line, readOnly: true).Verdict);

    [Fact]
    public void Read_only_still_allows_keys_after_confirmation() =>
        Assert.Equal(SafetyVerdict.Confirm, Check("KEYS *", readOnly: true).Verdict);

    [Theory]
    [InlineData("AUTH secret", true)]
    [InlineData("auth user secret", true)]
    [InlineData("HELLO 3 AUTH user secret", true)]
    [InlineData("HELLO 3", false)]
    [InlineData("ACL SETUSER bob >pw", true)]
    [InlineData("CONFIG SET requirepass x", true)]
    [InlineData("GET auth", false)]
    public void Detects_secrets_for_history(string line, bool secret) =>
        Assert.Equal(secret, SafetyPolicy.ContainsSecret(line.Split(' ')));
}

public class CompletionEngineTests
{
    private static readonly string[] Keys = ["user:1", "user:2", "user name", "session:9"];

    private static CompletionEngine Engine() => new(
        () => CommandCatalog.Embedded,
        (prefix, _) => Task.FromResult<IReadOnlyList<string>>(Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray()));

    private static async Task<CompletionResult> Complete(string text, bool keys = true) =>
        await Engine().CompleteAsync(text, text.Length, keys, CancellationToken.None);

    [Fact]
    public async Task Completes_command_names_in_the_users_case()
    {
        var upper = await Complete("HGETA");
        Assert.Contains(upper.Items, i => i.Text == "HGETALL");

        var lower = await Complete("hgeta");
        Assert.Contains(lower.Items, i => i.Text == "hgetall");
        Assert.Equal((0, 5), (lower.Start, lower.Length));
    }

    [Fact]
    public async Task Command_completion_carries_syntax_and_summary()
    {
        var item = (await Complete("SET")).Items.First(i => i.Display == "SET");
        Assert.Contains("SET key value", item.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Completes_subcommands()
    {
        var result = await Complete("CONFIG G");
        Assert.Contains(result.Items, i => i.Text == "GET");
        Assert.DoesNotContain(result.Items, i => i.Text == "SET");
    }

    [Fact]
    public async Task Completes_keywords_after_arguments()
    {
        var result = await Complete("SET k v E");
        Assert.Contains(result.Items, i => i.Text == "EX" && i.Kind == CompletionKind.Keyword);
        Assert.Contains(result.Items, i => i.Text == "EXAT");
    }

    [Fact]
    public async Task Completes_keys_at_key_positions_and_quotes_when_needed()
    {
        var result = await Complete("GET user");
        Assert.Equal(["user:1", "user:2", "\"user name\""], result.Items.Select(i => i.Text).ToArray());
        Assert.All(result.Items, i => Assert.Equal(CompletionKind.Key, i.Kind));
    }

    [Fact]
    public async Task Does_not_scan_keys_unless_requested()
    {
        var result = await Complete("GET user", keys: false);
        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task Completes_built_in_commands_and_their_values()
    {
        Assert.Contains((await Complete(":ou")).Items, i => i.Text == ":output");
        Assert.Equal(["json"], (await Complete(":output j")).Items.Select(i => i.Text).ToArray());
    }

    [Fact]
    public void Locates_the_word_under_the_caret()
    {
        var located = CompletionEngine.Locate("GET \"my k", 9)!.Value;
        Assert.Equal((4, 5, "my k", 1), (located.Start, located.Length, located.Prefix, located.Index));
    }

    [Fact]
    public void Highlights_commands_keys_keywords_and_strings()
    {
        var spans = Engine().Highlight("SET mykey \"v\" EX 10");
        Assert.Equal(
            [HighlightKind.Command, HighlightKind.Key, HighlightKind.QuotedText, HighlightKind.Keyword, HighlightKind.Number],
            spans.Select(s => s.Kind).ToArray());
        Assert.Equal(HighlightKind.UnknownCommand, Engine().Highlight("NOPE x")[0].Kind);
    }

    [Fact]
    public void Escapes_glob_characters_for_scan() =>
        Assert.Equal("a\\*b\\?c\\[d\\]", CompletionEngine.EscapeGlob("a*b?c[d]"));
}
