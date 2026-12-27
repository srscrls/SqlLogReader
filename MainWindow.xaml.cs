using SqlLogReader.SqlServer.Readers;
using SqlLogReader.ViewModels;
using System.Windows;

namespace SqlLogReader;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        var model = new MainViewModel(new TransactionLogReader());
        DataContext = model;
        Closed += (_, _) => model.ReadCommand.Cancel();
    }
}
