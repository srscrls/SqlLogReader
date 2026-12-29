using SqlLogReader.SqlServer.Readers;
using SqlLogReader.ViewModels;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace SqlLogReader;

public partial class MainWindow : Window
{
    private void BrowseBackup(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Filter = "Transaction log backups (*.trn)|*.trn|All files (*.*)|*.*" };
        if (dialog.ShowDialog(this) == true)
            ((MainViewModel)DataContext).BackupPath = string.Join(Environment.NewLine, dialog.FileNames);
    }

    private CommandDetailsWindow? details;

    private void OpenDetails(object sender, RoutedEventArgs e)
    {
        if (((MainViewModel)DataContext).SelectedCommand == null) return;
        if (details == null)
        {
            details = new CommandDetailsWindow { Owner = this, DataContext = DataContext };
            details.Closed += (_, _) => details = null;
            details.Show();
        }
        if (details.WindowState == WindowState.Minimized) details.WindowState = WindowState.Normal;
        details.Activate();
    }

    private void CommandKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        OpenDetails(sender, e);
    }

    private void CommandDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(CommandGrid, (DependencyObject)e.OriginalSource) is DataGridRow)
            OpenDetails(sender, e);
    }

    private void SelectContextRow(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(CommandGrid, (DependencyObject)e.OriginalSource) is DataGridRow row)
            CommandGrid.SelectedItem = row.Item;
    }

    private void CommandSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CommandGrid.SelectedItem is { } item) CommandGrid.ScrollIntoView(item);
    }

    public MainWindow()
    {
        InitializeComponent();
        var model = new MainViewModel(new TransactionLogReader());
        DataContext = model;
        Closed += (_, _) => model.ReadCommand.Cancel();
    }
}
