using System.IO;
using TeamForge.Launcher.Core;

namespace TeamForge.Launcher;

internal static class PackagedHostSetup
{
    internal static HostPackagePin Pin => new(
        Path.Combine(AppContext.BaseDirectory, "host-package-inventory.json"),
        RuntimePins.HostPackageInventorySha256, RuntimePins.HostPackageInventorySize, RuntimePins.HostPackageProductVersion);

    internal static string PackageRoot => Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "unity-package", HostPackageInventory.PackageName));
}
