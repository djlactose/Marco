using System.Collections.Concurrent;
using Marco.Core.Inventory;
using Marco.Core.Wmi;
using Marco.Inventory.Registry;
using Xunit;
using static Marco.Tests.WmiFakeBuilders;

namespace Marco.Tests;

public class StdRegProvRegistryTests
{
    private const string Base = @"SOFTWARE\Apps";
    private static readonly string[] Wanted = { "DisplayName", "Flags", "Size", "Parts", "Path", "Blob", "Missing" };

    /// <summary>Answers the StdRegProv methods from a path → (name, REG type, value) table.</summary>
    private sealed class FakeProvider
    {
        public Dictionary<string, List<(string Name, int Type, object? Value)>> Keys { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentQueue<(string Method, string Path, string? Value)> Calls { get; } = new();
        public Action<string, string>? BeforeAnswer { get; set; }

        public FakeWmiSession Session() => new() { OnInvoke = Answer };

        private WmiObject? Answer(string method, IReadOnlyDictionary<string, object?> args)
        {
            var path = (string)args["sSubKeyName"]!;
            var value = args.TryGetValue("sValueName", out var v) ? (string?)v : null;
            Calls.Enqueue((method, path, value));
            BeforeAnswer?.Invoke(method, path);

            if (method == "EnumKey")
                return Obj(("ReturnValue", 0u), ("sNames", Keys.Keys
                    .Where(k => k.StartsWith(path + "\\", StringComparison.OrdinalIgnoreCase))
                    .Select(k => k[(path.Length + 1)..]).ToArray()));
            if (!Keys.TryGetValue(path, out var values)) return Obj(("ReturnValue", 2u)); // ERROR_FILE_NOT_FOUND
            if (method == "EnumValues")
                return values.Count == 0
                    ? Obj(("ReturnValue", 0u), ("sNames", null), ("Types", null)) // what the provider does for a bare key
                    : Obj(("ReturnValue", 0u), ("sNames", values.Select(x => x.Name).ToArray()), ("Types", values.Select(x => x.Type).ToArray()));

            var found = values.Single(x => x.Name == value);
            var (type, outName) = method switch
            {
                "GetStringValue" => (1, "sValue"),
                "GetExpandedStringValue" => (2, "sValue"),
                "GetBinaryValue" => (3, "uValue"),
                "GetDWORDValue" => (4, "uValue"),
                "GetMultiStringValue" => (7, "sValue"),
                "GetQWORDValue" => (11, "uValue"),
                _ => throw new InvalidOperationException(method),
            };
            return found.Type == type ? Obj(("ReturnValue", 0u), (outName, found.Value)) : Obj(("ReturnValue", 1u));
        }
    }

    [Fact]
    public void ReadsEachTypeWithItsOwnMethod_AndOnlyWantedValuesThatExist()
    {
        var provider = new FakeProvider();
        provider.Keys[Base + @"\One"] = new()
        {
            ("displayname", 1, "App"), ("Unwanted", 1, "x"), ("Flags", 4, 7u), ("Size", 11, 5_000_000_000ul),
            ("Parts", 7, new[] { "a", "b" }), ("Path", 2, @"C:\Windows\app"), ("Blob", 3, new byte[] { 1, 2 }),
        };

        var key = Assert.Single(new StdRegProvRegistry(provider.Session()).EnumerateSubkeys(RegistryRoot.LocalMachine, Base, Wanted));

        Assert.Equal("One", key.SubKeyName);
        Assert.Null(key.LastWriteTimeUtc);
        Assert.Equal("App", key.Values["DisplayName"]); // names match whatever their case
        Assert.Equal(7L, key.Values["Flags"]);
        Assert.Equal(5_000_000_000L, RegistryValues.AsLong(key.Values["Size"]));
        Assert.Equal(new[] { "a", "b" }, key.Values["Parts"]);
        Assert.Equal(@"C:\Windows\app", key.Values["Path"]);
        Assert.Equal(new byte[] { 1, 2 }, key.Values["Blob"]);
        Assert.False(key.Values.ContainsKey("Missing"));
        Assert.False(key.Values.ContainsKey("Unwanted"));
        // List the keys, list the values, then one call per value found: never one for a value that isn't there.
        Assert.Equal(2 + 6, provider.Calls.Count);
    }

    [Fact]
    public void MissingOrBareKeys_GiveNoValues()
    {
        var provider = new FakeProvider();
        provider.Keys[Base + @"\Bare"] = new();
        var reg = new StdRegProvRegistry(provider.Session());

        Assert.Empty(reg.GetValues(RegistryRoot.LocalMachine, @"SOFTWARE\Nope", Wanted));
        Assert.Empty(reg.GetSubKeyNames(RegistryRoot.LocalMachine, @"SOFTWARE\Nope"));
        Assert.Empty(reg.EnumerateSubkeys(RegistryRoot.LocalMachine, @"SOFTWARE\Nope", Wanted));
        Assert.Empty(Assert.Single(reg.EnumerateSubkeys(RegistryRoot.LocalMachine, Base, Wanted)).Values);
    }

    [Fact]
    public void ReadsSeveralKeysAtOnce_ButKeepsTheRegistrysOrder()
    {
        var provider = new FakeProvider();
        var names = Enumerable.Range(0, 60).Select(i => $"App{i:00}").ToList();
        foreach (var n in names) provider.Keys[$@"{Base}\{n}"] = new() { ("DisplayName", 1, n) };

        int running = 0, peak = 0;
        using var secondReader = new ManualResetEventSlim();
        provider.BeforeAnswer = (method, _) =>
        {
            if (method != "EnumValues") return;
            int now = Interlocked.Increment(ref running);
            lock (names) peak = Math.Max(peak, now);
            if (now >= 2) secondReader.Set();
            secondReader.Wait(TimeSpan.FromSeconds(20)); // the first reader waits here, which only a second one ends
            Interlocked.Decrement(ref running);
        };

        var keys = new StdRegProvRegistry(provider.Session()).EnumerateSubkeys(RegistryRoot.LocalMachine, Base, Wanted);

        Assert.Equal(names, keys.Select(k => k.SubKeyName));
        Assert.Equal(names, keys.Select(k => (string)k.Values["DisplayName"]!));
        Assert.InRange(peak, 2, StdRegProvRegistry.KeysAtOnce);
    }

    [Fact]
    public void AFailedCall_SurfacesAsTheWmiException_NotAWrapper()
    {
        var provider = new FakeProvider();
        for (int i = 0; i < 20; i++) provider.Keys[$@"{Base}\App{i}"] = new() { ("DisplayName", 1, "x") };
        provider.BeforeAnswer = (method, _) =>
        {
            if (method == "EnumValues") throw new WmiException(WmiFailureKind.Unreachable, "connection lost");
        };

        var ex = Assert.Throws<WmiException>(() =>
            new StdRegProvRegistry(provider.Session()).EnumerateSubkeys(RegistryRoot.LocalMachine, Base, Wanted));
        Assert.Equal(WmiFailureKind.Unreachable, ex.Kind);
    }
}
