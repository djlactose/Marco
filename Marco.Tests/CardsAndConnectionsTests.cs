using Marco.Core.Inventory;
using Marco.Core.Model;
using Marco.Core.Wmi;
using Marco.Export;
using Marco.Export.Diff;
using Marco.Inventory.Collectors;
using Marco.Report;
using Xunit;
using static Marco.Tests.WmiFakeBuilders;

namespace Marco.Tests;

/// <summary>PCI cards, PCIe links, monitor connection types, and network adapter type/status.</summary>
public class CardsAndConnectionsTests
{
    private const string Nvidia = "PCI\\VEN_10DE&DEV_25A9&SUBSYS_0C161028&REV_A1\\4&1&0&0032";
    private const string NvidiaAudio = "PCI\\VEN_10DE&DEV_2291&SUBSYS_0C161028&REV_A1\\4&1&0&0132";
    private const string Realtek = "PCI\\VEN_10EC&DEV_8168&SUBSYS_0C161028&REV_15\\01";
    private const string Sensor = "PCI\\VEN_8086&DEV_51FC&SUBSYS_0C161028&REV_01\\3&90";
    private const string Bridge = "PCI\\VEN_8086&DEV_51B0&SUBSYS_0C161028&REV_01\\3&E8";

    private static InventoryContext Ctx(FakeWmiSession wmi) => new(wmi, new FakeRemoteRegistry());

    private static WmiObject Pci(string name, string id, string classCode)
        => Obj(("Name", name), ("DeviceID", id), ("Status", "OK"),
            ("CompatibleID", new[] { "PCI\\VEN_8086&DEV_0000", $"PCI\\CC_{classCode}&DT_0", $"PCI\\CC_{classCode[..4]}" }));

    /// <summary>The shape Win32_PnPEntity.GetDeviceProperties returns; a null value is an entry with no Data.</summary>
    private static WmiObject Props(int bus, int device, int function, int? gen = null, int? width = null, int? maxGen = null, int? maxWidth = null)
        => Obj(("ReturnValue", 0u), ("deviceProperties", new[]
        {
            Obj(("KeyName", "DEVPKEY_Device_BusNumber"), ("Data", (uint)bus)),
            Obj(("KeyName", "DEVPKEY_Device_Address"), ("Data", (uint)((device << 16) | function))),
            Obj(("KeyName", "DEVPKEY_PciDevice_CurrentLinkSpeed"), ("Data", gen)),
            Obj(("KeyName", "DEVPKEY_PciDevice_CurrentLinkWidth"), ("Data", width)),
            Obj(("KeyName", "DEVPKEY_PciDevice_MaxLinkSpeed"), ("Data", maxGen)),
            Obj(("KeyName", "DEVPKEY_PciDevice_MaxLinkWidth"), ("Data", maxWidth)),
        }));

    private static FakeWmiSession PciHost() => new FakeWmiSession()
        .With("Win32_PnPEntity",
            Pci("NVIDIA GeForce RTX 2050", Nvidia, "030200"),
            Pci("High Definition Audio Controller", NvidiaAudio, "040300"),
            Pci("Realtek PCIe GbE Family Controller", Realtek, "020000"),
            Pci("Intel(R) Integrated Sensor Solution", Sensor, "070000"),
            Pci("PCI Express Root Port", Bridge, "060400"),
            Obj(("Name", "SanDisk Cruzer"), ("DeviceID", "USB\\VID_0781&PID_5567\\4C53"), ("Status", "OK")));

    [Fact]
    public async Task Cards_ListsRealCards_WithLink_AndSkipsChipsetAndUsb()
    {
        var wmi = PciHost();
        wmi.OnInstanceInvoke = id => id switch
        {
            Nvidia => Props(1, 0, 0, 4, 4, 4, 16),
            NvidiaAudio => Props(1, 0, 1, 4, 4, 4, 16),
            Realtek => Props(58, 0, 0, 1, 1, 1, 1),
            Sensor => Props(0, 18, 0),
            _ => throw new InvalidOperationException("asked about filtered device " + id),
        };
        var m = new Machine("10.0.0.1");
        m.System.ChassisType = "Notebook";
        await new PeripheralsCollector().CollectAsync(Ctx(wmi), m, default);

        Assert.Equal(new[] { "Ethernet", "Graphics" }, m.Cards.Select(c => c.Kind));
        var gpu = m.Cards[1];
        Assert.Equal((1, 0, 0), (gpu.BusNumber, gpu.DeviceNumber, gpu.FunctionNumber));
        Assert.Equal("Graphics · PCIe 4.0 x4 (supports 4.0 x16) · Likely built in or M.2", gpu.DetailDisplay);
        Assert.Equal("PCIe 1.0 x1", m.Cards[0].LinkDisplay);
        Assert.Equal("SanDisk Cruzer", Assert.Single(m.UsbDevices).Name);
    }

    [Fact]
    public async Task Cards_OldWindowsWithoutTheMethod_StillListsCards_AndAsksOnlyOnce()
    {
        var wmi = PciHost(); // OnInstanceInvoke unset: NotSupported
        var m = new Machine("10.0.0.1");
        await new PeripheralsCollector().CollectAsync(Ctx(wmi), m, default);

        Assert.Contains(m.Cards, c => c.Name == "NVIDIA GeForce RTX 2050");
        Assert.All(m.Cards, c => { Assert.Null(c.LinkDisplay); Assert.Null(c.Placement); });
        Assert.Equal(1, wmi.InstanceInvokeCount);
    }

    [Fact]
    public async Task Cards_OneDeviceFailing_DoesNotLoseTheOthers_ButATimeoutStops()
    {
        var wmi = PciHost();
        wmi.OnInstanceInvoke = id => id == NvidiaAudio
            ? throw new WmiException(WmiFailureKind.NotSupported, "gone") : Props(5, 0, 0, 3, 1, 3, 1);
        var m = new Machine("10.0.0.1");
        await new PeripheralsCollector().CollectAsync(Ctx(wmi), m, default);
        Assert.Equal("PCIe 3.0 x1", m.Cards.Single(c => c.Kind == "Ethernet").LinkDisplay);

        var slow = PciHost();
        slow.OnInstanceInvoke = id => id == Nvidia ? Props(1, 0, 0) : throw new WmiException(WmiFailureKind.Timeout, "slow");
        await new PeripheralsCollector().CollectAsync(Ctx(slow), new Machine("10.0.0.2"), default);
        Assert.Equal(2, slow.InstanceInvokeCount);
    }

    [Theory]
    [InlineData("030000", null, "Graphics")]
    [InlineData("010802", null, "NVMe drive")]
    [InlineData("0C0340", "USB4(TM) Host Router", "USB4 controller")]
    [InlineData("0C0330", null, "USB 3 controller")]
    [InlineData("088000", "Thunderbolt(TM) Controller - 15EB", "Thunderbolt controller")]
    [InlineData("060400", "Thunderbolt bridge", null)]
    [InlineData("088000", "Intel(R) GNA Scoring Accelerator module", null)]
    [InlineData("0C0500", "SMBus", null)]
    [InlineData("078000", "Management Engine Interface", null)]
    [InlineData(null, "Mystery", null)]
    public void DescribeKind_KeepsCards_DropsPlumbing(string? classCode, string? name, string? expected)
        => Assert.Equal(expected, PciCards.DescribeKind(classCode, name));

    [Fact]
    public void ClassCode_PrefersTheFullForm()
    {
        Assert.Equal("030200", PciCards.ClassCode(new[] { "PCI\\VEN_10DE&DEV_25A9", "PCI\\CC_0302", "PCI\\CC_030200&DT_0" }));
        Assert.Equal("030200", PciCards.ClassCode(new[] { "PCI\\CC_0302" }));
        Assert.Null(PciCards.ClassCode(null));
    }

    [Theory]
    // Bus 0 is the chipset/CPU; laptops never claim a plug-in card; no chassis or bus means no guess.
    [InlineData("VEN_8086&DEV_A7A0&SUBSYS_0C161028", "Graphics", 0, "Mini Tower", "Dell Inc.", "Built in")]
    [InlineData("VEN_10DE&DEV_25A9&SUBSYS_0C161028", "Graphics", 1, "Notebook", "Dell Inc.", "Likely built in or M.2")]
    [InlineData("VEN_10DE&DEV_2504&SUBSYS_0C161028", "Graphics", 1, null, "Dell Inc.", null)]
    [InlineData("VEN_10DE&DEV_2504&SUBSYS_0C161028", "Graphics", null, "Mini Tower", "Dell Inc.", null)]
    // A Dell-branded NVIDIA card in a Dell tower is still a card.
    [InlineData("VEN_10DE&DEV_2504&SUBSYS_0C161028", "Graphics", 1, "Mini Tower", "Dell Inc.", "Likely plug-in card")]
    [InlineData("VEN_10DE&DEV_2504&SUBSYS_0C161028", "Graphics", 1, "All in One", "Dell Inc.", null)]
    // AMD: built-in graphics sit above bus 0 under the board maker's ID, chipset parts under ASMedia's.
    [InlineData("VEN_1002&DEV_1638&SUBSYS_87601043", "Graphics", 8, "Desktop", "ASUSTeK COMPUTER INC.", null)]
    [InlineData("VEN_1022&DEV_43EE&SUBSYS_11421B21", "USB 3 controller", 2, "Desktop", "ASUSTeK COMPUTER INC.", "Likely built in")]
    [InlineData("VEN_1002&DEV_73DF&SUBSYS_E4451DA2", "Graphics", 3, "Desktop", "ASUSTeK COMPUTER INC.", "Likely plug-in card")]
    // Onboard NIC under the maker's ID, chip maker's own ID, and an unknown PC maker all stay undecided.
    [InlineData("VEN_10EC&DEV_8168&SUBSYS_0C161028", "Ethernet", 2, "Mini Tower", "Dell Inc.", null)]
    [InlineData("VEN_8086&DEV_1521&SUBSYS_00018086", "Ethernet", 2, "Mini Tower", "Dell Inc.", null)]
    [InlineData("VEN_14E4&DEV_165F&SUBSYS_200314E5", "Ethernet", 2, "Mini Tower", "Bob's PCs", null)]
    public void Placement_OnlyClaimsWhatTheEvidenceSupports(string id, string kind, int? bus, string? chassis, string maker, string? expected)
        => Assert.Equal(expected, PciCards.DescribePlacement("PCI\\" + id, kind, bus, false, chassis, maker, null));

    [Fact]
    public void Placement_VirtualMachine_IsVirtual()
        => Assert.Equal("Virtual", PciCards.DescribePlacement("PCI\\VEN_15AD&DEV_07B0&SUBSYS_07B015AD", "Ethernet", 3, true, "Other", "VMware, Inc.", null));

    [Theory]
    [InlineData(0L, "VGA")]
    [InlineData(5L, "HDMI")]
    [InlineData(10L, "DisplayPort")]
    [InlineData(0x80000000L, "Internal")]
    [InlineData(-2147483648L, "Internal")]
    [InlineData(-1L, null)]
    [InlineData(null, null)]
    public void DescribeVideoOutput_Decodes(long? technology, string? expected)
        => Assert.Equal(expected, PeripheralsCollector.DescribeVideoOutput(technology));

    [Fact]
    public async Task Monitors_GetTheirConnection_AndSurviveItsAbsence()
    {
        static FakeWmiSession Host() => new FakeWmiSession().With("WmiMonitorID",
            Obj(("InstanceName", "DISPLAY\\DELA0C0\\1_0"), ("SerialNumberID", new ushort[] { 65, 0 })));

        var m = new Machine("10.0.0.1");
        await new PeripheralsCollector().CollectAsync(Ctx(Host().With("WmiMonitorConnectionParams",
            Obj(("InstanceName", "DISPLAY\\DELA0C0\\1_0"), ("VideoOutputTechnology", 5u)))), m, default);
        Assert.Equal("HDMI", Assert.Single(m.Monitors).Connection);

        var denied = new Machine("10.0.0.2");
        await new PeripheralsCollector().CollectAsync(Ctx(Host().Throws("WmiMonitorConnectionParams",
            new WmiException(WmiFailureKind.AccessDenied, "denied"))), denied, default);
        Assert.Null(Assert.Single(denied.Monitors).Connection);
    }

    // ---------------- Network ----------------

    private static FakeWmiSession NetHost() => new FakeWmiSession()
        .With("Win32_NetworkAdapter",
            Obj(("Index", 2), ("Name", "Intel Wi-Fi 6E AX211"), ("Speed", (ulong)long.MaxValue), ("MACAddress", "AA:AA:AA:AA:AA:02"),
                ("NetEnabled", false), ("NetConnectionStatus", 7), ("PNPDeviceID", "PCI\\VEN_8086"), ("GUID", "{W}")),
            Obj(("Index", 3), ("Name", "WAN Miniport (IP)"), ("MACAddress", "AA:AA:AA:AA:AA:03"), ("PNPDeviceID", "SWD\\MSRRAS\\MS_NDISWANIP")),
            Obj(("Index", 6), ("Name", "ASIX USB to Gigabit Ethernet"), ("Speed", 100_000_000UL), ("MACAddress", "AA:AA:AA:AA:AA:06"),
                ("NetEnabled", true), ("NetConnectionStatus", 2), ("PNPDeviceID", "USB\\VID_0B95"), ("GUID", "{U}")))
        .With("MSFT_NetAdapter",
            Obj(("DeviceID", "{W}"), ("NdisPhysicalMedium", 9u), ("InterfaceType", 71u), ("HardwareInterface", true), ("Virtual", false)),
            Obj(("DeviceID", "{U}"), ("NdisPhysicalMedium", 14u), ("InterfaceType", 6u), ("HardwareInterface", true), ("Virtual", false)),
            Obj(("DeviceID", "{V}"), ("NdisPhysicalMedium", 0u), ("InterfaceType", 6u), ("HardwareInterface", false), ("Virtual", true)))
        .With("Win32_NetworkAdapterConfiguration",
            Obj(("Index", 6), ("SettingID", "{U}"), ("MACAddress", "AA:AA:AA:AA:AA:06"), ("IPAddress", new[] { "10.0.0.9" })),
            Obj(("Index", 20), ("SettingID", "{V}"), ("Description", "Hyper-V Virtual Ethernet Adapter"), ("MACAddress", "AA:AA:AA:AA:AA:20"), ("IPAddress", new[] { "172.17.0.1" })));

    [Fact]
    public async Task Network_LabelsAdapters_AndAddsDisconnectedPhysicalCards()
    {
        var m = new Machine("10.0.0.9");
        await new NetworkCollector().CollectAsync(Ctx(NetHost()), m, default);

        Assert.Equal(new[] { "Ethernet · USB · Connected", "Virtual", "Wi-Fi · PCI · Disconnected" }, m.Adapters.Select(a => a.KindDisplay));
        Assert.Equal(0, m.Adapters[2].SpeedBps); // not the Int64.MaxValue placeholder
        // The unplugged card must not become part of the host's identity or a Wake-on-LAN target.
        Assert.DoesNotContain("AA:AA:AA:AA:AA:02", m.MacAddresses);
    }

    [Fact]
    public async Task Network_Windows7_WithoutNetAdapterClass_FallsBackToTheName()
    {
        var wmi = NetHost().Throws("MSFT_NetAdapter", new WmiException(WmiFailureKind.NotSupported, "no namespace"));
        var m = new Machine("10.0.0.9");
        await new NetworkCollector().CollectAsync(Ctx(wmi), m, default);
        Assert.Equal("Wi-Fi", m.Adapters.Single(a => a.Mac == "AA:AA:AA:AA:AA:02").Medium);
        Assert.Null(NetworkCollector.MediumFromName("Broadcom NetXtreme"));
    }

    // ---------------- Export, diff, report ----------------

    private static ScanDocument Doc(Machine m) => ScanDocument.From(
        new ScanMetadata(new DateTime(2026, 1, 1), "tester", new[] { "10.0.0.0/24" }, 1, 1), new[] { m });

    private static Machine Connected()
    {
        var m = new Machine("10.0.0.9") { Name = "PC-A", Status = MachineStatus.Done };
        m.System.SerialNumber = "5CD1234XYZ";
        m.Cards.Add(new CardEntry { Name = "RTX <2050>", Kind = "Graphics", Status = "OK", DeviceId = Nvidia, BusNumber = 1,
            LinkGeneration = 4, LinkWidth = 4, MaxLinkGeneration = 4, MaxLinkWidth = 16, Placement = "Likely plug-in card" });
        m.Monitors.Add(new MonitorEntry { Manufacturer = "Dell", Model = "U2415", Serial = "S1", Connection = "HDMI" });
        var live = new AdapterInfo { Name = "ASIX", Mac = "AA:AA:AA:AA:AA:06", Medium = "Ethernet", Bus = "USB", LinkStatus = "Connected" };
        live.IpAddresses.Add("10.0.0.9");
        m.Adapters.Add(live);
        m.Adapters.Add(new AdapterInfo { Name = "AX211", Mac = "AA:AA:AA:AA:AA:02", Medium = "Wi-Fi", Bus = "PCI", LinkStatus = "Disconnected" });
        foreach (var c in new[] { "System", "Network", "Peripherals" }) m.SetCollector(c, CollectorStatus.Ok);
        return m;
    }

    [Fact]
    public void Json_RoundTrips_AndOlderScansStillOpen()
    {
        var json = new JsonExporter().Serialize(Doc(Connected()));
        Assert.DoesNotContain("\"LinkDisplay\"", json);
        var back = new JsonExporter().Deserialize(json).ToMachines()[0];
        Assert.Equal("PCIe 4.0 x4 (supports 4.0 x16)", Assert.Single(back.Cards).LinkDisplay);
        Assert.Equal("HDMI", back.Monitors[0].Connection);
        Assert.Equal("Wi-Fi · PCI · Disconnected", back.Adapters[1].KindDisplay);

        var node = System.Text.Json.Nodes.JsonNode.Parse(json)!;
        var machine = node["Machines"]![0]!.AsObject();
        machine.Remove("Cards");
        foreach (var a in machine["Adapters"]!.AsArray())
            foreach (var key in new[] { "Medium", "Bus", "LinkStatus" }) a!.AsObject().Remove(key);
        var old = new JsonExporter().Deserialize(node.ToJsonString()).ToMachines()[0];
        Assert.Empty(old.Cards);
        Assert.Null(old.Adapters[0].KindDisplay);
    }

    [Fact]
    public void Csv_WritesCards_AndAppendsConnectionColumns()
    {
        var dir = Path.Combine(Path.GetTempPath(), "marco-cards-" + Guid.NewGuid().ToString("N"));
        try
        {
            new CsvExporter().Export(Doc(Connected()), dir);
            Assert.Contains("RTX <2050>,Graphics,Likely plug-in card,4,4,4,16,1", File.ReadAllText(Path.Combine(dir, "cards.csv")));
            Assert.EndsWith(",Connection", File.ReadAllLines(Path.Combine(dir, "monitors.csv"))[0]);
            Assert.EndsWith(",HDMI", File.ReadAllLines(Path.Combine(dir, "monitors.csv"))[1]);
            Assert.EndsWith(",,Wi-Fi,PCI,Disconnected", File.ReadAllLines(Path.Combine(dir, "adapters.csv"))[2]);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public void Diff_AgainstAScanFromBeforeThis_DoesNotReportUnpluggedCardsAsNew()
    {
        var older = Connected();
        older.Adapters.RemoveAt(1);
        older.Adapters[0].LinkStatus = null;
        Assert.DoesNotContain(ScanDiffEngine.Compute(Doc(older), Doc(Connected())).Changed.SelectMany(c => c.Changes),
            c => c.Item == "Adapter");

        // Between two scans that both record them, a new card is a real change.
        var without = Connected();
        without.Adapters.RemoveAt(1);
        Assert.Contains(ScanDiffEngine.Compute(Doc(without), Doc(Connected())).Changed.SelectMany(c => c.Changes),
            c => c.Item == "Adapter" && c.Kind == DiffChangeKind.Added);
    }

    [Fact]
    public void Report_ShowsConnections_Encoded_AndOnlyWhenCollected()
    {
        static string Build(Machine m) => new HtmlReportBuilder().Build(
            new ReportInput(Doc(m), null, ReportBranding.Neutral, "Acme", new DateTime(2026, 8, 20), "2026-08-20"));

        var html = Build(Connected());
        Assert.Contains("<h3>Cards and connections</h3>", html);
        Assert.Contains("RTX &lt;2050&gt; (Graphics", html);
        Assert.Contains("Dell U2415 (HDMI)", html);
        Assert.DoesNotContain("Cards and connections", Build(new Machine("10.0.0.5")));
    }
}
