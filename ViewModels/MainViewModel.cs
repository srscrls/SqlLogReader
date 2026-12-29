using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SqlLogReader.Core.Interfaces;
using SqlLogReader.Core.Models;
using SqlLogReader.Engine;
using System.Windows.Data;

namespace SqlLogReader.ViewModels;

public partial class MainViewModel : ObservableObject
{
    private readonly ITransactionLogReader reader;
    public LogFilterViewModel ReadFilter { get; } = new();
    public LogFilterViewModel GridFilter { get; } = new();
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ActiveFilter)), NotifyPropertyChangedFor(nameof(GridMode))]
    private bool sqlMode;
    public bool GridMode { get => !SqlMode; set => SqlMode = !value; }
    public LogFilterViewModel ActiveFilter => SqlMode ? ReadFilter : GridFilter;
    private string? appliedSql;
    public string FilterSummary => $"Grid: {GridFilter.Summary}   ·   SQL: {appliedSql ?? ReadFilter.Summary}" +
        (appliedSql != null && appliedSql != ReadFilter.Summary ? " (changes pending)" : "");

    [ObservableProperty] private ListCollectionView rows = new(Array.Empty<LogRecord>());
    [ObservableProperty] private ListCollectionView commands = new(Array.Empty<LogCommand>());
    [ObservableProperty] private ListCollectionView ddl = new(Array.Empty<DdlOperation>());
    [ObservableProperty] private string visibleCount = "0 of 0";
    [ObservableProperty] private int selectedView;
    [ObservableProperty] private LogCommand? selectedCommand;
    [ObservableProperty] private bool changedOnly;
    [ObservableProperty] private bool relatedOnly;
    [ObservableProperty] private string gridError = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(UseBackup))] private int sourceIndex;
    public bool UseBackup => SourceIndex == 1;
    private HashSet<string>? relatedLsns;

    public IEnumerable<DecodedValue> Comparison =>
        SelectedCommand?.Row.Values.Where(v => !ChangedOnly || v.Changed) ?? [];

    partial void OnChangedOnlyChanged(bool value) => OnPropertyChanged(nameof(Comparison));
    partial void OnSelectedCommandChanged(LogCommand? value)
    {
        OnPropertyChanged(nameof(Comparison));
        UpdateNavigation();
    }

    partial void OnSelectedViewChanged(int value)
    {
        if (value != 1 && RelatedOnly) ShowAll();
        UpdateCount();
    }

    private void UpdateCount()
    {
        var view = SelectedView switch { 1 => Rows, 2 => Ddl, _ => Commands };
        VisibleCount = $"{view.Count:N0} of {((Array)view.SourceCollection).Length:N0}";
        OnPropertyChanged(nameof(CommandHeader));
        OnPropertyChanged(nameof(LogHeader));
        OnPropertyChanged(nameof(DdlHeader));
        UpdateNavigation();
    }

    public string CommandHeader => $"Commands ({Commands.Count:N0})";
    public string DdlHeader => $"DDL operations ({Ddl.Count:N0})";
    public string LogHeader => $"{(RelatedOnly ? "Related log entries" : "All log entries")} ({Rows.Count:N0})";
    public bool CanGoBack => SelectedCommand != null && Commands.IndexOf(SelectedCommand) > 0;
    public bool CanGoForward
    {
        get
        {
            int index = SelectedCommand == null ? -1 : Commands.IndexOf(SelectedCommand);
            return index >= 0 && index + 1 < Commands.Count;
        }
    }

    private void UpdateNavigation()
    {
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
    }

    [RelayCommand]
    private void Navigate(string direction)
    {
        if (SelectedCommand == null) return;
        int index = Commands.IndexOf(SelectedCommand) + (direction == "Next" ? 1 : -1);
        if (index >= 0 && index < Commands.Count)
            SelectedCommand = (LogCommand)Commands.GetItemAt(index);
    }

    [RelayCommand]
    private void ShowRelated()
    {
        if (SelectedCommand == null) return;
        relatedLsns = SelectedCommand.Entries.Select(r => r.Lsn).ToHashSet();
        RelatedOnly = true;
        SelectedView = 1;
        ApplyGridFilter();
    }

    [RelayCommand]
    private void ShowAll()
    {
        relatedLsns = null;
        RelatedOnly = false;
        ApplyGridFilter();
    }

    public MainViewModel(ITransactionLogReader reader)
    {
        this.reader = reader;
        GridFilter.PropertyChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(FilterSummary));
            ShowAll();
        };
        ReadFilter.PropertyChanged += (_, _) => OnPropertyChanged(nameof(FilterSummary));
    }

    private void ApplyGridFilter()
    {
        try
        {
            var filter = GridFilter.Build();
            // Related entries include index maintenance even when the grid shows UPDATE only.
            Rows.Filter = item => relatedLsns?.Contains(((LogRecord)item).Lsn) ?? filter.Matches((LogRecord)item);
            Commands.Filter = item => filter.Matches(((LogCommand)item).Row);
            Ddl.Filter = item =>
            {
                var op = (DdlOperation)item;
                return filter.Matches(op.Row with { TableName = op.ObjectName });
            };
            GridError = "";
        }
        catch (FormatException ex)
        {
            GridError = ex.Message;
            Rows.Filter = _ => false;
            Commands.Filter = _ => false;
            Ddl.Filter = _ => false;
        }
        if (SelectedCommand != null && !Commands.Contains(SelectedCommand)) SelectedCommand = null;
        UpdateCount();
    }

    [ObservableProperty] private string server = "localhost";
    [ObservableProperty] private string database = "";
    [ObservableProperty] private string backupPath = "";
    [ObservableProperty] private string rowLimit = "1000";
    [ObservableProperty] private bool trustServerCertificate;
    [ObservableProperty] private bool useVss;
    [ObservableProperty] private bool useBackupPages;
    [ObservableProperty] private string status = "Enter a test database to begin.";

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task ReadAsync(CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(Server) || string.IsNullOrWhiteSpace(Database)
            || !int.TryParse(RowLimit, out var limit) || limit < 1)
        {
            Status = "Enter a server, a database and a row limit of at least 1.";
            return;
        }

        LogFilter filter;
        try { filter = ReadFilter.Build(); }
        catch (FormatException ex) { Status = ex.Message; return; }
        if (limit > filter.MaxRows) { Status = $"Maximum row limit for this SQL filter is {filter.MaxRows:N0}."; return; }
        if (UseBackup && string.IsNullOrWhiteSpace(BackupPath)) { Status = "Enter a SQL Server backup path."; return; }
        var summary = ReadFilter.Summary;
        var timer = System.Diagnostics.Stopwatch.StartNew();
        SelectedCommand = null;
        Rows = new(Array.Empty<LogRecord>());
        Commands = new(Array.Empty<LogCommand>());
        Ddl = new(Array.Empty<DdlOperation>());
        ShowAll();
        var paths = UseBackup ? BackupPath.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : null;
        string source = paths == null ? "Live log" : paths.Length == 1 ? "Log backup" : $"{paths.Length} log backups";
        Status = paths == null ? "Reading transaction log…" : "Reading log backup…";
        try
        {
            var result = await reader.ReadAsync(Server, Database, limit, TrustServerCertificate, token,
                backupPaths: paths, filter: filter, useVss: paths == null && UseVss,
                useBackupPages: paths != null && UseBackupPages);
            token.ThrowIfCancellationRequested();
            var (decoded, groups, operations) = await Task.Run(() =>
            {
                var records = RowDecoder.DecodeSample(result, token);
                return (records, LogCommand.Group(records), DdlDecoder.Decode(result));
            }, token);
            token.ThrowIfCancellationRequested();
            Rows = new(decoded);
            Commands = new(groups);
            Ddl = new(operations);
            if (filter.Operation == "DDL") SelectedView = 2;
            appliedSql = summary;
            OnPropertyChanged(nameof(FilterSummary));
            ApplyGridFilter();
            Status = $"{source} · {decoded.Length:N0} entries · {LogSummary.CountTransactionIds(decoded):N0} transaction IDs · {groups.Length:N0} row changes · {groups.Count(g => g.Row.CommandSql != null):N0} reconstructed · {operations.Length:N0} DDL operations · {timer.Elapsed.TotalSeconds:0.00}s";
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            Status = "Read cancelled.";
        }
        catch (Exception ex)
        {
            Status = $"Read failed. {ex.Message}";
        }
    }
}
