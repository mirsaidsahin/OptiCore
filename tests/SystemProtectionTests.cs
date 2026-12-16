using OptiCore.Engine.Modules;

namespace OptiCore.Tests;

public class SystemProtectionTests
{
    [Fact]
    public void Protection_is_detected_only_for_the_listed_drive()
    {
        string[] entries = [@"\\?\Volume{89843866-eaed-404b-8d84-a5394d4c918b}\:(C%3A)"];
        Assert.True(BackupService.ProtectionCovers(entries, "C"));
        Assert.False(BackupService.ProtectionCovers(entries, "D"));
        Assert.False(BackupService.ProtectionCovers([], "C"));
    }
}
