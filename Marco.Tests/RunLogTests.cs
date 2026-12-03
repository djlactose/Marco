using System.Text.Json;
using Marco.Core.Diagnostics;
using Marco.Core.Inventory;
using Marco.Core.Model;
using Xunit;

namespace Marco.Tests;

public class RunLogTests
{
    private static string TempLog() => Path.Combine(Path.GetTempPath(), "marco-runlog-" + Guid.NewGuid().ToString("N")[..8] + ".jsonl");

    [Fact]
    public void ScanCancelled_WritesEvent_WithPid()
    {
        var path = TempLog();
        try
        {
            new RunLog(path, "tester").ScanCancelled(alive: 3, unreachable: 5, completed: 8, total: 254, seconds: 1.5);

            var line = File.ReadAllLines(path).Single();
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            Assert.Equal("scan_cancelled", root.GetProperty("event").GetString());
            Assert.Equal("tester", root.GetProperty("op").GetString());
            Assert.Equal(Environment.ProcessId, root.GetProperty("pid").GetInt32());
            var data = root.GetProperty("data");
            Assert.Equal(3, data.GetProperty("alive").GetInt32());
            Assert.Equal(254, data.GetProperty("total").GetInt32());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void InventoryAttempt_WritesOutcomeAndTimings()
    {
        var path = TempLog();
        try
        {
            var log = new RunLog(path, "tester");
            var timings = new InventoryTimings(120, 9500, new Dictionary<string, long> { ["InstalledSoftware"] = 9000 }, "wmi");
            log.InventoryAttempt("10.0.0.1", new InventoryOutcome(true, "Domain admin", MachineStatus.Done, null, timings));
            log.InventoryAttempt("10.0.0.2", new InventoryOutcome(false, null, MachineStatus.Alive, "No credentials."));

            var lines = File.ReadAllLines(path);
            using var timed = JsonDocument.Parse(lines[0]);
            var data = timed.RootElement.GetProperty("data");
            Assert.Equal("10.0.0.1", data.GetProperty("host").GetString());
            Assert.True(data.GetProperty("authenticated").GetBoolean());
            Assert.Equal("Done", data.GetProperty("status").GetString());
            Assert.Equal("Domain admin", data.GetProperty("credentialLabel").GetString());
            var t = data.GetProperty("timings");
            Assert.Equal(120, t.GetProperty("connectMs").GetInt64());
            Assert.Equal(9500, t.GetProperty("totalMs").GetInt64());
            Assert.Equal("wmi", t.GetProperty("registry").GetString());
            Assert.Equal(9000, t.GetProperty("collectorMs").GetProperty("InstalledSoftware").GetInt64());

            using var untimed = JsonDocument.Parse(lines[1]);
            Assert.Equal(JsonValueKind.Null, untimed.RootElement.GetProperty("data").GetProperty("timings").ValueKind);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task ConcurrentAppends_FromTwoInstances_LoseNoLines()
    {
        // Two RunLog instances on one file, written from two threads at once — the same shape as two Marco
        // windows sharing Marco.Data\logs\runlog.jsonl. Every line must survive intact and parse.
        var path = TempLog();
        try
        {
            var a = new RunLog(path, "a");
            var b = new RunLog(path, "b");
            const int perWriter = 500;

            await Task.WhenAll(
                Task.Run(() => { for (int i = 0; i < perWriter; i++) a.Note($"a-{i}"); }),
                Task.Run(() => { for (int i = 0; i < perWriter; i++) b.Note($"b-{i}"); }));

            var lines = File.ReadAllLines(path);
            Assert.Equal(perWriter * 2, lines.Length);
            var messages = new HashSet<string>();
            foreach (var line in lines)
            {
                using var doc = JsonDocument.Parse(line); // throws on a torn/interleaved line
                Assert.Equal(Environment.ProcessId, doc.RootElement.GetProperty("pid").GetInt32());
                messages.Add(doc.RootElement.GetProperty("data").GetProperty("message").GetString()!);
            }
            Assert.Equal(perWriter * 2, messages.Count);
        }
        finally { File.Delete(path); }
    }
}
