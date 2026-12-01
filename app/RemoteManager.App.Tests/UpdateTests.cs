using RemoteManager.Files;
using Xunit;

namespace RemoteManager.Tests;

/// <summary>Parts of the 2.0 updater that only run on a real update.</summary>
public class UpdateTests
{
    [Fact]
    public void MsiCommandQuotesOnlyTheValues()
    {
        string line = SelfUpdate.MsiArguments(@"C:\Temp\SSHManager-Updates\x\SshManagerSetup.msi", @"C:\Users\u\AppData\Local\Programs\SSH Manager", true);
        Assert.Equal(@"/i ""C:\Temp\SSHManager-Updates\x\SshManagerSetup.msi"" /qb /norestart INSTALLDIR=""C:\Users\u\AppData\Local\Programs\SSH Manager"" DESKTOPSHORTCUT=1", line);
        Assert.DoesNotContain("\"INSTALLDIR", line);
    }

    [Fact]
    public void PackagesSpellBetasWithATilde()
    {
        Assert.Equal("2.0.3", SelfUpdate.PackageVersion("2.0.3"));
        Assert.Equal("2.1.0~beta.1", SelfUpdate.PackageVersion("2.1.0-beta.1"));
    }
}
