using System.Runtime.InteropServices;
using Windows.ApplicationModel;
using Windows.Management.Deployment;

namespace Dryline.Platform;

public enum UpdateChannel { GitHub, Store, AppInstaller, Unmanaged }

public sealed record WindowsDistribution(UpdateChannel Channel, Uri? InstallerUri = null)
{
    [DllImport("kernel32.dll")]
    private static extern int GetCurrentPackageFullName(ref uint length, nint buffer);

    public static bool IsPackaged
    {
        get
        {
            uint length = 0;
            return GetCurrentPackageFullName(ref length, 0) == 122; // ERROR_INSUFFICIENT_BUFFER
        }
    }

    public static WindowsDistribution Detect()
    {
        if (!IsPackaged) return new(UpdateChannel.GitHub);
        try
        {
            var package = Package.Current;
            if (package.SignatureKind == PackageSignatureKind.Store) return new(UpdateChannel.Store);
            return ForInstaller(package.GetAppInstallerInfo()?.Uri);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            // A sideloaded package without update metadata has no trusted update channel.
            return new(UpdateChannel.Unmanaged);
        }
    }

    internal static WindowsDistribution ForInstaller(Uri? uri) =>
        uri is { IsAbsoluteUri: true, Scheme: "https", UserInfo.Length: 0, Fragment.Length: 0 }
            ? new(UpdateChannel.AppInstaller, uri)
            : new(UpdateChannel.Unmanaged);

    public Uri? UpdateTarget => Channel switch
    {
        UpdateChannel.Store => new("ms-windows-store://downloadsandupdates"),
        UpdateChannel.GitHub => new("https://github.com/issacsmit/Dryline/releases"),
        UpdateChannel.AppInstaller => InstallerUri,
        _ => null
    };

    public async Task<PackageUpdateAvailability> CheckInstallerAsync()
    {
        if (Channel != UpdateChannel.AppInstaller) return PackageUpdateAvailability.Unknown;
        var package = new PackageManager().FindPackageForUser(string.Empty, Package.Current.Id.FullName);
        if (package is null) return PackageUpdateAvailability.Unknown;
        return (await package.CheckUpdateAvailabilityAsync()).Availability;
    }
}
