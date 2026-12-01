using Amr.Config;
using Amr.Output;
using StackExchange.Redis;

namespace Amr.Tests;

public class ResultFormatterTests
{
    private static readonly ResultFormatter Text = new(OutputFormat.Text, color: false);
    private static readonly ResultFormatter Raw = new(OutputFormat.Raw, color: false);
    private static readonly ResultFormatter Json = new(OutputFormat.Json, color: false);

    private static RedisResult Str(string s) => RedisResult.Create((RedisValue)s, ResultType.BulkString);

    private static RedisResult Int(long n) => RedisResult.Create((RedisValue)n, ResultType.Integer);

    [Fact]
    public void Auto_must_be_resolved_first() =>
        Assert.Throws<ArgumentException>(() => new ResultFormatter(OutputFormat.Auto, false));

    [Fact]
    public void Text_matches_redis_cli_for_scalars()
    {
        Assert.Equal("(integer) 42", Text.Render(Int(42)));
        Assert.Equal("(nil)", Text.Render(RedisResult.Create(RedisValue.Null)));
        Assert.Equal("\"hello \\\"world\\\"\\n\"", Text.Render(Str("hello \"world\"\n")));
        Assert.Equal("OK", Text.Render(RedisResult.Create((RedisValue)"OK", ResultType.SimpleString)));
    }

    [Fact]
    public void Text_numbers_and_indents_nested_arrays()
    {
        var nested = RedisResult.Create([Str("a"), RedisResult.Create([Str("b"), Int(2)]), Str("c")]);
        Assert.Equal(
            """
            1) "a"
            2) 1) "b"
               2) (integer) 2
            3) "c"
            """.ReplaceLineEndings("\n"),
            Text.Render(nested));
    }

    [Fact]
    public void Text_pads_indexes_for_ten_or_more_items()
    {
        var items = Enumerable.Range(1, 10).Select(i => Int(i)).ToArray();
        var lines = Text.Render(RedisResult.Create(items)).Split('\n');
        Assert.Equal(" 1) (integer) 1", lines[0]);
        Assert.Equal("10) (integer) 10", lines[9]);
    }

    [Fact]
    public void Text_shows_empty_array() =>
        Assert.Equal("(empty array)", Text.Render(RedisResult.Create(Array.Empty<RedisResult>())));

    [Fact]
    public void Text_renders_maps()
    {
        var map = RedisResult.Create([Str("f1"), Str("v1"), Str("f2"), Int(2)], ResultType.Map);
        Assert.Equal("1# \"f1\" => \"v1\"\n2# \"f2\" => (integer) 2", Text.Render(map));
    }

    [Fact]
    public void Text_escapes_invalid_utf8_as_hex() =>
        Assert.Equal("\"a\\xff\\x00\"", ResultFormatter.QuoteBytes([(byte)'a', 0xff, 0x00]));

    [Fact]
    public void Text_keeps_valid_unicode_readable() =>
        Assert.Equal("\"café 🚀\"", Text.Render(Str("café 🚀")));

    [Fact]
    public void Raw_prints_values_one_per_line()
    {
        var arr = RedisResult.Create([Str("a b"), Int(1), RedisResult.Create([Str("x")])]);
        Assert.Equal("a b\n1\nx", Raw.Render(arr));
        Assert.Equal("", Raw.Render(RedisResult.Create(RedisValue.Null)));
    }

    [Fact]
    public void Json_renders_types()
    {
        Assert.Equal("42", Json.Render(Int(42)));
        Assert.Equal("null", Json.Render(RedisResult.Create(RedisValue.Null)));
        Assert.Equal("[\"a\",1]", Json.Render(RedisResult.Create([Str("a"), Int(1)])));
        Assert.Equal("{\"f\":\"v\"}", Json.Render(RedisResult.Create([Str("f"), Str("v")], ResultType.Map)));
    }

    [Fact]
    public void Json_keeps_text_readable()
    {
        Assert.Equal("\"it's café\"", Json.Render(Str("it's café")));
        Assert.Equal("{\"error\":\"ERR it's bad\"}", Json.RenderError("ERR it's bad"));
    }
}
