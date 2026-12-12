using Dryline.Platform;
using Windows.ApplicationModel;
using Xunit;

namespace Dryline.Platform.Tests;

public sealed class DistributionTests
{
    [Fact]
    public async Task ManualUpdatesDoNotSwitchBetweenStoreGitHubAndInstaller()
    {
        var github = new WindowsDistribution(UpdateChannel.GitHub);
        var store = new WindowsDistribution(UpdateChannel.Store);
        Assert.Equal("https://github.com/issacsmit/Dryline/releases", github.UpdateTarget!.AbsoluteUri);
        Assert.Equal("ms-windows-store", store.UpdateTarget!.Scheme);
        Assert.Equal(PackageUpdateAvailability.Unknown, await store.CheckInstallerAsync());
        Assert.Equal(PackageUpdateAvailability.Unknown, await github.CheckInstallerAsync());
        var uri = new Uri("https://example.invalid/channel/Dryline.appinstaller");
        var installer = WindowsDistribution.ForInstaller(uri);
        Assert.Equal(UpdateChannel.AppInstaller, installer.Channel);
        Assert.Equal(uri, installer.UpdateTarget);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("file:///C:/Dryline.appinstaller")]
    [InlineData("http://example.invalid/Dryline.appinstaller")]
    [InlineData("https://account@example.invalid/Dryline.appinstaller")]
    [InlineData("https://example.invalid/Dryline.appinstaller#fragment")]
    public void NoFallbackForUnmanagedPackageOrUnsafeFeed(string? source)
    {
        var unmanaged = WindowsDistribution.ForInstaller(source is null ? null : new Uri(source));
        Assert.Equal(UpdateChannel.Unmanaged, unmanaged.Channel);
        Assert.Null(unmanaged.UpdateTarget);
    }
}
