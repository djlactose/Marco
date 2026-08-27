using System.ComponentModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Marco.Core.Inventory;
using Marco.Export.Search;

namespace Marco.App.ViewModels;

/// <summary>Where a search looks. The three answer different questions: what is installed now, what was installed
/// when a past run was saved, and what is installed on a range nobody has scanned yet.</summary>
public enum SoftwareSearchScope
{
    CurrentResults,
    SavedHistory,
    LiveScan,
}

/// <summary>A pickable scope with the wording shown in the window (a plain record so the ComboBox needs no
/// converter).</summary>
public sealed record ScopeChoice(SoftwareSearchScope Value, string Label, string Hint);

/// <summary>A pickable version comparison, same reason.</summary>
public sealed record VersionOperatorChoice(VersionOperator Value, string Label);

/// <summary>
/// Drives the installed-software search window: builds a <see cref="SoftwareQuery"/>, runs it against whichever
/// scope is selected, and holds the flat hit list. Hits are value snapshots, not live Machine references, so the
/// window keeps working after the grid is cleared or another scan is loaded.
/// </summary>
public partial class SoftwareSearchViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private CancellationTokenSource? _cts;
    private SoftwareSearchResult? _result;

    public SoftwareSearchViewModel(MainViewModel main)
    {
        _main = main;
        _main.PropertyChanged += OnMainPropertyChanged;
        TargetsText = main.TargetsText;
    }

    private static readonly ScopeChoice[] Scopes =
    {
        new(SoftwareSearchScope.CurrentResults, "Current results",
            "Searches the machines in the main window. No network traffic."),
        new(SoftwareSearchScope.SavedHistory, "Saved scan history",
            "Searches every saved run in the scans folder. Reads them from disk one at a time."),
        new(SoftwareSearchScope.LiveScan, "Scan now (installed software only)",
            "Runs a real scan of the targets below, collecting only installed software. Replaces the main window's results."),
    };

    private static readonly VersionOperatorChoice[] Operators =
    {
        new(VersionOperator.Any, "(any version)"),
        new(VersionOperator.LessThan, "version <"),
        new(VersionOperator.LessOrEqual, "version <="),
        new(VersionOperator.Equal, "version ="),
        new(VersionOperator.GreaterOrEqual, "version >="),
        new(VersionOperator.GreaterThan, "version >"),
    };

    public IReadOnlyList<ScopeChoice> ScopeChoices => Scopes;
    public IReadOnlyList<VersionOperatorChoice> VersionOperatorChoices => Operators;

    // --- Query ---
    [ObservableProperty] private string _nameTerm = "";
    [ObservableProperty] private string _publisherTerm = "";
    [ObservableProperty] private string _versionOperand = "";
    [ObservableProperty] private VersionOperatorChoice _selectedVersionOperator = Operators[0];

    // --- Scope ---
    [ObservableProperty] private ScopeChoice _selectedScope = Scopes[0];
    /// <summary>Targets for the live scan; seeded from the main window so the common case is one click.</summary>
    [ObservableProperty] private string _targetsText = "";

    // --- Results / run state ---
    [ObservableProperty] private IReadOnlyList<SoftwareHit> _hits = Array.Empty<SoftwareHit>();
    [ObservableProperty] private string _summary = "Type part of an application name and press Search.";
    [ObservableProperty] private bool _isSearching;
    [ObservableProperty] private double _progressFraction;

    public bool TargetsVisible => SelectedScope.Value == SoftwareSearchScope.LiveScan;

    partial void OnSelectedScopeChanged(ScopeChoice value) => OnPropertyChanged(nameof(TargetsVisible));

    partial void OnIsSearchingChanged(bool value) => RefreshCommands();

    private void OnMainPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.IsRunning) or null) RefreshCommands();
    }

    private void RefreshCommands()
    {
        SearchCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
        ExportCsvCommand.NotifyCanExecuteChanged();
        ExportJsonCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Called when the window closes: stop any sweep and stop listening to the main view-model, so a
    /// closed window can't keep a cancelled search alive or leak a handler onto a long-lived object.</summary>
    public void Close()
    {
        _main.PropertyChanged -= OnMainPropertyChanged;
        _cts?.Cancel();
    }

    // --- Search ---

    /// <summary>A scan in progress mutates the grid underneath us, so no scope is searchable mid-run.</summary>
    private bool CanSearch() => !IsSearching && !_main.IsRunActive;

    [RelayCommand(CanExecute = nameof(CanSearch))]
    private async Task SearchAsync()
    {
        var query = BuildQuery();
        if (query is null)
        {
            Summary = "Enter part of an application name, a publisher, or a version filter.";
            return;
        }

        // Confirm before the live scope: it puts real traffic on the network and discards the current grid.
        if (SelectedScope.Value == SoftwareSearchScope.LiveScan)
        {
            if (string.IsNullOrWhiteSpace(TargetsText))
            {
                Summary = "Enter one or more targets (a CIDR, a range, or host names) to scan.";
                return;
            }
            var answer = MessageBox.Show(
                $"Scan these targets, collecting installed software only?\n\n{TargetsText.Trim()}\n\n"
                + "This is a real scan and it replaces the results currently in the main window.",
                "Scan for installed software", MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (answer != MessageBoxResult.OK) { Summary = "Scan not started."; return; }
        }

        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        int unreadable = 0;

        try
        {
            IsSearching = true;
            ProgressFraction = 0;
            Hits = Array.Empty<SoftwareHit>();
            Summary = "Searching…";

            SoftwareSearchResult result;
            switch (SelectedScope.Value)
            {
                case SoftwareSearchScope.SavedHistory:
                    (result, unreadable) = await SearchHistoryAsync(query, ct);
                    break;

                case SoftwareSearchScope.LiveScan:
                    if (!await _main.RunSoftwareOnlyScanAsync(TargetsText))
                    {
                        Summary = "A scan is already running in the main window.";
                        return;
                    }
                    result = SearchCurrentResults(query);
                    break;

                default:
                    result = SearchCurrentResults(query);
                    break;
            }

            _result = result;
            Hits = result.Hits;
            Summary = result.Summary
                + (unreadable > 0 ? $" {unreadable} saved scan(s) could not be read and were skipped." : "");
        }
        catch (OperationCanceledException)
        {
            Summary = "Search cancelled.";
        }
        catch (Exception ex)
        {
            Summary = $"Search failed: {ex.Message}";
        }
        finally
        {
            IsSearching = false;
            ProgressFraction = 0;
            RefreshCommands();
        }
    }

    private bool CanCancel() => IsSearching;

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel() => _cts?.Cancel();

    /// <summary>Null when nothing was asked for — an empty box must not return every install on the network.</summary>
    private SoftwareQuery? BuildQuery()
    {
        var name = NameTerm?.Trim() ?? "";
        var publisher = string.IsNullOrWhiteSpace(PublisherTerm) ? null : PublisherTerm.Trim();
        var op = SelectedVersionOperator?.Value ?? VersionOperator.Any;
        var operand = string.IsNullOrWhiteSpace(VersionOperand) ? null : VersionOperand.Trim();
        if (op != VersionOperator.Any && operand is null) op = VersionOperator.Any;

        if (name.Length == 0 && publisher is null && op == VersionOperator.Any) return null;
        return new SoftwareQuery(name, publisher, op, operand);
    }

    private SoftwareSearchResult SearchCurrentResults(SoftwareQuery query)
        => SoftwareSearchEngine.Search(_main.CurrentResultsDocument(), query, "current scan");

    /// <summary>Sweeps the saved runs on a worker thread, loading and discarding one document at a time — holding
    /// every decompressed scan at once would be hundreds of megabytes. A file that vanished or won't decompress is
    /// counted and skipped rather than sinking the whole sweep.</summary>
    private async Task<(SoftwareSearchResult Result, int Unreadable)> SearchHistoryAsync(
        SoftwareQuery query, CancellationToken ct)
    {
        var store = _main.SearchHistoryStore;
        var entries = await Task.Run(() => store.List(), ct);
        if (entries.Count == 0) return (SoftwareSearchResult.Empty(query), 0);

        IProgress<double> progress = new Progress<double>(f => ProgressFraction = f);

        return await Task.Run(() =>
        {
            var parts = new List<SoftwareSearchResult>(entries.Count);
            int unreadable = 0;
            for (int i = 0; i < entries.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var document = store.LoadDocument(entries[i]);
                    parts.Add(SoftwareSearchEngine.Search(document, query, entries[i].File));
                }
                catch (Exception)
                {
                    unreadable++;
                }
                progress.Report((i + 1) / (double)entries.Count);
            }
            return (SoftwareSearchEngine.Merge(query, parts), unreadable);
        }, ct);
    }

    // --- Results ---

    /// <summary>Double-click a hit: select and open that machine, when it is still in the grid. A hit from a saved
    /// scan usually isn't, and saying so is more useful than doing nothing.</summary>
    [RelayCommand]
    private void RevealHit(SoftwareHit? hit)
    {
        if (hit is null) return;
        if (!_main.RevealMachine(hit.MachineAddress))
            Summary = $"{hit.MachineDisplayName} isn't in the current results — that hit came from {hit.ScanLabel}.";
    }

    private bool CanExport() => !IsSearching && _result is { Hits.Count: > 0 };

    [RelayCommand(CanExecute = nameof(CanExport))]
    private void ExportCsv() => Export("CSV", "CSV files (*.csv)|*.csv", ".csv",
        (result, path) => SoftwareSearchExporters.ExportCsv(result, path));

    [RelayCommand(CanExecute = nameof(CanExport))]
    private void ExportJson() => Export("JSON", "JSON files (*.json)|*.json", ".json",
        (result, path) => SoftwareSearchExporters.ExportJson(result, path));

    private void Export(string kind, string filter, string extension, Action<SoftwareSearchResult, string> write)
    {
        if (_result is not { } result) return;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = $"Export search results as {kind}",
            Filter = filter,
            FileName = $"marco-software-search-{DateTime.Now:yyyyMMdd-HHmm}{extension}",
            InitialDirectory = _main.ExportsDirectory,
        };
        if (dialog.ShowDialog() != true) return;
        try
        {
            write(result, dialog.FileName);
            Summary = $"Exported {result.Hits.Count} row(s) to {dialog.FileName}";
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, $"Export {kind}", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
