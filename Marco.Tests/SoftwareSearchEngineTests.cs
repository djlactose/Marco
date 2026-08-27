using Marco.Core.Inventory;
using Marco.Core.Model;
using Marco.Export;
using Marco.Export.Search;
using Xunit;

namespace Marco.Tests;

public class SoftwareSearchEngineTests
{
    /// <param name="softwareCollected">Whether the InstalledSoftware collector reported Ok — the difference
    /// between "this host has no match" and "nobody looked".</param>
    private static Machine Sample(string address, string name, bool softwareCollected = true,
        params (string Name, string? Version, string? Publisher)[] software)
    {
        var m = new Machine(address) { Name = name, Status = MachineStatus.Done };
        m.Os.Caption = "Windows 11 Pro";
        m.Software = software
            .Select(s => new SoftwareEntry { DisplayName = s.Name, Version = s.Version, Publisher = s.Publisher })
            .ToList();
        m.SetCollector("System", CollectorStatus.Ok, null);
        m.SetCollector("InstalledSoftware", softwareCollected ? CollectorStatus.Ok : CollectorStatus.Failed, null);
        return m;
    }

    private static ScanDocument Doc(DateTime timestamp, params Machine[] machines)
        => ScanDocument.From(new ScanMetadata(timestamp, "tester", new[] { "10.0.0.0/24" },
            machines.Length, machines.Length), machines);

    private static ScanDocument Doc(params Machine[] machines) => Doc(new DateTime(2026, 1, 1), machines);

    private static ScanDocument Fixture() => Doc(
        Sample("10.0.0.2", "PC-A", true,
            ("Google Chrome", "127.0.6533.100", "Google LLC"),
            ("7-Zip 23.01 (x64)", "23.01", "Igor Pavlov")),
        Sample("10.0.0.10", "PC-B", true,
            ("Google Chrome", "119.0.6045.200", "Google LLC")),
        Sample("10.0.0.11", "PC-C", true,
            ("Mozilla Firefox", "131.0", "Mozilla")));

    [Fact]
    public void NameTerm_IsACaseInsensitiveSubstring()
    {
        var result = SoftwareSearchEngine.Search(Fixture(), new SoftwareQuery("chrome"), "current scan");

        Assert.Equal(2, result.Hits.Count);
        Assert.Equal(2, result.MachinesMatched);
        Assert.All(result.Hits, h => Assert.Equal("Google Chrome", h.DisplayName));
        Assert.Contains(result.Hits, h => h.MachineAddress == "10.0.0.2");
        Assert.Contains(result.Hits, h => h.MachineAddress == "10.0.0.10");
    }

    [Fact]
    public void Hits_CarryMachineAndScanContext()
    {
        var result = SoftwareSearchEngine.Search(
            Doc(new DateTime(2026, 3, 4), Sample("10.0.0.2", "PC-A", true, ("Acme Reader", "9.1", "Acme Corp"))),
            new SoftwareQuery("acme"), "run-42.json.gz");

        var hit = Assert.Single(result.Hits);
        Assert.Equal("run-42.json.gz", hit.ScanLabel);
        Assert.Equal(new DateTime(2026, 3, 4), hit.ScanTimestamp);
        Assert.Equal("PC-A", hit.MachineDisplayName);
        Assert.Equal("Windows 11 Pro", hit.OsCaption);
        Assert.Equal("9.1", hit.Version);
        Assert.Equal("Acme Corp", hit.Publisher);
    }

    [Fact]
    public void PublisherTerm_NarrowsTheMatch()
    {
        var all = SoftwareSearchEngine.Search(Fixture(), new SoftwareQuery(""), "s");
        Assert.Empty(all.Hits); // an empty query asks for nothing and returns nothing

        var byPublisher = SoftwareSearchEngine.Search(Fixture(), new SoftwareQuery("", "google"), "s");
        Assert.Equal(2, byPublisher.Hits.Count);
        Assert.All(byPublisher.Hits, h => Assert.Equal("Google LLC", h.Publisher));
    }

    [Fact]
    public void VersionFilter_FindsTheOutOfDateMachines()
    {
        var result = SoftwareSearchEngine.Search(Fixture(),
            new SoftwareQuery("chrome", null, VersionOperator.LessThan, "120"), "s");

        var hit = Assert.Single(result.Hits);
        Assert.Equal("10.0.0.10", hit.MachineAddress);
        Assert.Equal(0, result.VersionUnparseable);
    }

    [Fact]
    public void VersionFilter_CountsEntriesItCouldNotCompare()
    {
        var document = Doc(
            Sample("10.0.0.2", "PC-A", true, ("Acme Reader", "9.1", null)),
            Sample("10.0.0.3", "PC-B", true, ("Acme Reader", "rolling", null)),
            Sample("10.0.0.4", "PC-C", true, ("Acme Reader", null, null)));

        var result = SoftwareSearchEngine.Search(document,
            new SoftwareQuery("acme", null, VersionOperator.LessThan, "10"), "s");

        // Only the comparable one is a hit, and the other two are reported rather than silently dropped.
        Assert.Single(result.Hits);
        Assert.Equal(2, result.VersionUnparseable);
    }

    [Fact]
    public void MachinesWithSoftwareData_CountsOnlyWhereTheCollectorSucceeded()
    {
        var document = Doc(
            Sample("10.0.0.2", "PC-A", true, ("Google Chrome", "127.0", null)),
            Sample("10.0.0.3", "PC-B", softwareCollected: false));

        var result = SoftwareSearchEngine.Search(document, new SoftwareQuery("chrome"), "s");

        Assert.Equal(2, result.MachinesSearched);        // both were looked at...
        Assert.Equal(1, result.MachinesWithSoftwareData); // ...but only one had usable software data
        Assert.Single(result.Hits);
        Assert.Contains("1 had installed-software data", result.Summary);
    }

    [Fact]
    public void AMachineWithSoftwareButNoOkCollector_StillProducesHits()
    {
        // A hit is positive evidence whatever the collector said; only the coverage count is gated.
        // (positional false = softwareCollected, because a params argument follows it)
        var document = Doc(Sample("10.0.0.3", "PC-B", false, ("Google Chrome", "127.0", null)));

        var result = SoftwareSearchEngine.Search(document, new SoftwareQuery("chrome"), "s");

        Assert.Single(result.Hits);
        Assert.Equal(0, result.MachinesWithSoftwareData);
    }

    [Fact]
    public void NoCriteriaAtAll_ReturnsNothing()
    {
        var result = SoftwareSearchEngine.Search(Fixture(), new SoftwareQuery("   "), "s");

        Assert.Empty(result.Hits);
        Assert.Equal(0, result.ScansSearched); // Empty(): nothing was searched, not "searched and found nothing"
    }

    [Fact]
    public void Merge_AggregatesAcrossScansAndCountsDistinctMachines()
    {
        var query = new SoftwareQuery("chrome");
        var older = SoftwareSearchEngine.Search(
            Doc(new DateTime(2026, 1, 1), Sample("10.0.0.2", "PC-A", true, ("Google Chrome", "119.0", null))),
            query, "january.json.gz");
        var newer = SoftwareSearchEngine.Search(
            Doc(new DateTime(2026, 2, 1),
                Sample("10.0.0.2", "PC-A", true, ("Google Chrome", "127.0", null)),
                Sample("10.0.0.9", "PC-D", true, ("Google Chrome", "127.0", null))),
            query, "february.json.gz");

        var merged = SoftwareSearchEngine.Merge(query, new[] { older, newer });

        Assert.Equal(3, merged.Hits.Count);
        Assert.Equal(2, merged.ScansSearched);
        Assert.Equal(3, merged.MachinesSearched);  // machine appearances across both scans
        Assert.Equal(2, merged.MachinesMatched);   // distinct machines
        // Newest scan first, then numeric address order.
        Assert.Equal("february.json.gz", merged.Hits[0].ScanLabel);
        Assert.Equal("10.0.0.2", merged.Hits[0].MachineAddress);
        Assert.Equal("10.0.0.9", merged.Hits[1].MachineAddress);
        Assert.Equal("january.json.gz", merged.Hits[2].ScanLabel);
    }

    [Fact]
    public void Merge_OfNothingIsAnEmptyResult()
    {
        var merged = SoftwareSearchEngine.Merge(new SoftwareQuery("chrome"), Array.Empty<SoftwareSearchResult>());

        Assert.Empty(merged.Hits);
        Assert.Equal(0, merged.ScansSearched);
        Assert.Contains("No matches", merged.Summary);
    }

    [Fact]
    public void Hits_SortNumericallyByAddress()
    {
        var result = SoftwareSearchEngine.Search(
            Doc(Sample("10.0.0.10", "PC-B", true, ("Acme", "1", null)),
                Sample("10.0.0.2", "PC-A", true, ("Acme", "1", null))),
            new SoftwareQuery("acme"), "s");

        Assert.Equal("10.0.0.2", result.Hits[0].MachineAddress);  // not "10.0.0.10" first
        Assert.Equal("10.0.0.10", result.Hits[1].MachineAddress);
    }

    [Fact]
    public void QueryDescription_ReadsBack()
    {
        var query = new SoftwareQuery("Chrome", "Google", VersionOperator.LessThan, "120");
        Assert.Equal("name contains \"Chrome\", publisher contains \"Google\", version < 120", query.Description);
    }
}
