using System.Windows;
using CommunityToolkit.Mvvm.Input;
using Marco.Export;
using Marco.Export.History;

namespace Marco.App.ViewModels;

public partial class MainViewModel
{
    /// <summary>The collector a targeted software scan runs — nothing else. Case-insensitive to match the name
    /// comparison both inventory runners do.</summary>
    internal static readonly IReadOnlySet<string> SoftwareOnlyCollectors =
        new HashSet<string>(new[] { "InstalledSoftware" }, StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether a run's effective collector set was exactly the software one, which is what makes its
    /// saved document a software census rather than a full snapshot.</summary>
    private static bool IsSoftwareOnly(IReadOnlySet<string> collectors)
        => collectors.Count == 1 && collectors.Contains("InstalledSoftware");

    /// <summary>One search window at a time; unlike the machine detail windows it holds no Machine references, so
    /// it survives a Clear or a reload and never needs closing from here.</summary>
    private Marco.App.Views.SoftwareSearchWindow? _searchWindow;

    [RelayCommand]
    private void OpenSoftwareSearch()
    {
        if (_searchWindow is { } open)
        {
            if (open.WindowState == WindowState.Minimized) open.WindowState = WindowState.Normal;
            open.Activate();
            return;
        }

        var viewModel = new SoftwareSearchViewModel(this);
        var window = new Marco.App.Views.SoftwareSearchWindow(viewModel) { Owner = Application.Current.MainWindow };
        window.Closed += (_, _) =>
        {
            viewModel.Close();
            _searchWindow = null;
        };
        _searchWindow = window;
        window.Show();
    }

    // --- Surface the search window needs from the main view-model ---

    /// <summary>Everything in the grid (not just the filtered view) as a document the search engine can read.</summary>
    internal ScanDocument CurrentResultsDocument() => BuildDocument(filteredOnly: false);

    internal ScanHistoryStore SearchHistoryStore => HistoryStore;

    internal string ExportsDirectory => _paths.ExportsDirectory;

    /// <summary>True while discovery or inventory is in flight — the grid is moving, so nothing should be
    /// searched or started against it.</summary>
    internal bool IsRunActive => IsRunning;

    /// <summary>Discovery over <paramref name="targets"/> followed by a software-only inventory, replacing the
    /// grid. Deliberately the full Start path rather than a re-inventory of the hosts already on screen: that
    /// would save over the current run's history entry (<see cref="SaveRunToHistory"/> reuses the run id) and
    /// leave each machine's collector list mixing this run's results with the previous one's.
    /// The main window's target box is set to <paramref name="targets"/> — this is a real run and the window has
    /// to say what it scanned. Returns false when a run is already in flight; completes when the whole run does.</summary>
    internal async Task<bool> RunSoftwareOnlyScanAsync(string targets)
    {
        if (IsRunning) return false;
        TargetsText = targets;
        await StartScanCoreAsync(SoftwareOnlyCollectors);
        return true;
    }

    /// <summary>Select a machine by address and open its detail window. False when that host isn't in the grid —
    /// the usual case for a hit that came out of saved history.</summary>
    internal bool RevealMachine(string address)
    {
        var match = Machines.FirstOrDefault(m => string.Equals(m.Address, address, StringComparison.OrdinalIgnoreCase));
        if (match is null) return false;
        SelectedMachine = match;
        OpenMachineDetail(match);
        return true;
    }
}
