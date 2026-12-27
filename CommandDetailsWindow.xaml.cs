using SqlLogReader.ViewModels;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace SqlLogReader;

public partial class CommandDetailsWindow : Window
{
    public CommandDetailsWindow()
    {
        InitializeComponent();
        ValuesGrid.TargetUpdated += (_, _) => CopyStatus.Text = "";
    }

    private void CopyTab(object sender, RoutedEventArgs e)
    {
        var model = (MainViewModel)DataContext;
        if (model.SelectedCommand is not { } command) return;
        var text = Tabs.SelectedIndex switch
        {
            0 when command.Row.Values.Count == 0 => command.Row.Details,
            0 => string.Join(Environment.NewLine, model.Comparison.Select(v =>
                $"{v.Name}\t{v.Type}\t{v.Before}\t{v.After}").Prepend("Column\tType\tBefore\tAfter")),
            1 => command.Row.CommandSql,
            2 => command.Row.UndoSql,
            _ => string.Join(Environment.NewLine, command.Entries.Select(r =>
                $"{r.Lsn}\t{r.Operation}\t{r.Context}\t{r.IndexName ?? "Heap"}\t{r.PageId}\t{r.SlotId}\t{r.Length}")
                .Prepend("LSN\tOperation\tContext\tIndex\tPage ID\tSlot\tBytes"))
        };
        if (string.IsNullOrEmpty(text)) { CopyStatus.Text = "Nothing to copy"; return; }
        try { Clipboard.SetText(text); CopyStatus.Text = "Copied"; }
        catch (ExternalException) { CopyStatus.Text = "Clipboard busy. Try again."; }
    }

    private void ClearCopyStatus(object sender, SelectionChangedEventArgs e) => CopyStatus.Text = "";
    private void CloseDetails(object sender, RoutedEventArgs e) => Close();
    private void DetailsKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Close();
    }
}
