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
        ValuesGrid.TargetUpdated += (_, _) =>
        {
            CopyStatus.Text = "";
            var row = (DataContext as MainViewModel)?.SelectedCommand?.Row;
            BeforeColumn.Visibility = row?.Operation == "LOP_INSERT_ROWS" ? Visibility.Collapsed : Visibility.Visible;
            AfterColumn.Visibility = row?.Operation == "LOP_DELETE_ROWS" ? Visibility.Collapsed : Visibility.Visible;
            AfterColumn.Header = row?.Operation == "LOP_INSERT_ROWS" ? "Value" : "After";
        };
    }

    private void ToggleSql(object sender, RoutedEventArgs e)
    {
        bool restore = ValuesPanel.Visibility == Visibility.Collapsed;
        bool command = sender == CommandExpand;
        CommandPanel.Visibility = restore || command ? Visibility.Visible : Visibility.Collapsed;
        UndoPanel.Visibility = restore || !command ? Visibility.Visible : Visibility.Collapsed;
        ValuesPanel.Visibility = restore ? Visibility.Visible : Visibility.Collapsed;
        CommandRow.Height = new GridLength(restore || command ? 6 : 0, GridUnitType.Star);
        UndoRow.Height = new GridLength(restore || !command ? 5 : 0, GridUnitType.Star);
        CommandExpand.Content = UndoExpand.Content = restore ? "Expand" : "Restore";
        Layout.MinHeight = restore ? 436 : 0;
        Sections.ScrollToTop();
    }

    private void CopySection(object sender, RoutedEventArgs e)
    {
        var model = (MainViewModel)DataContext;
        if (model.SelectedCommand is not { } command) return;
        var text = ((Button)sender).Tag switch
        {
            "Command" => command.Row.CommandSql,
            "Undo" => command.Row.UndoSql,
            "Values" when command.Row.Values.Count == 0 => command.Row.Details,
            "Values" when command.Row.IsUpdate => string.Join(Environment.NewLine, model.Comparison.Select(v =>
                $"{v.Name}\t{v.Type}\t{v.Before}\t{v.After}").Prepend("Column\tType\tBefore\tAfter")),
            "Values" when command.Name == "INSERT" => string.Join(Environment.NewLine, model.Comparison.Select(v =>
                $"{v.Name}\t{v.Type}\t{v.After}").Prepend("Column\tType\tValue")),
            "Values" => string.Join(Environment.NewLine, model.Comparison.Select(v =>
                $"{v.Name}\t{v.Type}\t{v.Before}").Prepend("Column\tType\tBefore")),
            _ => string.Join(Environment.NewLine, command.Entries.Select(r =>
                $"{r.Lsn}\t{r.Operation}\t{r.Context}\t{r.IndexName ?? "Heap"}\t{r.PageId}\t{r.SlotId}\t{r.Length}")
                .Prepend("LSN\tOperation\tContext\tIndex\tPage ID\tSlot\tBytes"))
        };
        if (string.IsNullOrEmpty(text)) { CopyStatus.Text = "Nothing to copy"; return; }
        try { Clipboard.SetText(text); CopyStatus.Text = "Copied"; }
        catch (ExternalException) { CopyStatus.Text = "Clipboard busy. Try again."; }
    }

    private void CloseDetails(object sender, RoutedEventArgs e) => Close();
    private void DetailsKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Close();
    }
}
