using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Marco.App.ViewModels;
using Marco.Export.Search;

namespace Marco.App.Views;

/// <summary>Cross-machine installed-software search. Modeless and owned by the main window (so it closes with the
/// app); Esc closes it. One instance, tracked by MainViewModel so a second open just activates this one.</summary>
public partial class SoftwareSearchWindow : Window
{
    public SoftwareSearchWindow(SoftwareSearchViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
            return;
        }
        base.OnKeyDown(e);
    }

    private void OnHitRowDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // Same walk as the main grid: column headers and empty space terminate at null, so only a real hit row
        // counts as an open gesture.
        var node = e.OriginalSource as DependencyObject;
        while (node is not null and not DataGridRow)
            node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
        if (node is DataGridRow { DataContext: SoftwareHit hit }
            && DataContext is SoftwareSearchViewModel vm
            && vm.RevealHitCommand.CanExecute(hit))
        {
            vm.RevealHitCommand.Execute(hit);
        }
    }
}
