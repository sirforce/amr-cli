using Amr.Commands;

namespace Amr.Tests;

public class CommandTokenizerTests
{
    private static string[] Words(string line)
    {
        var result = CommandTokenizer.Tokenize(line);
        Assert.True(result.Success, result.Error);
        return result.Tokens.Select(t => t.Text).ToArray();
    }

    [Fact]
    public void Splits_on_whitespace() =>
        Assert.Equal(["SET", "key", "value"], Words("  SET   key\tvalue  "));

    [Fact]
    public void Double_quotes_keep_spaces() =>
        Assert.Equal(["SET", "greeting", "hello world"], Words("SET greeting \"hello world\""));

    [Fact]
    public void Double_quotes_support_escapes() =>
        Assert.Equal(["a\"b\\c\nd\te"], Words("\"a\\\"b\\\\c\\nd\\te\""));

    [Fact]
    public void Hex_escapes_produce_raw_bytes()
    {
        var token = CommandTokenizer.Tokenize("\"\\x00\\xff\"").Tokens.Single();
        Assert.Equal(new byte[] { 0x00, 0xff }, token.Bytes);
        Assert.False(token.IsText);
    }

    [Fact]
    public void Single_quotes_are_literal_except_escaped_quote() =>
        Assert.Equal(["it's \\n raw"], Words("'it\\'s \\n raw'"));

    [Fact]
    public void Unicode_is_preserved() =>
        Assert.Equal(["SET", "名前", "café 🚀"], Words("SET 名前 \"café 🚀\""));

    [Fact]
    public void Empty_quoted_string_is_an_argument() =>
        Assert.Equal(["SET", "k", ""], Words("SET k \"\""));

    [Fact]
    public void Unbalanced_quote_is_an_error()
    {
        var result = CommandTokenizer.Tokenize("SET k \"oops");
        Assert.False(result.Success);
        Assert.True(result.Unterminated);
    }

    [Fact]
    public void Closing_quote_must_be_followed_by_space()
    {
        var result = CommandTokenizer.Tokenize("SET \"a\"b");
        Assert.False(result.Success);
        Assert.False(result.Unterminated);
    }

    [Fact]
    public void Tokens_report_source_spans()
    {
        var tokens = CommandTokenizer.Tokenize("GET \"my key\"").Tokens;
        Assert.Equal((0, 3), (tokens[0].Start, tokens[0].End));
        Assert.Equal((4, 12), (tokens[1].Start, tokens[1].End));
        Assert.True(tokens[1].Quoted);
    }

    [Theory]
    [InlineData("plain")]
    [InlineData("has space")]
    [InlineData("quote\"inside")]
    [InlineData("new\nline")]
    [InlineData("")]
    public void Quote_round_trips(string value) =>
        Assert.Equal([value], Words(CommandTokenizer.Quote(value)));
}
