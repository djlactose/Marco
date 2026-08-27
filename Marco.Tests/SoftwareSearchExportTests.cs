using System.Text.Json;
using Marco.Core.Inventory;
using Marco.Core.Model;
using Marco.Export.Search;
using Xunit;

namespace Marco.Tests;

public class SoftwareSearchExportTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "marco-appsearch-" + Guid.NewGuid().ToString("N")[..8]);

    public SoftwareSearchExportTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private static SoftwareSearchResult SampleResult() => new(
        new SoftwareQuery("acme", "Acme", VersionOperator.LessThan, "10"),
        new[]
        {
            new SoftwareHit("current scan", new DateTime(2026, 2, 1), "10.0.0.2", "PC-A", "Windows 11 Pro",
                "Acme Reader, Pro Edition", "9.1", "Acme \"Corp\"", new DateTime(2025, 6, 3), SoftwareSource.Native64),
            new SoftwareHit("january.json.gz", new DateTime(2026, 1, 1), "10.0.0.10", "PC-B", "Windows 10 Pro",
                "Acme Reader", "8.4", "Acme Corp", null, SoftwareSource.Wow6432),
        },
        ScansSearched: 2, MachinesSearched: 5, MachinesWithSoftwareData: 4, MachinesMatched: 2, VersionUnparseable: 1);

    [Fact]
    public void Csv_HasHeaderAndOneRowPerHit()
    {
        var path = Path.Combine(_dir, "search.csv");
        SoftwareSearchExporters.ExportCsv(SampleResult(), path);

        var lines = File.ReadAllLines(path);
        Assert.Equal("ScanLabel,ScanTimestamp,MachineAddress,MachineName,OperatingSystem,DisplayName,Version,Publisher,InstallDate,Source",
            lines[0]);
        Assert.Equal(3, lines.Count(l => l.Length > 0)); // header + 2 hits
        Assert.Contains(lines, l => l.Contains("\"Acme Reader, Pro Edition\""));   // comma field quoted
        Assert.Contains(lines, l => l.Contains("\"Acme \"\"Corp\"\"\""));          // embedded quotes doubled
        Assert.Contains(lines, l => l.Contains("2025-06-03"));
        Assert.Contains(lines, l => l.Contains("Wow6432"));
    }

    [Fact]
    public void Csv_EmptyResultStillWritesTheHeader()
    {
        var path = Path.Combine(_dir, "empty.csv");
        SoftwareSearchExporters.ExportCsv(SoftwareSearchResult.Empty(new SoftwareQuery("nothing")), path);

        var lines = File.ReadAllLines(path);
        Assert.Single(lines);
        Assert.StartsWith("ScanLabel,", lines[0]);
    }

    [Fact]
    public void Csv_IsUtf8WithBomForExcel()
    {
        var path = Path.Combine(_dir, "bom.csv");
        SoftwareSearchExporters.ExportCsv(SampleResult(), path);

        var bytes = File.ReadAllBytes(path);
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes.Take(3));
    }

    [Fact]
    public void Json_RoundTrips()
    {
        var path = Path.Combine(_dir, "search.json");
        SoftwareSearchExporters.ExportJson(SampleResult(), path);

        var text = File.ReadAllText(path);
        var loaded = JsonSerializer.Deserialize<SoftwareSearchResult>(text,
            new JsonSerializerOptions { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } });

        Assert.NotNull(loaded);
        Assert.Equal(2, loaded!.Hits.Count);
        Assert.Equal("Acme Reader, Pro Edition", loaded.Hits[0].DisplayName);
        Assert.Equal(SoftwareSource.Native64, loaded.Hits[0].Source);
        Assert.Equal(1, loaded.VersionUnparseable);
        Assert.Contains("\"Native64\"", text); // enum names, not numbers
    }
}
