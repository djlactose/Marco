using Marco.Core.Inventory;
using Marco.Core.Model;
using Marco.Core.Wmi;

namespace Marco.Inventory.Collectors;

/// <summary>Network adapters: IP configuration from Win32_NetworkAdapterConfiguration, joined to
/// Win32_NetworkAdapter (by Index) for link speed, attachment and status, and to MSFT_NetAdapter (by GUID, Windows 8+)
/// for the medium. Physical cards without an IP configuration (unplugged, disabled, teamed) are listed after the
/// IP-enabled ones.</summary>
public sealed class NetworkCollector : IInventoryCollector
{
    public string Name => "Network";

    private sealed record Hardware(string? Name, string? Mac, long SpeedBps, string? Bus, string? LinkStatus, string? Guid);

    public async Task CollectAsync(InventoryContext context, Machine machine, CancellationToken ct)
    {
        var session = context.Wmi;
        var rows = await session.QueryAsync(WmiQueryHelpers.CimV2,
            "SELECT Index, Name, Speed, MACAddress, NetEnabled, NetConnectionStatus, PNPDeviceID, GUID FROM Win32_NetworkAdapter", ct);
        var hardware = new Dictionary<int, Hardware>();
        foreach (var a in rows)
        {
            if (a.GetInt("Index") is not { } idx) continue;
            hardware[idx] = new Hardware(a.GetString("Name"), a.GetString("MACAddress"),
                a.GetBool("NetEnabled") == false ? 0 : UsableSpeed(a.GetULong("Speed")),
                DescribeBus(a.GetString("PNPDeviceID")), DescribeLinkStatus(a.GetInt("NetConnectionStatus")), a.GetString("GUID"));
        }

        var mediumByGuid = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in await session.QueryOptionalAsync(
            "SELECT DeviceID, NdisPhysicalMedium, InterfaceType, HardwareInterface, Virtual FROM MSFT_NetAdapter", ct, WmiQueryHelpers.StandardCimV2))
        {
            if (n.GetString("DeviceID") is { } guid && DescribeMedium(n.GetInt("NdisPhysicalMedium"), n.GetInt("InterfaceType"),
                    n.GetBool("HardwareInterface"), n.GetBool("Virtual")) is { } medium)
                mediumByGuid[guid] = medium;
        }
        string? Medium(string? guid, string? name)
            => guid is not null && mediumByGuid.TryGetValue(guid, out var m) ? m : MediumFromName(name);

        var configs = await session.QueryAsync(WmiQueryHelpers.CimV2,
            "SELECT Index, SettingID, Description, MACAddress, IPAddress, IPSubnet, DefaultIPGateway, " +
            "DNSServerSearchOrder, DHCPEnabled FROM Win32_NetworkAdapterConfiguration WHERE IPEnabled = TRUE", ct);

        var list = new List<AdapterInfo>();
        var listed = new HashSet<int>();
        foreach (var c in configs)
        {
            var idx = c.GetInt("Index");
            var hw = idx is { } i && hardware.TryGetValue(i, out var found) ? found : null;
            if (idx is { } used) listed.Add(used);
            var name = hw?.Name ?? c.GetString("Description");
            var adapter = new AdapterInfo
            {
                Name = name,
                Mac = c.GetString("MACAddress"),
                SpeedBps = hw?.SpeedBps ?? 0,
                SubnetMask = First(c.GetStringArray("IPSubnet")),
                Gateway = First(c.GetStringArray("DefaultIPGateway")),
                DhcpEnabled = c.GetBool("DHCPEnabled") ?? false,
                Medium = Medium(c.GetString("SettingID") ?? hw?.Guid, name),
                Bus = hw?.Bus,
                LinkStatus = hw?.LinkStatus,
            };
            foreach (var ip in c.GetStringArray("IPAddress") ?? Array.Empty<string>())
                if (!string.IsNullOrWhiteSpace(ip)) adapter.IpAddresses.Add(ip);
            foreach (var dns in c.GetStringArray("DNSServerSearchOrder") ?? Array.Empty<string>())
                if (!string.IsNullOrWhiteSpace(dns)) adapter.DnsServers.Add(dns);

            list.Add(adapter);

            if (!string.IsNullOrWhiteSpace(adapter.Mac) && !machine.MacAddresses.Contains(adapter.Mac))
                machine.MacAddresses.Add(adapter.Mac);
        }

        // Physical cards with no IP configuration. Their MACs stay out of machine.MacAddresses on purpose: that list
        // drives host identity and Wake-on-LAN, and an unplugged (or docking-station) card must not change either.
        foreach (var (idx, hw) in hardware.OrderBy(h => h.Key))
        {
            if (listed.Contains(idx) || hw.Bus is null) continue;
            list.Add(new AdapterInfo
            {
                Name = hw.Name,
                Mac = hw.Mac,
                SpeedBps = hw.SpeedBps,
                Medium = Medium(hw.Guid, hw.Name),
                Bus = hw.Bus,
                LinkStatus = hw.LinkStatus ?? "No IP configuration",
            });
        }

        machine.Adapters = list;
        machine.RefreshCounts();
    }

    private static string? First(string[]? arr) => arr is { Length: > 0 } ? arr[0] : null;

    // --- pure helpers (unit-tested) ---

    /// <summary>Disconnected Wi-Fi cards report Int64.MaxValue as their speed.</summary>
    public static long UsableSpeed(ulong? bps) => bps is { } s && s < long.MaxValue ? (long)s : 0;

    /// <summary>The bus a physical adapter hangs off, from its plug-and-play ID. Null for software adapters (VPN,
    /// WAN miniports, Hyper-V switches, Bluetooth networking), which keeps them out of the no-IP list.</summary>
    public static string? DescribeBus(string? pnpDeviceId)
    {
        if (pnpDeviceId is null) return null;
        if (pnpDeviceId.StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase)) return "PCI";
        if (pnpDeviceId.StartsWith("USB\\", StringComparison.OrdinalIgnoreCase)) return "USB";
        if (pnpDeviceId.StartsWith("SD\\", StringComparison.OrdinalIgnoreCase)) return "SDIO";
        if (pnpDeviceId.StartsWith("PCMCIA\\", StringComparison.OrdinalIgnoreCase)) return "PC Card";
        return null;
    }

    /// <summary>Win32_NetworkAdapter.NetConnectionStatus.</summary>
    public static string? DescribeLinkStatus(int? status) => status switch
    {
        0 or 7 => "Disconnected",
        1 or 8 or 9 => "Connecting",
        2 => "Connected",
        3 => "Disconnecting",
        4 => "Hardware not present",
        5 => "Disabled",
        6 => "Malfunction",
        _ => null,
    };

    /// <summary>MSFT_NetAdapter: NdisPhysicalMedium where the driver states one, otherwise the IANA interface type.</summary>
    public static string? DescribeMedium(int? physicalMedium, int? interfaceType, bool? hardwareInterface, bool? isVirtual)
    {
        switch (physicalMedium)
        {
            case 1 or 9: return "Wi-Fi";
            case 8: return "Cellular";
            case 10: return "Bluetooth";
        }
        if (isVirtual == true && hardwareInterface != true) return "Virtual";
        if (physicalMedium == 14) return "Ethernet";
        return interfaceType switch
        {
            6 => "Ethernet",
            71 => "Wi-Fi",
            243 or 244 => "Cellular",
            _ => null,
        };
    }

    /// <summary>Best effort for Windows 7, which has no MSFT_NetAdapter. Only the unmistakable names; a plain card
    /// stays null rather than being assumed to be Ethernet.</summary>
    public static string? MediumFromName(string? name)
    {
        if (name is null) return null;
        bool Has(string s) => name.Contains(s, StringComparison.OrdinalIgnoreCase);
        if (Has("WWAN") || Has("Mobile Broadband") || Has("Wireless WAN")) return "Cellular";
        if (Has("Bluetooth")) return "Bluetooth";
        if (Has("Wi-Fi") || Has("WiFi") || Has("802.11") || Has("WLAN") || Has("Wireless")) return "Wi-Fi";
        return Has("Ethernet") || Has("GbE") || Has("Gigabit") ? "Ethernet" : null;
    }
}
