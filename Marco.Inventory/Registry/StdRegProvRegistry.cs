using System.Runtime.ExceptionServices;
using Marco.Core.Inventory;
using Marco.Core.Scanning;
using Marco.Core.Wmi;

namespace Marco.Inventory.Registry;

/// <summary>
/// Remote registry reader over WMI's <c>StdRegProv</c> provider — the fallback path. Unlike the SMB/OpenRemoteBaseKey
/// path it needs neither the Remote Registry service nor SMB (445): it rides the same DCOM/WMI channel that the rest
/// of inventory uses, so it works wherever WMI works (e.g. across a VPN, or when Remote Registry is disabled). It
/// can't report key last-write times, and every key and value is its own WMI call, so it keeps the calls down by
/// listing a key's values first and reading only the wanted ones that exist, several keys at a time.
/// </summary>
public sealed class StdRegProvRegistry : IRemoteRegistry
{
    private const string Ns = "root\\default";
    private const uint HKLM = 0x80000002, HKU = 0x80000003;

    /// <summary>Keys read at once from one host. Measured against a local StdRegProv: 47 s one at a time, 13 s at 4,
    /// 6 s at 8, and 9 s at 16.</summary>
    public const int KeysAtOnce = 8;

    /// <summary>Extra threads left for all hosts together. Each one blocks on a WMI call, so a wide scan where many
    /// hosts are on this path must not multiply its concurrency by <see cref="KeysAtOnce"/>.</summary>
    private static int s_helpersFree = ConcurrencyLimits.Max;

    private readonly IWmiSession _wmi;

    public bool SupportsLastWriteTime => false;

    public string Route => "wmi";

    public StdRegProvRegistry(IWmiSession wmi) => _wmi = wmi;

    private static uint Hive(RegistryRoot root) => root == RegistryRoot.Users ? HKU : HKLM;

    public IReadOnlyList<string> GetSubKeyNames(RegistryRoot root, string path)
        => Invoke("EnumKey", root, path)?.GetStringArray("sNames") ?? Array.Empty<string>();

    public IReadOnlyList<RegistryKeyData> EnumerateSubkeys(RegistryRoot root, string path, IReadOnlyCollection<string> valueNames)
    {
        var subs = GetSubKeyNames(root, path);
        var keys = new RegistryKeyData[subs.Count]; // filled by index, so the order is the registry's own

        void Read(int i)
        {
            var full = path.Length == 0 ? subs[i] : $"{path}\\{subs[i]}";
            keys[i] = new RegistryKeyData(subs[i], ReadValues(root, full, valueNames), null); // no last-write time via StdRegProv
        }

        // This thread always works, so the read progresses even with no helper to spare.
        int helpers = TakeHelpers(Math.Min(KeysAtOnce, subs.Count) - 1);
        try
        {
            Parallel.For(0, subs.Count, new ParallelOptions { MaxDegreeOfParallelism = 1 + helpers }, Read);
        }
        catch (AggregateException ex)
        {
            // Collectors react to the typed WmiException, not to the wrapper.
            ExceptionDispatchInfo.Capture(ex.Flatten().InnerExceptions[0]).Throw();
        }
        finally
        {
            Interlocked.Add(ref s_helpersFree, helpers);
        }
        return keys;
    }

    public IReadOnlyDictionary<string, object?> GetValues(RegistryRoot root, string path, IReadOnlyCollection<string> valueNames)
        => ReadValues(root, path, valueNames);

    private Dictionary<string, object?> ReadValues(RegistryRoot root, string path, IReadOnlyCollection<string> valueNames)
    {
        var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var listing = Invoke("EnumValues", root, path);
        var names = listing?.GetStringArray("sNames");
        if (names is null || listing?["Types"] is not int[] types) return dict; // key absent, unreadable, or empty

        for (int i = 0; i < Math.Min(names.Length, types.Length); i++)
        {
            var name = names[i];
            if (!valueNames.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
            object? value = types[i] switch
            {
                1 => Invoke("GetStringValue", root, path, name)?.GetString("sValue"),           // REG_SZ
                2 => Invoke("GetExpandedStringValue", root, path, name)?.GetString("sValue"),   // REG_EXPAND_SZ
                3 => Invoke("GetBinaryValue", root, path, name)?["uValue"],                     // REG_BINARY
                4 => Invoke("GetDWORDValue", root, path, name)?.GetLong("uValue"),              // REG_DWORD
                7 => Invoke("GetMultiStringValue", root, path, name)?.GetStringArray("sValue"), // REG_MULTI_SZ
                11 => Invoke("GetQWORDValue", root, path, name)?["uValue"],                     // REG_QWORD
                _ => null,
            };
            if (value is not null) dict[name] = value;
        }
        return dict;
    }

    /// <summary>Calls StdRegProv; null when it reports an error (missing key or value, access denied).</summary>
    private WmiObject? Invoke(string method, RegistryRoot root, string path, string? valueName = null)
    {
        var args = new Dictionary<string, object?> { ["hDefKey"] = Hive(root), ["sSubKeyName"] = path };
        if (valueName is not null) args["sValueName"] = valueName;
        // Synchronous block is fine: the whole inventory runs on worker threads.
        var result = _wmi.InvokeAsync(Ns, "StdRegProv", method, args, CancellationToken.None).GetAwaiter().GetResult();
        return result?.GetInt("ReturnValue") is 0 ? result : null;
    }

    private static int TakeHelpers(int wanted)
    {
        while (true)
        {
            int free = Volatile.Read(ref s_helpersFree);
            int take = Math.Clamp(wanted, 0, Math.Max(0, free));
            if (take == 0 || Interlocked.CompareExchange(ref s_helpersFree, free - take, free) == free) return take;
        }
    }

    public void Dispose() { }
}
