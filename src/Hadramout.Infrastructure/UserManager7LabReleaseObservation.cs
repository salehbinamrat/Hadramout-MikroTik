namespace Hadramout.Infrastructure;

// Historical read-only evidence, not proof of isolation or activation readiness.
internal sealed record UserManager7LabReleaseObservation(string SystemVersionRaw, RouterOsPackage Package)
{
    internal static UserManager7LabReleaseObservation RequireMatch(RouterOsInventory inventory,
        string expectedSystem, string expectedPackage)
    {
        UserManager7SignedLabEvidence.RequireCompatibleRelease(expectedSystem, expectedPackage);
        if (inventory.Family != RouterOsFamily.V7 ||
            inventory.UserManagerPackage != UserManagerPackageState.InstalledEnabled ||
            NumericRelease(inventory.Version) != expectedSystem)
            throw new InvalidDataException("UM7 observed system release or package state differs.");
        var packages = inventory.Packages.Where(p =>
            string.Equals(p.Name, "user-manager", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (packages.Length != 1 || packages[0].Name != "user-manager" ||
            packages[0].Disabled != false || packages[0].Scheduled != "" ||
            NumericRelease(packages[0].Version) != expectedPackage)
            throw new InvalidDataException("UM7 observed package is absent, changed or not explicitly stable.");
        return new(inventory.Version, packages[0]);
    }

    private static string? NumericRelease(string? raw)
    {
        if (raw is null || RouterOsInventory.ClassifyVersion(raw) != RouterOsFamily.V7)
            return null;
        int separator = raw.IndexOf(' ');
        return separator < 0 ? raw : raw[..separator];
    }
}
