using Microsoft.Data.SqlClient;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;

namespace SqlLogReader.SqlServer.Readers;

internal static class VssReader
{
    public static async Task ReadAsync(SqlConnection connection, LogMedia media, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("VSS requires Windows.");
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT SERVERPROPERTY('ComputerNamePhysicalNetBIOS'), f.physical_name,
                   l.vlf_sequence_number, l.vlf_begin_offset
            FROM sys.dm_db_log_info(DB_ID()) l JOIN sys.database_files f ON f.file_id=l.file_id
            WHERE f.type=1 AND l.vlf_active=1
            """;
        var files = new Dictionary<long, (string Path, long Offset)>();
        await using (var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                if (!string.Equals(Environment.MachineName, reader[0].ToString(), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("VSS requires a local SQL Server.");
                files[Convert.ToInt64(reader[2])] = (reader.GetString(1), reader.GetInt64(3));
            }
        }
        var requests = new Dictionary<string, long>();
        string? path = null;
        foreach (var lsn in media.Lsns)
        {
            var fields = lsn.Split(':');
            if (!files.TryGetValue(Convert.ToInt64(fields[0], 16), out var file)) continue;
            path ??= file.Path;
            if (path != file.Path || !Path.IsPathFullyQualified(path) || path[1] != ':' ||
                !path.EndsWith(".ldf", StringComparison.OrdinalIgnoreCase) || Path.GetFullPath(path) != path)
                throw new InvalidOperationException("VSS requires one local .ldf on a drive-letter volume.");
            requests.Add(lsn, checked(file.Offset + Convert.ToInt64(fields[1], 16) * 512));
        }
        if (requests.Count == 0) return;
        token.ThrowIfCancellationRequested();
        string name = "SqlLogReader-" + Guid.NewGuid().ToString("N");
        await using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var resource = new StreamReader(typeof(VssReader).Assembly.GetManifestResourceStream(
            "SqlLogReader.SqlServer.Readers.Snapshot.ps1")!);
        // Only a generated pipe identifier enters the script. Paths and bytes are data.
        string script = resource.ReadToEnd().Replace("__PIPE__", name);
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,
            @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
            Arguments = "-NoProfile -NonInteractive -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(script))
        };
        using var helper = Process.Start(start) ?? throw new IOException("Could not start VSS.");
        var exit = helper.WaitForExitAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var connected = pipe.WaitForConnectionAsync(timeout.Token);
        if (await Task.WhenAny(connected, exit) == exit || !connected.IsCompletedSuccessfully)
            throw new IOException("The VSS helper could not connect.");
        using var input = new StreamReader(pipe, Encoding.ASCII, false, 4096, true);
        using var output = new StreamWriter(pipe, Encoding.ASCII, 4096, true) { AutoFlush = true };
        output.WriteLine(Convert.ToBase64String(Encoding.Unicode.GetBytes(path!)));
        output.WriteLine(requests.Count);
        foreach (var (lsn, offset) in requests)
            output.WriteLine($"{offset} {media.Prefix(lsn)}");
        // Once started, let cleanup finish even when the user cancels.
        foreach (var lsn in requests.Keys)
        {
            string? line = await input.ReadLineAsync().ConfigureAwait(false);
            if (line == null || line.StartsWith("ERROR ")) throw new IOException(line ?? "VSS failed.");
            if (line != "-") media.AcceptRestored(lsn, Convert.FromBase64String(line));
        }
        string? status = await input.ReadLineAsync().ConfigureAwait(false);
        await exit.ConfigureAwait(false);
        if (status != "OK" || helper.ExitCode != 0) throw new IOException(status ?? "Check VSS snapshot cleanup.");
        token.ThrowIfCancellationRequested();
    }
}
