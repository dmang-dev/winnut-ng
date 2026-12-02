using WinNutNg.Nut;

namespace WinNutNg.Nut.Tests;

public class UpsStatusTests
{
    [Fact]
    public void Parses_known_tokens()
    {
        var status = UpsStatus.Parse("OB LB DISCHRG");

        Assert.True(status.Has(UpsStatusCodes.OnBattery));
        Assert.True(status.Has(UpsStatusCodes.LowBattery));
        Assert.True(status.Has(UpsStatusCodes.Discharging));
        Assert.False(status.Has(UpsStatusCodes.Online));
        Assert.Empty(status.UnknownTokens);
    }

    [Fact]
    public void Keeps_unknown_tokens_instead_of_failing()
    {
        // The old client threw on any token missing from its enum and kept stale status.
        var status = UpsStatus.Parse("OL CHRG WAIT");

        Assert.Equal(UpsStatusCodes.Online | UpsStatusCodes.Charging, status.Flags);
        Assert.Equal(["WAIT"], status.UnknownTokens);
        Assert.Equal("OL CHRG WAIT", status.Raw);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Empty_input_gives_empty_status(string? raw)
    {
        Assert.Equal(UpsStatusCodes.None, UpsStatus.Parse(raw).Flags);
    }
}
