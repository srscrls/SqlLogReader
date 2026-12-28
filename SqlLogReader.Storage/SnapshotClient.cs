using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SqlLogReader.Storage;

internal readonly record struct SnapshotRequest(LogAddress Address, long Offset, int Length, byte[] Prefix)
{
    internal const int Limit = 10000;
    internal const int PrefixLength = 128;

    public void Write(BinaryWriter writer)
    {
        writer.Write(Address.Sequence);
        writer.Write(Address.Block);
        writer.Write(Address.Slot);
        writer.Write(Offset);
        writer.Write(Length);
        writer.Write(Prefix);
    }

    public static SnapshotRequest Read(BinaryReader reader)
    {
        var address = new LogAddress(reader.ReadUInt32(), reader.ReadUInt32(), reader.ReadInt32());
        long offset = reader.ReadInt64();
        int length = reader.ReadInt32();
        byte[] prefix = reader.ReadBytes(PrefixLength);
        if (prefix.Length != PrefixLength || length is not (8116 or 16156 or 16184) ||
            address.Slot is < 1 or > ushort.MaxValue || offset < 0 || offset % 512 != 0 ||
            BitConverter.ToUInt16(prefix, 66) != 8040)
            throw new InvalidDataException("Invalid snapshot record request.");
        return new(address, offset, length, prefix);
    }
}

internal static class SnapshotClient
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);

    public static async Task ReadAsync(string path, Dictionary<string, long> offsets, LogMedia media,
        CancellationToken token)
    {
        if (offsets.Count > SnapshotRequest.Limit)
            throw new InvalidOperationException("More than 10,000 VSS records required. Narrow the time range.");
        token.ThrowIfCancellationRequested();
        string name = "SqlLogReader-" + Guid.NewGuid().ToString("N");
        await using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 65536, 65536);
        string exe = Path.Combine(AppContext.BaseDirectory, "SqlLogReader.VssHost.exe");
        if (!File.Exists(exe)) throw new FileNotFoundException("Missing SqlLogReader.VssHost.exe.", exe);
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = AppContext.BaseDirectory, Arguments = $"{name} {Environment.ProcessId}"
        };
        using var host = Process.Start(start) ?? throw new IOException("Could not start VSS host.");
        var exit = host.WaitForExitAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var connected = pipe.WaitForConnectionAsync(timeout.Token);
        if (await Task.WhenAny(connected, exit).ConfigureAwait(false) == exit || !connected.IsCompletedSuccessfully)
            throw new IOException("VSS host could not connect.");
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid) || pid != host.Id)
            throw new IOException("Unexpected VSS client.");
        token.ThrowIfCancellationRequested();
        using var batch = new MemoryStream();
        using (var writer = new BinaryWriter(batch, Encoding.UTF8, true))
        {
            writer.Write(path);
            writer.Write(offsets.Count);
            foreach (var (lsn, offset) in offsets)
                new SnapshotRequest(LogAddress.Parse(lsn), offset, media.Size(lsn), media.Prefix(lsn)).Write(writer);
        }
        timeout.CancelAfter(TimeSpan.FromMinutes(4));
        await pipe.WriteAsync(batch.GetBuffer().AsMemory(0, (int)batch.Length), timeout.Token).ConfigureAwait(false);
        // The host releases the snapshot before sending its response. Never
        // kill it partway through cleanup when the caller cancels.
        using var reader = new BinaryReader(pipe, Encoding.UTF8, true);
        byte[] status = new byte[1];
        await pipe.ReadExactlyAsync(status, timeout.Token).ConfigureAwait(false);
        if (status[0] != 0) throw new IOException(reader.ReadString());
        byte[] record = new byte[16184];
        foreach (string lsn in offsets.Keys)
        {
            if (!reader.ReadBoolean()) continue;
            var data = record.AsMemory(0, media.Size(lsn));
            await pipe.ReadExactlyAsync(data, timeout.Token).ConfigureAwait(false);
            media.AcceptRestored(lsn, data.Span);
        }
        await exit.WaitAsync(timeout.Token).ConfigureAwait(false);
        if (host.ExitCode != 0) throw new IOException("VSS host failed.");
        token.ThrowIfCancellationRequested();
    }
}
