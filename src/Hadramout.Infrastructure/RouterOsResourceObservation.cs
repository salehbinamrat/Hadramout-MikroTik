using System.Globalization;

namespace Hadramout.Infrastructure;

// A single completed resource response, not a continuous performance sample.
public sealed record RouterOsResourceObservation(string Version, RouterOsFamily Family,
    int? CpuPercent, ulong? TotalMemoryBytes, ulong? FreeMemoryBytes, string? Uptime)
{
    public ulong? UsedMemoryBytes => TotalMemoryBytes is ulong total && FreeMemoryBytes is ulong free && free <= total
        ? total - free : null;

    internal static RouterOsResourceObservation Parse(byte[][] words)
    {
        string version = RouterOsInventory.ReadAscii(words, "version", 128, required: true)!;
        var family = RouterOsInventory.ClassifyVersion(version);
        if (family == RouterOsFamily.Unsupported) return new(version, family, null, null, null, null);
        string cpu = RouterOsInventory.ReadAscii(words, "cpu-load", 3, required: true)!;
        string total = RouterOsInventory.ReadAscii(words, "total-memory", 20, required: true)!;
        string free = RouterOsInventory.ReadAscii(words, "free-memory", 20, required: true)!;
        string uptime = RouterOsInventory.ReadAscii(words, "uptime", 64, required: true)!;
        if (!int.TryParse(cpu, NumberStyles.None, CultureInfo.InvariantCulture, out int cpuValue) ||
            cpuValue is < 0 or > 100 ||
            !ulong.TryParse(total, NumberStyles.None, CultureInfo.InvariantCulture, out ulong totalValue) ||
            !ulong.TryParse(free, NumberStyles.None, CultureInfo.InvariantCulture, out ulong freeValue) ||
            totalValue == 0 || freeValue > totalValue ||
            !char.IsAsciiDigit(uptime[0]) ||
            uptime.Any(c => !char.IsAsciiDigit(c) && c is not ('w' or 'd' or 'h' or 'm' or 's' or ':')))
            throw new InvalidDataException("Invalid RouterOS resource observation.");
        // Uptime is preserved as bounded device text, not interpreted as a duration.
        return new(version, family, cpuValue, totalValue, freeValue, uptime);
    }
}
