using Marco.Core.Inventory;
using Marco.Core.Model;

namespace Marco.Export.Search;

/// <summary>What to look for. <paramref name="NameTerm"/> and <paramref name="PublisherTerm"/> are
/// case-insensitive substrings (an empty publisher term means "any publisher"); the version filter is inert
/// unless <paramref name="VersionOp"/> is something other than <see cref="VersionOperator.Any"/>.</summary>
public sealed record SoftwareQuery(
    string NameTerm,
    string? PublisherTerm = null,
    VersionOperator VersionOp = VersionOperator.Any,
    string? VersionOperand = null)
{
    /// <summary>"Acme Reader, publisher contains Acme, version &lt; 12" — for the summary line and the export.</summary>
    public string Description
    {
        get
        {
            var text = $"name contains \"{NameTerm.Trim()}\"";
            if (!string.IsNullOrWhiteSpace(PublisherTerm))
                text += $", publisher contains \"{PublisherTerm!.Trim()}\"";
            if (VersionOp != VersionOperator.Any && !string.IsNullOrWhiteSpace(VersionOperand))
                text += $", version {SoftwareVersion.Symbol(VersionOp)} {VersionOperand!.Trim()}";
            return text;
        }
    }
}

/// <summary>One matching install on one machine, flattened for a cross-machine grid — deliberately a value
/// snapshot rather than a reference to a live <see cref="Machine"/>, so a result list stays valid after the grid
/// is cleared or another scan is loaded. <paramref name="ScanLabel"/> names where it came from ("current scan",
/// or a saved run's file name).</summary>
public sealed record SoftwareHit(
    string ScanLabel,
    DateTime ScanTimestamp,
    string MachineAddress,
    string? MachineName,
    string? OsCaption,
    string DisplayName,
    string? Version,
    string? Publisher,
    DateTime? InstallDate,
    SoftwareSource Source)
{
    /// <summary>Hostname when known, else the address — the same convention as <see cref="Machine.DisplayName"/>.</summary>
    public string MachineDisplayName => string.IsNullOrWhiteSpace(MachineName) ? MachineAddress : MachineName!;

    /// <summary>Numeric address order for the results grid, the same key the main grid sorts on.</summary>
    public long AddressSortKey => Machine.ComputeSortKey(MachineAddress);
}

/// <summary>
/// The outcome of a search. The counts exist to keep the answer honest: <paramref name="MachinesWithSoftwareData"/>
/// only counts machines whose InstalledSoftware collector actually reported Ok, so "0 machines have it" can be told
/// apart from "nobody collected software". <paramref name="VersionUnparseable"/> counts name-matching entries that
/// an active version filter had to drop because their version string wasn't a version at all.
/// </summary>
public sealed record SoftwareSearchResult(
    SoftwareQuery Query,
    IReadOnlyList<SoftwareHit> Hits,
    int ScansSearched,
    int MachinesSearched,
    int MachinesWithSoftwareData,
    int MachinesMatched,
    int VersionUnparseable)
{
    public static SoftwareSearchResult Empty(SoftwareQuery query)
        => new(query, Array.Empty<SoftwareHit>(), 0, 0, 0, 0, 0);

    /// <summary>One line for the search window: what was found, over how much, and what was excluded.</summary>
    public string Summary
    {
        get
        {
            var text = Hits.Count == 0
                ? $"No matches for {Query.Description}."
                : $"{Hits.Count} match(es) on {MachinesMatched} machine(s) — {Query.Description}.";
            text += $" Searched {MachinesSearched} machine(s) across {ScansSearched} scan(s);"
                + $" {MachinesWithSoftwareData} had installed-software data.";
            if (VersionUnparseable > 0)
                text += $" {VersionUnparseable} name match(es) had no comparable version and were excluded.";
            return text;
        }
    }
}
