using System.Globalization;
using System.Text.RegularExpressions;
using Marco.Core.Model;

namespace Marco.Inventory.Collectors;

/// <summary>
/// Pure decoding of PCI plug-and-play IDs: which devices are worth listing as cards, what kind they are, and a
/// best guess at whether they are plugged in or built in. Works from class codes and vendor IDs rather than device
/// names, so it behaves the same on every Windows display language.
/// </summary>
public static class PciCards
{
    /// <summary>Six-digit class code (base class, subclass, interface) from the hardware/compatible IDs, e.g.
    /// "PCI\CC_030200" → "030200". Four-digit forms are padded; null when no ID carries one.</summary>
    public static string? ClassCode(IEnumerable<string>? ids)
    {
        string? best = null;
        foreach (var id in ids ?? Array.Empty<string>())
        {
            var m = Regex.Match(id, @"CC_([0-9A-F]{6}|[0-9A-F]{4})(?![0-9A-F])", RegexOptions.IgnoreCase);
            if (!m.Success) continue;
            var code = m.Groups[1].Value.ToUpperInvariant();
            if (code.Length == 6) return code;
            best ??= code + "00";
        }
        return best;
    }

    /// <summary>What to call the device, or null for chipset plumbing (bridges, SMBus, management engine, memory
    /// controllers, sensor hubs…) that would bury the real cards.</summary>
    public static string? DescribeKind(string? classCode, string? name)
    {
        // Pre-USB4 Thunderbolt host controllers use the catch-all "other system peripheral" class.
        if (name is not null && name.Contains("Thunderbolt", StringComparison.OrdinalIgnoreCase)
            && classCode?.StartsWith("0604", StringComparison.Ordinal) != true)
            return "Thunderbolt controller";
        if (classCode is not { Length: 6 }) return null;

        return (classCode[..2], classCode[2..4], classCode[4..]) switch
        {
            ("01", "08", _) => "NVMe drive",
            ("01", "04", _) => "RAID controller",
            ("01", "06", _) => "SATA controller",
            ("01", "07", _) => "SAS controller",
            ("01", _, _) => "Storage controller",
            ("02", "00", _) => "Ethernet",
            ("02", "80", _) => "Network", // Wi-Fi cards use this class, but so do a few others
            ("02", _, _) => "Network",
            ("03", _, _) => "Graphics",
            ("04", "00", _) => "Video capture",
            ("04", "01" or "03", _) => "Sound",
            ("04", _, _) => "Multimedia",
            ("07", "80", _) => null,      // Intel management engine and friends
            ("07", "03", _) => "Modem",
            ("07", _, _) => "Serial / parallel port",
            ("08", "05", _) => "SD card reader",
            ("0C", "00", _) => "FireWire controller",
            ("0C", "03", "40") => "USB4 controller",
            ("0C", "03", "30") => "USB 3 controller",
            ("0C", "03", "20") => "USB 2 controller",
            ("0C", "03", "00" or "10") => "USB 1 controller",
            ("0C", "03", _) => "USB controller",
            ("0C", "04", _) => "Fibre Channel",
            ("0D", "11", _) => "Bluetooth",
            ("0D", _, _) => "Wireless",
            ("12", _, _) => "Accelerator",
            ("FF", _, _) => "Other",
            _ => null,
        };
    }

    /// <summary>The generic "Network" class sharpened to Wi-Fi / Cellular where the device name says so.</summary>
    public static string RefineNetworkKind(string kind, string? name)
        => kind == "Network" && NetworkCollector.MediumFromName(name) is { } medium ? medium : kind;

    /// <summary>On bus 0 these class codes are chipset functions wearing a misleading class (Intel's sensor hub
    /// and AMT serial-over-LAN both claim to be serial ports), so they only count as cards elsewhere.</summary>
    public static bool IsChipsetOnBusZero(string kind, int? bus)
        => bus == 0 && kind is "Serial / parallel port" or "Other";

    public static string? ChipVendorId(string? deviceId) => Match(deviceId, @"VEN_([0-9A-F]{4})");

    /// <summary>Whoever built the card or board the chip sits on: the low half of SUBSYS_xxxxVVVV. Null when zero.</summary>
    public static string? SubsystemVendorId(string? deviceId)
        => Match(deviceId, @"SUBSYS_[0-9A-F]{4}([0-9A-F]{4})") is { } v && v != "0000" ? v : null;

    /// <summary>
    /// Plugged in or built in? Windows does not report it, so this reads the evidence that exists and says "Likely"
    /// when it is an inference. Bus 0 is the chipset/CPU itself. Above that, a board maker's ID that differs from
    /// the PC's maker points to a separate card. Matching IDs prove nothing (Dell sells Dell-branded cards, and
    /// AMD's built-in graphics sit above bus 0 under the board maker's ID), so those stay null rather than guess.
    /// </summary>
    public static string? DescribePlacement(string? deviceId, string kind, int? bus, bool isVirtual,
        string? chassisType, string? systemManufacturer, string? boardManufacturer)
    {
        if (isVirtual) return "Virtual";
        if (bus is null) return null;
        if (bus == 0) return "Built in";
        if (kind == "NVMe drive") return null; // a drive, not a card
        if (string.IsNullOrWhiteSpace(chassisType)) return null; // could be a laptop: no basis for a guess
        if (ExpansionEstimator.IsPortable(chassisType)) return "Likely built in or M.2";

        var chip = ChipVendorId(deviceId);
        // 1022 is AMD's CPU/chipset ID (its graphics are 1002). Those functions carry ASMedia's or the board
        // maker's subsystem ID, which would otherwise look like somebody else's card.
        if (chip == "1022") return "Likely built in";
        // Discrete-only on a desktop: NVIDIA makes no built-in PC graphics, and Intel's built-in graphics are on bus 0.
        if (kind == "Graphics" && chip is "10DE" or "8086" && !IsCompact(chassisType))
            return "Likely plug-in card";

        var maker = SubsystemVendorId(deviceId);
        if (maker is null || maker == chip) return null;
        var own = VendorIdsFor(systemManufacturer).Concat(VendorIdsFor(boardManufacturer)).ToList();
        return own.Count > 0 && !own.Contains(maker) ? "Likely plug-in card" : null;
    }

    private static bool IsCompact(string? chassisType)
        => chassisType is "All in One" or "Mini PC" or "Stick PC" or "Embedded PC" or "Sealed-case PC";

    /// <summary>PCI-SIG vendor IDs the common PC and motherboard makers stamp on their own boards.</summary>
    private static IEnumerable<string> VendorIdsFor(string? manufacturer)
    {
        if (string.IsNullOrWhiteSpace(manufacturer)) return Array.Empty<string>();
        bool Has(string s) => manufacturer.Contains(s, StringComparison.OrdinalIgnoreCase);
        if (Has("Dell") || Has("Alienware")) return new[] { "1028" };
        if (Has("Hewlett") || manufacturer.StartsWith("HP", StringComparison.OrdinalIgnoreCase)) return new[] { "103C", "1590" };
        if (Has("Lenovo")) return new[] { "17AA" };
        if (Has("ASUS")) return new[] { "1043" };
        if (Has("Gigabyte")) return new[] { "1458" };
        if (Has("Micro-Star") || manufacturer.StartsWith("MSI", StringComparison.OrdinalIgnoreCase)) return new[] { "1462" };
        if (Has("ASRock")) return new[] { "1849" };
        if (Has("Acer")) return new[] { "1025" };
        if (Has("Supermicro") || Has("Super Micro")) return new[] { "15D9" };
        if (Has("Fujitsu")) return new[] { "1734", "10CF" };
        return Array.Empty<string>();
    }

    private static string? Match(string? text, string pattern)
    {
        if (text is null) return null;
        var m = Regex.Match(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return m.Success ? m.Groups[1].Value.ToUpper(CultureInfo.InvariantCulture) : null;
    }
}
