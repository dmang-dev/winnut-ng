using WinNutNg.Core.Platform;
using Xunit;

namespace WinNutNg.Core.Tests;

public class SleepNotificationsTests
{
    private const uint Suspend = 0x4;
    private const uint ResumeByUser = 0x7;
    private const uint ResumeAutomatic = 0x12;

    [Fact]
    public void Registers_with_windows_and_reports_each_sleep_and_wake_once()
    {
        var heard = new List<string>();
        using var sut = new SleepNotifications(() => heard.Add("suspend"), () => heard.Add("resume"));

        sut.Notify(ResumeAutomatic);              // no sleep before it: nothing to resume
        sut.Notify(Suspend);
        sut.Notify(Suspend);
        sut.Notify(ResumeAutomatic);              // a wake timer, with nobody at the computer
        sut.Notify(ResumeByUser);                 // then someone touches the keyboard: the same wake
        sut.Notify(Suspend);
        sut.Notify(ResumeByUser);

        Assert.Equal(["suspend", "resume", "suspend", "resume"], heard);
    }
}
