using WinNutNg.Nut;

namespace WinNutNg.Nut.Tests;

public class NutTokenizerTests
{
    [Theory]
    [InlineData("VAR ups battery.charge \"100\"", new[] { "VAR", "ups", "battery.charge", "100" })]
    [InlineData("UPS myups \"Rack UPS, row 2\"", new[] { "UPS", "myups", "Rack UPS, row 2" })]
    [InlineData("VAR ups ups.status \"OL CHRG\"", new[] { "VAR", "ups", "ups.status", "OL CHRG" })]
    [InlineData("  BEGIN   LIST  VAR ups ", new[] { "BEGIN", "LIST", "VAR", "ups" })]
    [InlineData("VAR ups x \"\"", new[] { "VAR", "ups", "x", "" })]
    [InlineData("DESC ups x \"say \\\"hi\\\" \\\\ bye\"", new[] { "DESC", "ups", "x", "say \"hi\" \\ bye" })]
    [InlineData("", new string[0])]
    public void Tokenize_splits_quotes_and_unescapes(string line, string[] expected)
    {
        Assert.Equal(expected, NutTokenizer.Tokenize(line));
    }

    [Theory]
    [InlineData("simple")]
    [InlineData("with space")]
    [InlineData("quote\"inside")]
    [InlineData("back\\slash")]
    [InlineData("")]
    [InlineData("p@ss w\\o\"rd ")]
    [InlineData("Ünïcødé ✓")]
    public void Quote_round_trips_through_Tokenize(string value)
    {
        var line = NutTokenizer.BuildCommand("PASSWORD", value);
        var tokens = NutTokenizer.Tokenize(line);
        Assert.Equal(["PASSWORD", value], tokens);
    }

    [Fact]
    public void Quote_leaves_plain_words_alone()
    {
        Assert.Equal("GET VAR ups battery.charge", NutTokenizer.BuildCommand("GET VAR", "ups", "battery.charge"));
    }

    [Theory]
    [InlineData("evil\nLOGOUT")]
    [InlineData("evil\r")]
    public void Quote_rejects_line_breaks(string value)
    {
        Assert.Throws<ArgumentException>(() => NutTokenizer.Quote(value));
    }
}
