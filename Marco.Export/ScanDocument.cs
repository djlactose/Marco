using Marco.Core.Model;

namespace Marco.Export;

/// <summary>Scan-level metadata embedded in every export, for provenance. <paramref name="Version"/> is the app
/// version that produced the export ("0.0" for pre-versioning exports); <paramref name="SchemaVersion"/> tracks
/// the document format itself, independent of app releases.</summary>
public sealed record ScanMetadata(
    DateTime Timestamp,
    string? Operator,
    IReadOnlyList<string> RangesScanned,
    int TotalTargets,
    int AliveCount,
    string Tool = "Marco",
    string Version = "0.0",
    string SchemaVersion = "1");

/// <summary>Serializable scan document (metadata + machines). Machines are projected to DTOs so JSON is clean and
/// a saved scan can be reopened without depending on the observable model's constructors.</summary>
public sealed record ScanDocument(ScanMetadata Metadata, IReadOnlyList<MachineDto> Machines)
{
    public static ScanDocument From(ScanMetadata meta, IEnumerable<Machine> machines)
        => new(meta, machines.Select(MachineDto.From).ToList());

    public IReadOnlyList<Machine> ToMachines() => Machines.Select(m => m.ToMachine()).ToList();
}

public sealed record MachineDto(
    string Address,
    string? Name,
    string? Fqdn,
    DeviceType DeviceType,
    bool IsVirtual,
    string? Vendor,
    IReadOnlyList<string> IpAddresses,
    IReadOnlyList<string> MacAddresses,
    MachineStatus Status,
    string? StatusDetail,
    DiscoveryMethod DiscoveryMethod,
    int? IcmpTtl,
    DateTime? LastScanned,
    SystemInfoDto System,
    OsInfoDto Os,
    long TotalMemoryBytes,
    int MemorySlotsUsed,
    int MemorySlotsTotal,
    IReadOnlyList<CpuInfo> Cpus,
    IReadOnlyList<MemoryModule> MemoryModules,
    IReadOnlyList<DiskInfo> Disks,
    IReadOnlyList<VolumeInfo> Volumes,
    IReadOnlyList<AdapterDto> Adapters,
    IReadOnlyList<SoftwareEntry> Software,
    IReadOnlyList<CollectorResultDto> Collectors,
    string? TargetBlock = null,
    // Schema additions (all optional so scans written by earlier versions still open). The list element types
    // are the plain model classes: they carry only settable data properties, so they serialise as-is.
    IReadOnlyList<int>? OpenPorts = null,
    IReadOnlyList<HotfixEntry>? Hotfixes = null,
    IReadOnlyList<AntivirusEntry>? Antivirus = null,
    IReadOnlyList<PrinterEntry>? Printers = null,
    IReadOnlyList<UsbDeviceEntry>? UsbDevices = null,
    IReadOnlyList<UsbStorageHistoryEntry>? UsbStorageHistory = null,
    UpdateInfo? Updates = null,
    SecurityInfo? Security = null,
    IReadOnlyList<LocalAccountEntry>? LocalAccounts = null,
    IReadOnlyList<string>? LocalAdministrators = null,
    IReadOnlyList<UserProfileEntry>? UserProfiles = null,
    IReadOnlyList<LogonSessionEntry>? LogonSessions = null,
    IReadOnlyList<ServiceEntry>? Services = null,
    IReadOnlyList<StartupEntry>? StartupItems = null,
    IReadOnlyList<ScheduledTaskEntry>? ScheduledTasks = null,
    IReadOnlyList<MonitorEntry>? Monitors = null,
    IReadOnlyList<GpuInfo>? Gpus = null,
    BatteryInfo? Battery = null,
    int? ThermalTempC = null,
    ConnectFailure? ConnectFailure = null,
    bool? ConnectFailureLocalAccount = null,
    Marco.Core.Compliance.ComplianceResult? Compliance = null,
    Marco.Core.Lifecycle.LifecycleInfo? Lifecycle = null,
    long? MaxMemoryBytes = null,
    PrinterDevice? Printer = null,
    NetworkDeviceInfo? NetworkDevice = null,
    IReadOnlyList<CardEntry>? Cards = null)
{
    public static MachineDto From(Machine m) => new(
        m.Address, m.Name, m.Fqdn, m.DeviceType, m.IsVirtual, m.Vendor,
        m.IpAddresses.ToList(), m.MacAddresses.ToList(), m.Status, m.StatusDetail,
        m.DiscoveryMethod, m.IcmpTtl, m.LastScanned,
        SystemInfoDto.From(m.System), OsInfoDto.From(m.Os),
        m.TotalMemoryBytes, m.MemorySlotsUsed, m.MemorySlotsTotal,
        m.Cpus.ToList(), m.MemoryModules.ToList(), m.Disks.ToList(), m.Volumes.ToList(),
        m.Adapters.Select(AdapterDto.From).ToList(), m.Software.ToList(),
        m.Collectors.Select(c => new CollectorResultDto(c.Name, c.Status, c.Error)).ToList(),
        m.TargetBlock,
        m.OpenPorts.OrderBy(p => p).ToList(),
        m.Hotfixes.ToList(), m.Antivirus.ToList(), m.Printers.ToList(), m.UsbDevices.ToList(), m.UsbStorageHistory.ToList(),
        m.Updates, m.Security,
        m.LocalAccounts.ToList(), m.LocalAdministrators.ToList(), m.UserProfiles.ToList(), m.LogonSessions.ToList(),
        m.Services.ToList(), m.StartupItems.ToList(), m.ScheduledTasks.ToList(),
        m.Monitors.ToList(), m.Gpus.ToList(), m.Battery, m.ThermalTempC,
        m.ConnectFailure == Marco.Core.Model.ConnectFailure.None ? null : m.ConnectFailure,
        m.ConnectFailureLocalAccount ? true : null,
        m.Compliance,
        m.Lifecycle,
        m.MaxMemoryBytes,
        m.Printer,
        m.NetworkDevice,
        m.Cards.ToList());

    public Machine ToMachine()
    {
        var m = new Machine(Address) { Name = Name, Fqdn = Fqdn, DeviceType = DeviceType, IsVirtual = IsVirtual,
            Vendor = Vendor, Status = Status, StatusDetail = StatusDetail, DiscoveryMethod = DiscoveryMethod,
            IcmpTtl = IcmpTtl, LastScanned = LastScanned, TotalMemoryBytes = TotalMemoryBytes,
            MemorySlotsUsed = MemorySlotsUsed, MemorySlotsTotal = MemorySlotsTotal, MaxMemoryBytes = MaxMemoryBytes,
            TargetBlock = TargetBlock, Battery = Battery, ThermalTempC = ThermalTempC };
        foreach (var ip in IpAddresses) if (!m.IpAddresses.Contains(ip)) m.IpAddresses.Add(ip);
        foreach (var mac in MacAddresses) m.MacAddresses.Add(mac);
        System.ApplyTo(m.System);
        Os.ApplyTo(m.Os);
        // Assignments, not AddRange: Machine's inventory lists follow assign-on-completion (see Machine.cs).
        m.Cpus = Cpus.ToList();
        m.MemoryModules = MemoryModules.ToList();
        m.Disks = Disks.ToList();
        m.Volumes = Volumes.ToList();
        m.Software = Software.ToList();
        m.Adapters = Adapters.Select(a => a.ToAdapter()).ToList();
        foreach (var c in Collectors) m.SetCollector(c.Name, c.Status, c.Error);
        if (OpenPorts is not null) foreach (var p in OpenPorts) m.OpenPorts.Add(p);
        if (Hotfixes is not null) m.Hotfixes = Hotfixes.ToList();
        if (Antivirus is not null) m.Antivirus = Antivirus.ToList();
        if (Printers is not null) m.Printers = Printers.ToList();
        if (UsbDevices is not null) m.UsbDevices = UsbDevices.ToList();
        if (UsbStorageHistory is not null) m.UsbStorageHistory = UsbStorageHistory.ToList();
        if (Updates is not null) m.Updates = Updates;
        if (Security is not null) m.Security = Security;
        if (LocalAccounts is not null) m.LocalAccounts = LocalAccounts.ToList();
        if (LocalAdministrators is not null) m.LocalAdministrators = LocalAdministrators.ToList();
        if (UserProfiles is not null) m.UserProfiles = UserProfiles.ToList();
        if (LogonSessions is not null) m.LogonSessions = LogonSessions.ToList();
        if (Services is not null) m.Services = Services.ToList();
        if (StartupItems is not null) m.StartupItems = StartupItems.ToList();
        if (ScheduledTasks is not null) m.ScheduledTasks = ScheduledTasks.ToList();
        if (Monitors is not null) m.Monitors = Monitors.ToList();
        if (Gpus is not null) m.Gpus = Gpus.ToList();
        if (Cards is not null) m.Cards = Cards.ToList();
        if (ConnectFailure is { } cf) m.ConnectFailure = cf;
        if (ConnectFailureLocalAccount is { } la) m.ConnectFailureLocalAccount = la;
        if (Compliance is not null) m.Compliance = Compliance;
        if (Lifecycle is not null) m.Lifecycle = Lifecycle;
        if (Printer is not null) m.Printer = Printer;
        if (NetworkDevice is not null) m.NetworkDevice = NetworkDevice;
        m.RefreshCounts();
        return m;
    }
}

public sealed record SystemInfoDto(string? Manufacturer, string? Model, string? SerialNumber, string? AssetTag,
    string? ChassisType, string? Domain, bool PartOfDomain, string? LoggedOnUser, string? LastLoggedOnUser,
    string? BiosVersion, DateTime? BiosDate, string? MotherboardManufacturer, string? MotherboardModel,
    // Schema additions — optional, same rule as MachineDto.
    int? ExpansionSlotsTotal = null, int? ExpansionSlotsFree = null, string? ExpansionSlotsFreeList = null,
    string? ProductVersion = null)
{
    public string? CurrentOrLastUser =>
        !string.IsNullOrWhiteSpace(LoggedOnUser) ? LoggedOnUser
        : !string.IsNullOrWhiteSpace(LastLoggedOnUser) ? $"{LastLoggedOnUser} (last)"
        : null;

    public static SystemInfoDto From(SystemInfo s) => new(s.Manufacturer, s.Model, s.SerialNumber, s.AssetTag,
        s.ChassisType, s.Domain, s.PartOfDomain, s.LoggedOnUser, s.LastLoggedOnUser, s.BiosVersion, s.BiosDate,
        s.MotherboardManufacturer, s.MotherboardModel,
        s.ExpansionSlotsTotal, s.ExpansionSlotsFree, s.ExpansionSlotsFreeList, s.ProductVersion);

    public void ApplyTo(SystemInfo s)
    {
        s.Manufacturer = Manufacturer; s.Model = Model; s.SerialNumber = SerialNumber; s.AssetTag = AssetTag;
        s.ChassisType = ChassisType; s.Domain = Domain; s.PartOfDomain = PartOfDomain; s.LoggedOnUser = LoggedOnUser;
        s.LastLoggedOnUser = LastLoggedOnUser;
        s.BiosVersion = BiosVersion; s.BiosDate = BiosDate; s.MotherboardManufacturer = MotherboardManufacturer;
        s.MotherboardModel = MotherboardModel;
        s.ExpansionSlotsTotal = ExpansionSlotsTotal; s.ExpansionSlotsFree = ExpansionSlotsFree;
        s.ExpansionSlotsFreeList = ExpansionSlotsFreeList; s.ProductVersion = ProductVersion;
    }
}

public sealed record OsInfoDto(string? Caption, string? Version, string? Build, string? Architecture,
    DateTime? InstallDate, DateTime? LastBoot, string? RegisteredOwner, string? RegisteredOrganization)
{
    public static OsInfoDto From(OsInfo o) => new(o.Caption, o.Version, o.Build, o.Architecture,
        o.InstallDate, o.LastBoot, o.RegisteredOwner, o.RegisteredOrganization);

    public void ApplyTo(OsInfo o)
    {
        o.Caption = Caption; o.Version = Version; o.Build = Build; o.Architecture = Architecture;
        o.InstallDate = InstallDate; o.LastBoot = LastBoot; o.RegisteredOwner = RegisteredOwner;
        o.RegisteredOrganization = RegisteredOrganization;
    }
}

public sealed record AdapterDto(string? Name, string? Mac, long SpeedBps, IReadOnlyList<string> IpAddresses,
    string? SubnetMask, string? Gateway, IReadOnlyList<string> DnsServers, bool DhcpEnabled,
    // Schema additions - optional, same rule as MachineDto.
    string? Medium = null, string? Bus = null, string? LinkStatus = null)
{
    public static AdapterDto From(AdapterInfo a) => new(a.Name, a.Mac, a.SpeedBps, a.IpAddresses.ToList(),
        a.SubnetMask, a.Gateway, a.DnsServers.ToList(), a.DhcpEnabled,
        a.Medium, a.Bus, a.LinkStatus);

    public AdapterInfo ToAdapter()
    {
        var a = new AdapterInfo { Name = Name, Mac = Mac, SpeedBps = SpeedBps, SubnetMask = SubnetMask,
            Gateway = Gateway, DhcpEnabled = DhcpEnabled, Medium = Medium, Bus = Bus, LinkStatus = LinkStatus };
        a.IpAddresses.AddRange(IpAddresses);
        a.DnsServers.AddRange(DnsServers);
        return a;
    }
}

public sealed record CollectorResultDto(string Name, CollectorStatus Status, string? Error);
