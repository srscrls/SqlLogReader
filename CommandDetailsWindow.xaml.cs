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

    private Button? focusedSql;

    private void ToggleSql(object sender, RoutedEventArgs e)
    {
        focusedSql = focusedSql == null ? (Button)sender : null;
        RefreshLayout();
    }

    private void SectionChanged(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized) return;
        if (!UndoPanel.IsExpanded && focusedSql == UndoExpand) focusedSql = null;
        RefreshLayout();
    }

    private void RefreshLayout()
    {
        bool normal = focusedSql == null;
        CommandPanel.Visibility = focusedSql == UndoExpand ? Visibility.Collapsed : Visibility.Visible;
        UndoPanel.Visibility = focusedSql == CommandExpand ? Visibility.Collapsed : Visibility.Visible;
        ValuesPanel.Visibility = normal ? Visibility.Visible : Visibility.Collapsed;
        CommandRow.Height = new GridLength(focusedSql == UndoExpand ? 0 : 6, GridUnitType.Star);
        UndoRow.Height = UndoPanel.IsExpanded && focusedSql != CommandExpand
            ? new GridLength(5, GridUnitType.Star) : GridLength.Auto;
        CommandExpand.Content = UndoExpand.Content = normal ? "Expand" : "Restore";
        Layout.MinHeight = normal ? 215 + (UndoPanel.IsExpanded ? 100 : 0) + (ValuesPanel.IsExpanded ? 147 : 0) : 0;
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
