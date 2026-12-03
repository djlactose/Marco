using Marco.Core.Inventory;
using Marco.Core.Model;
using Marco.Core.Wmi;

namespace Marco.Inventory.Collectors;

/// <summary>
/// The hardware around the box: monitors with their EDID serials (the most-requested missing asset field), GPUs
/// and driver versions, printers (with the TCP/IP port address so a queue can be tied to a discovered printer),
/// USB devices currently attached, PCI/PCIe cards and controllers, battery health, and the ACPI thermal zone where the firmware exposes one.
/// Independent probes; root\WMI needs admin, which remote WMI already implies.
/// </summary>
public sealed class PeripheralsCollector : IInventoryCollector
{
    public string Name => "Peripherals";

    private const string DisplayClassKey = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

    public async Task CollectAsync(InventoryContext context, Machine machine, CancellationToken ct)
    {
        var steps = new CollectorSteps();
        var wmi = context.Wmi;

        // 1. Monitors (EDID via root\WMI).
        await steps.RunAsync("Monitors", async () =>
        {
            var ids = await wmi.QueryAsync(WmiQueryHelpers.Wmi,
                "SELECT InstanceName, Active, ManufacturerName, ProductCodeID, SerialNumberID, UserFriendlyName, YearOfManufacture, WeekOfManufacture FROM WmiMonitorID", ct);
            var sizes = await wmi.QueryOptionalAsync(
                "SELECT InstanceName, MaxHorizontalImageSize, MaxVerticalImageSize FROM WmiMonitorBasicDisplayParams", ct, WmiQueryHelpers.Wmi);
            var sizeByInstance = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in sizes)
            {
                var inst = s.GetString("InstanceName");
                var d = DiagonalInches(s.GetInt("MaxHorizontalImageSize"), s.GetInt("MaxVerticalImageSize"));
                if (inst is not null && d is { } di) sizeByInstance[inst] = di;
            }
            var connections = await wmi.QueryOptionalAsync(
                "SELECT InstanceName, VideoOutputTechnology FROM WmiMonitorConnectionParams", ct, WmiQueryHelpers.Wmi);
            var connectionByInstance = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in connections)
                if (c.GetString("InstanceName") is { } inst && DescribeVideoOutput(c.GetLong("VideoOutputTechnology")) is { } conn)
                    connectionByInstance[inst] = conn;

            var monitors = new List<MonitorEntry>();
            foreach (var r in ids)
            {
                var inst = r.GetString("InstanceName");
                var mfg = DecodeWmiString(r["ManufacturerName"]);
                monitors.Add(new MonitorEntry
                {
                    Manufacturer = MonitorVendorName(mfg),
                    Model = DecodeWmiString(r["UserFriendlyName"]),
                    Serial = DecodeWmiString(r["SerialNumberID"]),
                    ProductCode = DecodeWmiString(r["ProductCodeID"]),
                    Year = r.GetInt("YearOfManufacture") is { } y and > 1990 ? y : null,
                    Week = r.GetInt("WeekOfManufacture") is { } w and > 0 ? w : null,
                    DiagonalInches = inst is not null && sizeByInstance.TryGetValue(inst, out var di) ? di : null,
                    Active = r.GetBool("Active") ?? true,
                    Connection = inst is not null && connectionByInstance.TryGetValue(inst, out var conn) ? conn : null,
                });
            }
            machine.Monitors = monitors;
        });

        // 2. GPUs.
        ct.ThrowIfCancellationRequested();
        await steps.RunAsync("Video controllers", async () =>
        {
            var rows = await wmi.QueryAsync(WmiQueryHelpers.CimV2,
                "SELECT Name, AdapterRAM, DriverVersion, DriverDate, CurrentHorizontalResolution, CurrentVerticalResolution, CurrentRefreshRate FROM Win32_VideoController", ct);
            var gpus = new List<GpuInfo>();
            foreach (var r in rows)
            {
                var name = r.GetString("Name")?.Trim();
                if (string.IsNullOrEmpty(name) || IsVirtualDisplayAdapter(name)) continue; // RDP/session adapters come and go
                var h = r.GetInt("CurrentHorizontalResolution"); var v = r.GetInt("CurrentVerticalResolution"); var hz = r.GetInt("CurrentRefreshRate");
                gpus.Add(new GpuInfo
                {
                    Name = name,
                    VramBytes = (long)(r.GetULong("AdapterRAM") ?? 0),
                    DriverVersion = r.GetString("DriverVersion"),
                    DriverDate = r.GetDateTime("DriverDate"),
                    Resolution = h is > 0 && v is > 0 ? $"{h}x{v}" + (hz is > 0 ? $" @ {hz} Hz" : "") : null,
                });
            }
            machine.Gpus = gpus;

            // AdapterRAM is a 32-bit field and caps at 4 GB; the display class key carries the real size (QWORD),
            // readable over the SMB registry path. Best-effort.
            try
            {
                var keys = context.Registry.EnumerateSubkeys(RegistryRoot.LocalMachine, DisplayClassKey,
                    new[] { "DriverDesc", "HardwareInformation.qwMemorySize" });
                foreach (var k in keys)
                {
                    var desc = RegistryValues.AsString(RegistryValues.Get(k.Values, "DriverDesc"));
                    var qw = RegistryValues.AsLong(RegistryValues.Get(k.Values, "HardwareInformation.qwMemorySize"));
                    if (desc is null || qw is not { } bytes || bytes <= 0) continue;
                    var gpu = gpus.FirstOrDefault(g => string.Equals(g.Name, desc, StringComparison.OrdinalIgnoreCase));
                    if (gpu is not null && bytes > gpu.VramBytes) gpu.VramBytes = bytes;
                }
            }
            catch { /* registry unavailable — keep the 32-bit value */ }
        });

        // 3. Printers.
        ct.ThrowIfCancellationRequested();
        await steps.RunAsync("Printers", async () =>
        {
            var rows = await wmi.QueryAsync(WmiQueryHelpers.CimV2,
                "SELECT Name, Default, PortName, DriverName, Shared, ShareName, Network, Location, PrinterStatus, PrinterState, WorkOffline FROM Win32_Printer", ct);
            var ports = await wmi.QueryOptionalAsync("SELECT Name, HostAddress FROM Win32_TCPIPPrinterPort", ct);
            var hostByPort = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in ports)
                if (p.GetString("Name") is { } pn && p.GetString("HostAddress") is { } ha) hostByPort[pn] = ha;

            // Queue depth: Win32_PrintJob.Name is "<printer>, <job id>"; count per printer. Optional because the
            // class needs the spooler running and is occasionally slow on busy print servers.
            Dictionary<string, int>? jobsByPrinter = null;
            try
            {
                var jobs = await wmi.QueryAsync(WmiQueryHelpers.CimV2, "SELECT Name FROM Win32_PrintJob", ct);
                jobsByPrinter = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var j in jobs)
                {
                    var printer = PrinterNameFromJob(j.GetString("Name"));
                    if (printer is null) continue;
                    jobsByPrinter[printer] = jobsByPrinter.TryGetValue(printer, out var n) ? n + 1 : 1;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (WmiException) { /* spooler stopped or class unavailable: queue depth stays unknown */ }

            var printers = new List<PrinterEntry>();
            foreach (var r in rows)
            {
                var name = r.GetString("Name")?.Trim();
                if (string.IsNullOrEmpty(name) || IsBuiltInVirtualPrinter(name)) continue;
                var port = r.GetString("PortName");
                printers.Add(new PrinterEntry
                {
                    Name = name,
                    IsDefault = r.GetBool("Default") ?? false,
                    PortName = port,
                    DriverName = r.GetString("DriverName"),
                    Shared = r.GetBool("Shared") ?? false,
                    ShareName = r.GetString("ShareName"),
                    IsNetwork = r.GetBool("Network") ?? false,
                    Location = r.GetString("Location"),
                    HostAddress = port is not null && hostByPort.TryGetValue(port, out var host) ? host : null,
                    Status = r.GetBool("WorkOffline") == true ? "Offline" : DescribePrinterStatus(r.GetInt("PrinterStatus")),
                    PrinterState = DescribePrinterState(r.GetInt("PrinterState")),
                    QueuedJobs = jobsByPrinter is null ? null : jobsByPrinter.TryGetValue(name, out var q) ? q : 0,
                });
            }
            machine.Printers = printers.OrderBy(p => !p.IsDefault).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
        });

        // 4. USB devices currently attached (hubs and controllers filtered out).
        ct.ThrowIfCancellationRequested();
        await steps.RunAsync("USB devices", async () =>
        {
            // SELECT * so the query is valid on Windows 7 (no PNPClass property there); the row count is small.
            var rows = await wmi.QueryAsync(WmiQueryHelpers.CimV2,
                "SELECT * FROM Win32_PnPEntity WHERE DeviceID LIKE 'USB\\\\%'", ct);
            var usb = new List<UsbDeviceEntry>();
            foreach (var r in rows)
            {
                var name = r.GetString("Name")?.Trim();
                if (string.IsNullOrEmpty(name) || IsUsbInfrastructure(name, r.GetString("Service"))) continue;
                usb.Add(new UsbDeviceEntry
                {
                    Name = name,
                    Manufacturer = r.GetString("Manufacturer")?.Trim(),
                    PnpClass = r.GetString("PNPClass"),
                    DeviceId = r.GetString("DeviceID"),
                    Status = r.GetString("Status"),
                });
            }
            usb.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            machine.UsbDevices = usb;
        });

        // 5. Cards and controllers (PCI/PCIe).
        ct.ThrowIfCancellationRequested();
        await steps.RunAsync("Cards", async () => machine.Cards = await ReadCardsAsync(wmi, machine, ct));

        // 6. Battery.
        ct.ThrowIfCancellationRequested();
        await steps.RunAsync("Battery", async () =>
        {
            var rows = await wmi.QueryAsync(WmiQueryHelpers.CimV2,
                "SELECT Name, EstimatedChargeRemaining, BatteryStatus FROM Win32_Battery", ct);
            if (rows.Count == 0) { machine.Battery = null; return; }
            var b = rows[0];
            var info = new BatteryInfo
            {
                Name = b.GetString("Name")?.Trim(),
                ChargePercent = b.GetInt("EstimatedChargeRemaining"),
                Status = DescribeBatteryStatus(b.GetInt("BatteryStatus")),
            };
            var full = await wmi.QueryOptionalAsync("SELECT FullChargedCapacity FROM BatteryFullChargedCapacity", ct, WmiQueryHelpers.Wmi);
            var design = await wmi.QueryOptionalAsync("SELECT DesignedCapacity FROM BatteryStaticData", ct, WmiQueryHelpers.Wmi);
            var cycles = await wmi.QueryOptionalAsync("SELECT CycleCount FROM BatteryCycleCount", ct, WmiQueryHelpers.Wmi);
            info.FullChargeCapacityMwh = full.FirstOrDefault()?.GetInt("FullChargedCapacity");
            info.DesignCapacityMwh = design.FirstOrDefault()?.GetInt("DesignedCapacity");
            info.CycleCount = cycles.FirstOrDefault()?.GetInt("CycleCount") is { } c and > 0 ? c : null;
            info.HealthPercent = BatteryHealth(info.FullChargeCapacityMwh, info.DesignCapacityMwh);
            machine.Battery = info;
        });

        // 7. Thermal zone (rarely exposed on desktops — expect "not supported").
        ct.ThrowIfCancellationRequested();
        await steps.RunAsync("Thermal zone", async () =>
        {
            var rows = await wmi.QueryAsync(WmiQueryHelpers.Wmi,
                "SELECT InstanceName, CurrentTemperature FROM MSAcpi_ThermalZoneTemperature", ct);
            int? hottest = null;
            foreach (var r in rows)
            {
                var c = ThermalZoneCelsius(r.GetInt("CurrentTemperature"));
                if (c is { } t && (hottest is null || t > hottest)) hottest = t;
            }
            machine.ThermalTempC = hottest;
        });

        machine.RefreshCounts();
        steps.ThrowIfNothingSucceeded();
    }

    private static readonly string[] CardPropertyKeys =
    {
        "DEVPKEY_Device_BusNumber", "DEVPKEY_Device_Address",
        "DEVPKEY_PciDevice_CurrentLinkSpeed", "DEVPKEY_PciDevice_CurrentLinkWidth",
        "DEVPKEY_PciDevice_MaxLinkSpeed", "DEVPKEY_PciDevice_MaxLinkWidth",
    };

    private static async Task<List<CardEntry>> ReadCardsAsync(IWmiSession wmi, Machine machine, CancellationToken ct)
    {
        // SELECT * for the same Windows 7 reason as the USB query.
        var rows = await wmi.QueryAsync(WmiQueryHelpers.CimV2,
            "SELECT * FROM Win32_PnPEntity WHERE DeviceID LIKE 'PCI\\\\%'", ct);

        var cards = new List<CardEntry>();
        bool readLinks = true, anyLinkRead = false;
        foreach (var r in rows)
        {
            var name = r.GetString("Name")?.Trim();
            var deviceId = r.GetString("DeviceID");
            var classCode = PciCards.ClassCode(r.GetStringArray("CompatibleID"))
                ?? PciCards.ClassCode(r.GetStringArray("HardwareID"));
            if (PciCards.DescribeKind(classCode, name) is not { } kind) continue;

            var card = new CardEntry
            {
                Name = string.IsNullOrEmpty(name) ? "Unknown device" : name,
                Kind = PciCards.RefineNetworkKind(kind, name),
                Manufacturer = r.GetString("Manufacturer")?.Trim(),
                DeviceId = deviceId,
                Status = r.GetString("Status"),
            };

            // Bus position and PCIe link: a method call per device, absent before Windows 10. Bonus data, so a host
            // that cannot answer still gets its card list, and one that stops answering is not asked again.
            if (readLinks && deviceId is not null)
            {
                try
                {
                    var result = await wmi.InvokeOnInstanceAsync(WmiQueryHelpers.CimV2, "Win32_PnPEntity", "DeviceID", deviceId,
                        "GetDeviceProperties", new Dictionary<string, object?> { ["devicePropertyKeys"] = CardPropertyKeys }, ct);
                    ApplyDeviceProperties(card, result);
                    anyLinkRead = true;
                }
                catch (OperationCanceledException) { throw; }
                catch (WmiException wex)
                {
                    if (!anyLinkRead || wex.Kind is WmiFailureKind.Timeout or WmiFailureKind.Unreachable) readLinks = false;
                }
            }

            if (PciCards.IsChipsetOnBusZero(kind, card.BusNumber)) continue;
            card.Placement = PciCards.DescribePlacement(deviceId, kind, card.BusNumber, machine.IsVirtual,
                machine.System.ChassisType, machine.System.Manufacturer, machine.System.MotherboardManufacturer);
            cards.Add(card);
        }

        // A graphics card's HDMI audio is a second function of the same card, not a sound card.
        cards.RemoveAll(c => c.Kind == "Sound" && c.FunctionNumber == 1 && cards.Any(g => g.Kind == "Graphics"
            && g.FunctionNumber == 0 && g.BusNumber == c.BusNumber && g.DeviceNumber == c.DeviceNumber));

        return cards.OrderBy(c => c.Kind, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    // --- pure helpers (unit-tested) ---

    /// <summary>Copy the Win32_PnPEntity.GetDeviceProperties output onto the card. Properties a device does not
    /// have come back as entries without Data.</summary>
    public static void ApplyDeviceProperties(CardEntry card, WmiObject? result)
    {
        if (result?["deviceProperties"] is not WmiObject[] properties) return;
        foreach (var p in properties)
        {
            if (p.GetInt("Data") is not { } value) continue;
            switch (p.GetString("KeyName"))
            {
                case "DEVPKEY_Device_BusNumber": card.BusNumber = value; break;
                case "DEVPKEY_Device_Address": // device number in the high word, function in the low word
                    card.DeviceNumber = (value >> 16) & 0xFFFF;
                    card.FunctionNumber = value & 0xFFFF;
                    break;
                case "DEVPKEY_PciDevice_CurrentLinkSpeed": card.LinkGeneration = value; break;
                case "DEVPKEY_PciDevice_CurrentLinkWidth": card.LinkWidth = value; break;
                case "DEVPKEY_PciDevice_MaxLinkSpeed": card.MaxLinkGeneration = value; break;
                case "DEVPKEY_PciDevice_MaxLinkWidth": card.MaxLinkWidth = value; break;
            }
        }
    }

    /// <summary>WmiMonitorConnectionParams.VideoOutputTechnology (D3DKMDT_VIDEO_OUTPUT_TECHNOLOGY).</summary>
    public static string? DescribeVideoOutput(long? technology) => technology switch
    {
        0 => "VGA",
        1 => "S-Video",
        2 => "Composite",
        3 => "Component",
        4 => "DVI",
        5 => "HDMI",
        6 => "Internal (LVDS)",
        8 => "D-Terminal",
        9 => "SDI",
        10 => "DisplayPort",
        11 => "Internal (eDP)",
        12 => "UDI",
        13 => "Internal (UDI)",
        14 => "SDTV dongle",
        15 => "Miracast (wireless)",
        16 => "Indirect (USB or dock adapter)",
        17 => "Virtual",
        0x80000000L or int.MinValue => "Internal",
        _ => null, // -1 other, -2 uninitialized
    };

    /// <summary>root\WMI monitor strings are uint16 code arrays, zero-terminated.</summary>
    public static string? DecodeWmiString(object? value)
    {
        IEnumerable<int>? codes = value switch
        {
            ushort[] u => u.Select(x => (int)x),
            short[] s => s.Select(x => (int)x),
            int[] i => i,
            uint[] u => u.Select(x => (int)x),
            byte[] b => b.Select(x => (int)x),
            string str => str.Select(c => (int)c),
            _ => null,
        };
        if (codes is null) return null;
        var chars = codes.TakeWhile(c => c != 0).Where(c => c is >= 32 and < 0xFFFF).Select(c => (char)c).ToArray();
        var text = new string(chars).Trim();
        return text.Length == 0 ? null : text;
    }

    /// <summary>EDID three-letter PnP vendor IDs for the common brands; unknown IDs pass through.</summary>
    public static string? MonitorVendorName(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;
        return code.ToUpperInvariant() switch
        {
            "DEL" => "Dell", "SAM" => "Samsung", "LEN" => "Lenovo", "GSM" => "LG", "AUS" => "ASUS", "ACR" => "Acer",
            "BNQ" => "BenQ", "HWP" or "HPN" => "HP", "PHL" => "Philips", "AOC" => "AOC", "VSC" => "ViewSonic",
            "IVM" => "iiyama", "NEC" => "NEC", "SNY" => "Sony", "APP" => "Apple", "MSI" => "MSI", "GBT" => "Gigabyte",
            "EIZ" or "ENC" => "Eizo", "SHP" => "Sharp", "CMN" => "Chimei Innolux", "AUO" => "AU Optronics",
            "BOE" => "BOE", "LGD" => "LG Display", "SDC" => "Samsung Display", "SEC" => "Seiko Epson",
            "HSD" => "HannStar", "MEI" => "Panasonic", "TOS" => "Toshiba", "FUS" => "Fujitsu", "HPQ" => "HP",
            _ => code,
        };
    }

    /// <summary>EDID image size in cm → diagonal inches (one decimal); null when either side is missing.</summary>
    public static double? DiagonalInches(int? widthCm, int? heightCm)
    {
        if (widthCm is not { } w || heightCm is not { } h || w <= 0 || h <= 0) return null;
        return Math.Round(Math.Sqrt((double)w * w + (double)h * h) / 2.54, 1);
    }

    /// <summary>Full-charge capacity as a percentage of design capacity, capped at 100.</summary>
    public static double? BatteryHealth(int? fullMwh, int? designMwh)
    {
        if (fullMwh is not { } f || designMwh is not { } d || f <= 0 || d <= 0) return null;
        return Math.Round(Math.Min(100d, 100d * f / d), 0);
    }

    /// <summary>MSAcpi_ThermalZoneTemperature.CurrentTemperature is tenths of a kelvin.</summary>
    public static int? ThermalZoneCelsius(int? tenthsKelvin)
    {
        if (tenthsKelvin is not { } t || t <= 0) return null;
        var c = t / 10.0 - 273.15;
        return c is > -50 and < 200 ? (int)Math.Round(c) : null;
    }

    public static string? DescribeBatteryStatus(int? status) => status switch
    {
        1 => "Discharging",
        2 => "On AC",
        3 => "Fully charged",
        4 => "Low",
        5 => "Critical",
        6 => "Charging",
        7 => "Charging (high)",
        8 => "Charging (low)",
        9 => "Charging (critical)",
        10 => "Undefined",
        11 => "Partially charged",
        _ => null,
    };

    public static string? DescribePrinterStatus(int? status) => status switch
    {
        1 => "Other", 2 => "Unknown", 3 => "Idle", 4 => "Printing", 5 => "Warming up",
        6 => "Stopped printing", 7 => "Offline", _ => null,
    };

    /// <summary>Win32_Printer.PrinterState flag bits (the spooler's PRINTER_STATUS_* values) as a readable list;
    /// null when zero/unknown.</summary>
    public static string? DescribePrinterState(int? state)
    {
        if (state is not { } s || s == 0) return null;
        var names = new List<string>();
        void F(int bit, string name) { if ((s & bit) != 0) names.Add(name); }
        F(0x1, "Paused"); F(0x2, "Error"); F(0x4, "Pending deletion"); F(0x8, "Paper jam"); F(0x10, "Paper out");
        F(0x20, "Manual feed"); F(0x40, "Paper problem"); F(0x80, "Offline"); F(0x100, "I/O active"); F(0x200, "Busy");
        F(0x400, "Printing"); F(0x800, "Output bin full"); F(0x1000, "Not available"); F(0x2000, "Waiting");
        F(0x4000, "Processing"); F(0x8000, "Initializing"); F(0x10000, "Warming up"); F(0x20000, "Toner low");
        F(0x40000, "No toner"); F(0x80000, "Page punt"); F(0x100000, "User intervention"); F(0x200000, "Out of memory");
        F(0x400000, "Door open"); F(0x800000, "Server unknown"); F(0x1000000, "Power save");
        return names.Count == 0 ? null : string.Join(", ", names);
    }

    /// <summary>Win32_PrintJob.Name is "&lt;printer name&gt;, &lt;job id&gt;"; the printer name may itself contain commas,
    /// so split on the last one.</summary>
    public static string? PrinterNameFromJob(string? jobName)
    {
        if (string.IsNullOrWhiteSpace(jobName)) return null;
        int comma = jobName.LastIndexOf(',');
        if (comma <= 0) return jobName.Trim();
        var tail = jobName[(comma + 1)..].Trim();
        return tail.All(char.IsDigit) ? jobName[..comma].Trim() : jobName.Trim();
    }

    private static readonly string[] BuiltInVirtualPrinters =
    {
        "Microsoft Print to PDF", "Microsoft XPS Document Writer", "Fax", "OneNote", "Send To OneNote",
    };

    public static bool IsBuiltInVirtualPrinter(string name)
        => BuiltInVirtualPrinters.Any(v => name.StartsWith(v, StringComparison.OrdinalIgnoreCase));

    /// <summary>Session-scoped display adapters (RDP, Hyper-V console) that aren't hardware.</summary>
    public static bool IsVirtualDisplayAdapter(string name)
        => name.StartsWith("Microsoft Remote Display Adapter", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("Microsoft Hyper-V Video", StringComparison.OrdinalIgnoreCase)
        || name.Contains("Remote Display", StringComparison.OrdinalIgnoreCase);

    private static readonly string[] UsbInfrastructureNames =
    {
        "Root Hub", "Host Controller", "Composite Device", "Generic USB Hub", "USB Hub", "Generic SuperSpeed USB Hub",
    };

    public static bool IsUsbInfrastructure(string name, string? service)
        => UsbInfrastructureNames.Any(n => name.Contains(n, StringComparison.OrdinalIgnoreCase))
        || service is not null && (service.Equals("usbhub", StringComparison.OrdinalIgnoreCase)
                                   || service.Equals("USBHUB3", StringComparison.OrdinalIgnoreCase)
                                   || service.Equals("usbccgp", StringComparison.OrdinalIgnoreCase)
                                   || service.StartsWith("USBXHCI", StringComparison.OrdinalIgnoreCase)
                                   || service.StartsWith("usbehci", StringComparison.OrdinalIgnoreCase));
}
