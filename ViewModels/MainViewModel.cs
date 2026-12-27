using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SqlLogReader.Core.Interfaces;
using SqlLogReader.Core.Models;
using SqlLogReader.Engine;

namespace SqlLogReader.ViewModels;

public partial class MainViewModel(ITransactionLogReader reader) : ObservableObject
{
    [ObservableProperty] private string server = "localhost";
    [ObservableProperty] private string database = "";
    [ObservableProperty] private string rowLimit = "1000";
    [ObservableProperty] private bool trustServerCertificate;
    [ObservableProperty] private string status = "Enter a test database to begin.";
    [ObservableProperty] private IReadOnlyList<LogRecord> rows = Array.Empty<LogRecord>();

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task ReadAsync(CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(Server) || string.IsNullOrWhiteSpace(Database)
            || !int.TryParse(RowLimit, out var limit) || limit is < 1 or > 10000)
        {
            Status = "Enter a server, a database and a row limit between 1 and 10,000.";
            return;
        }

        Rows = Array.Empty<LogRecord>();
        Status = "Reading transaction log…";
        try
        {
            var result = await reader.ReadAsync(Server, Database, limit, TrustServerCertificate, token);
            token.ThrowIfCancellationRequested();
            Rows = result;
            Status = $"{Rows.Count:N0} records · {LogSummary.CountTransactionIds(Rows):N0} distinct non-zero transaction IDs in sample";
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
