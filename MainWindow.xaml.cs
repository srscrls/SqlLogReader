using SqlLogReader.SqlServer.Readers;
using SqlLogReader.ViewModels;
using System.Windows;

namespace SqlLogReader;

public partial class MainWindow : Window
{
    private void BrowseBackup(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "Transaction log backups (*.trn)|*.trn|All files (*.*)|*.*" };
        if (dialog.ShowDialog(this) == true)
            ((MainViewModel)DataContext).BackupPath = dialog.FileName;
    }

    private void ClearBackup(object sender, RoutedEventArgs e) =>
        ((MainViewModel)DataContext).BackupPath = "";

    public MainWindow()
    {
        InitializeComponent();
        var model = new MainViewModel(new TransactionLogReader());
        DataContext = model;
        Closed += (_, _) => model.ReadCommand.Cancel();
    }
}
