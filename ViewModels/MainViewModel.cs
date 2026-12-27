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
    [ObservableProperty] private ListCollectionView rows = new(Array.Empty<LogRecord>());
    [ObservableProperty] private string visibleCount = "0 of 0";
    [ObservableProperty] private string gridError = "";

    public MainViewModel(ITransactionLogReader reader)
    {
        this.reader = reader;
        GridFilter.PropertyChanged += (_, _) => ApplyGridFilter();
    }

    private void ApplyGridFilter()
    {
        try
        {
            var filter = GridFilter.Build();
            Rows.Filter = item => filter.Matches((LogRecord)item);
            GridError = "";
        }
        catch (FormatException ex)
        {
            GridError = ex.Message;
            Rows.Filter = _ => false;
        }
        VisibleCount = $"{Rows.Count:N0} of {Rows.SourceCollection.Cast<LogRecord>().Count():N0}";
    }
    [ObservableProperty] private string server = "localhost";
    [ObservableProperty] private string database = "";
    [ObservableProperty] private string backupPath = "";
    [ObservableProperty] private string rowLimit = "1000";
    [ObservableProperty] private bool trustServerCertificate;
    [ObservableProperty] private string status = "Enter a test database to begin.";

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task ReadAsync(CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(Server) || string.IsNullOrWhiteSpace(Database)
            || !int.TryParse(RowLimit, out var limit) || limit is < 1 or > 10000)
        {
            Status = "Enter a server, a database and a row limit between 1 and 10,000.";
            return;
        }

        LogFilter filter;
        try { filter = ReadFilter.Build(); }
        catch (FormatException ex) { Status = ex.Message; return; }
        Rows = new(Array.Empty<LogRecord>());
        ApplyGridFilter();
        string? path = string.IsNullOrWhiteSpace(BackupPath) ? null : BackupPath.Trim();
        string source = path == null ? "Live log" : "Log backup";
        Status = path == null ? "Reading transaction log…" : "Reading log backup…";
        try
        {
            var result = await reader.ReadAsync(Server, Database, limit, TrustServerCertificate, token,
                backupPath: path, filter: filter);
            token.ThrowIfCancellationRequested();
            var decoded = await Task.Run(() => RowDecoder.DecodeSample(result, token), token);
            token.ThrowIfCancellationRequested();
            Rows = new(decoded);
            ApplyGridFilter();
            Status = $"{source} · {decoded.Length:N0} loaded · {LogSummary.CountTransactionIds(decoded):N0} transaction IDs · {decoded.Count(r => r.DecodeStatus == "Decoded")} decoded rows";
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
