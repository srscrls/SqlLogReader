using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SqlLogReader.Core.Models;

namespace SqlLogReader.ViewModels;

public partial class LogFilterViewModel : ObservableObject
{
    public string[] Operations { get; } = ["All", "INSERT", "UPDATE", "DELETE", "LOP_INSERT_ROWS", "LOP_DELETE_ROWS",
        "LOP_MODIFY_ROW", "LOP_MODIFY_COLUMNS", "LOP_BEGIN_XACT", "LOP_COMMIT_XACT", "LOP_ABORT_XACT"];

    public string[] Statuses { get; } = ["All", "Committed", "Rolled back", "Open", "Unknown"];
    [ObservableProperty] private string transactionStatus = "All";
    [ObservableProperty] private string username = "";
    [ObservableProperty] private bool hideZero = true;
    [ObservableProperty] private bool hideSystem = true;
    [ObservableProperty] private string operation = "All";
    [ObservableProperty] private string table = "";
    [ObservableProperty] private string transactionId = "";
    [ObservableProperty] private string from = "";
    [ObservableProperty] private string until = "";

    public string Summary
    {
        get
        {
            var parts = new List<string>();
            if (Operation.Length > 0 && Operation != "All") parts.Add(Operation);
            if (TransactionStatus != "All") parts.Add(TransactionStatus);
            if (Username.Length > 0) parts.Add($"user {Username}");
            if (Table.Length > 0) parts.Add($"table {Table}");
            if (TransactionId.Length > 0) parts.Add(TransactionId);
            if (From.Length > 0) parts.Add($"from {From}");
            if (Until.Length > 0) parts.Add($"until {Until}");
            if (HideZero) parts.Add("hide ID 0");
            if (HideSystem) parts.Add("hide system");
            return parts.Count == 0 ? "All" : string.Join(", ", parts);
        }
    }

    public LogFilter Build()
    {
        var start = LogFilter.ParseTime(From);
        var end = LogFilter.ParseTime(Until);
        if (start >= end) throw new FormatException("From must be earlier than Until.");
        var op = Operation.Trim().ToUpperInvariant() switch
        {
            "ALL" => "",
            "INSERT" => "LOP_INSERT_ROWS",
            "DELETE" => "LOP_DELETE_ROWS",
            var operationName => operationName
        };
        return new(op, Table.Trim(), TransactionId.Trim(), start, end,
            TransactionStatus == "All" ? "" : TransactionStatus, Username.Trim(), HideZero, HideSystem);
    }

    [RelayCommand]
    private void Clear()
    {
        Operation = "All";
        TransactionStatus = "All";
        HideZero = HideSystem = false;
        Username = Table = TransactionId = From = Until = "";
    }
}
