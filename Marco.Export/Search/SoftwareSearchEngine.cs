using Marco.Core.Inventory;
using Marco.Core.Model;

namespace Marco.Export.Search;

/// <summary>
/// Finds an installed application across every machine in a scan document — the cross-machine view the per-machine
/// detail panel can't give. Pure, no I/O, so it works identically on the grid's current results and on a saved run
/// reopened from history.
///
/// Two rules keep the answer honest:
/// - Every machine's software list is searched, whatever its collector said, because a hit is positive evidence on
///   its own. The collector status is used only for the coverage count, so "no matches" can be told apart from
///   "nobody collected software" (compare <see cref="Diff.ScanDiffEngine"/>, which gates comparison on the same
///   collector for the opposite reason — there, a missing collector would read as "everything vanished").
/// - A version filter drops entries whose version string isn't a version, and those are counted rather than
///   silently discarded: "3 machines are out of date" must not quietly mean "3 of the 12 I could parse".
/// </summary>
public static class SoftwareSearchEngine
{
    /// <summary>The collector whose success means this machine's software list is trustworthy.</summary>
    private const string SoftwareCollector = "InstalledSoftware";

    /// <summary>Search one document. <paramref name="scanLabel"/> names the source on every hit ("current scan",
    /// or a saved run's file name) so a merged result can say where each row came from.</summary>
    public static SoftwareSearchResult Search(ScanDocument document, SoftwareQuery query, string scanLabel)
    {
        var name = query.NameTerm?.Trim() ?? "";
        var publisher = string.IsNullOrWhiteSpace(query.PublisherTerm) ? null : query.PublisherTerm!.Trim();
        bool versionFilter = query.VersionOp != VersionOperator.Any && !string.IsNullOrWhiteSpace(query.VersionOperand);
        var operand = versionFilter ? query.VersionOperand!.Trim() : null;

        // No criterion at all: an empty box must not dump every install on the network.
        if (name.Length == 0 && publisher is null && !versionFilter)
            return SoftwareSearchResult.Empty(query);

        var hits = new List<SoftwareHit>();
        int withData = 0, unparseable = 0;
        var timestamp = document.Metadata.Timestamp;

        foreach (var machine in document.Machines)
        {
            if (CollectedSoftware(machine)) withData++;

            foreach (var entry in machine.Software)
            {
                if (name.Length > 0 && !Contains(entry.DisplayName, name)) continue;
                if (publisher is not null && !Contains(entry.Publisher, publisher)) continue;
                if (versionFilter && !SoftwareVersion.Satisfies(entry.Version, query.VersionOp, operand))
                {
                    // Only the entry's own unusable version is worth reporting; a half-typed operand excludes
                    // everything and that is already obvious from the empty result.
                    if (!SoftwareVersion.TryParse(entry.Version, out _)) unparseable++;
                    continue;
                }

                hits.Add(new SoftwareHit(
                    scanLabel, timestamp,
                    machine.Address, machine.Name, machine.Os.Caption,
                    entry.DisplayName, entry.Version, entry.Publisher, entry.InstallDate, entry.Source));
            }
        }

        Sort(hits);
        return new SoftwareSearchResult(query, hits, 1, document.Machines.Count, withData,
            DistinctMachines(hits), unparseable);
    }

    /// <summary>Combine per-document results into one. Lets a history sweep load, search and discard each scan in
    /// turn instead of holding every decompressed document in memory at once.
    ///
    /// Note what the counts mean once several scans are folded together: <c>MachinesSearched</c> counts machine
    /// *appearances* (a host present in five saved scans is counted five times), while <c>MachinesMatched</c> is
    /// distinct addresses, so it answers "how many machines have this" across the whole sweep.</summary>
    public static SoftwareSearchResult Merge(SoftwareQuery query, IEnumerable<SoftwareSearchResult> parts)
    {
        var hits = new List<SoftwareHit>();
        int scans = 0, machines = 0, withData = 0, unparseable = 0;

        foreach (var part in parts)
        {
            hits.AddRange(part.Hits);
            scans += part.ScansSearched;
            machines += part.MachinesSearched;
            withData += part.MachinesWithSoftwareData;
            unparseable += part.VersionUnparseable;
        }

        Sort(hits);
        return new SoftwareSearchResult(query, hits, scans, machines, withData, DistinctMachines(hits), unparseable);
    }

    /// <summary>Newest scan first, then numeric address order, then product name — so a merged sweep reads as
    /// "here is the current state, and here is what it used to be".</summary>
    private static void Sort(List<SoftwareHit> hits)
        => hits.Sort((a, b) =>
        {
            int byScan = b.ScanTimestamp.CompareTo(a.ScanTimestamp);
            if (byScan != 0) return byScan;
            int byAddress = a.AddressSortKey.CompareTo(b.AddressSortKey);
            if (byAddress != 0) return byAddress;
            int byName = string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase);
            return byName != 0 ? byName : string.Compare(a.Version, b.Version, StringComparison.OrdinalIgnoreCase);
        });

    private static int DistinctMachines(IEnumerable<SoftwareHit> hits)
        => hits.Select(h => h.MachineAddress).Distinct(StringComparer.OrdinalIgnoreCase).Count();

    private static bool CollectedSoftware(MachineDto machine)
        => machine.Collectors.Any(c => string.Equals(c.Name, SoftwareCollector, StringComparison.OrdinalIgnoreCase)
                                       && c.Status == CollectorStatus.Ok);

    private static bool Contains(string? value, string term)
        => value is not null && value.Contains(term, StringComparison.OrdinalIgnoreCase);
}
