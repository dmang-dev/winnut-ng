using WinNutNg.Core.Platform;
using Xunit;
using Xunit.Abstractions;

namespace WinNutNg.Core.Tests;

public class PowerActionsTests(ITestOutputHelper output)
{
    [Fact]
    public void Reads_what_this_computer_offers()
    {
        var capabilities = PowerActions.GetCapabilities();
        output.WriteLine(capabilities.ToString());

        Assert.NotNull(capabilities);
        Assert.True(capabilities.Value.S5); // every Windows computer can switch off: the fields line up
        Assert.True(PowerActions.IsAvailable(PowerAction.Shutdown));
        Assert.Equal(PowerAction.Shutdown, PowerActions.Effective(PowerAction.Shutdown));
    }
}
