using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using SqlLogReader.Storage;

[assembly: SupportedOSPlatform("windows")]

namespace SqlLogReader.VssHost;

internal static class Program
{
    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);

    [MTAThread]
    private static int Main(string[] args)
    {
        const string prefix = "SqlLogReader-";
        if (args.Length != 2 || !args[0].StartsWith(prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(args[0][prefix.Length..], "N", out _) ||
            !uint.TryParse(args[1], out uint parent)) return 2;
        try
        {
            using var pipe = new NamedPipeClientStream(".", args[0], PipeDirection.InOut,
                PipeOptions.None, TokenImpersonationLevel.Identification);
            pipe.Connect(15000);
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var pid) || pid != parent) return 2;
            using var reader = new BinaryReader(pipe, Encoding.UTF8, true);
            using var writer = new BinaryWriter(pipe, Encoding.UTF8, true);
            byte[][] records;
            try
            {
                string path = reader.ReadString();
                ValidatePath(path);
                int count = reader.ReadInt32();
                if (count is < 1 or > SnapshotRequest.Limit) throw new InvalidDataException("Invalid record count.");
                var requests = new SnapshotRequest[count];
                for (int i = 0; i < count; i++) requests[i] = SnapshotRequest.Read(reader);
                records = ShadowCopy.Read(path[..3], device => SnapshotLogReader.ReadRecords(device + path[2..], requests));
            }
            catch (Exception ex)
            {
                writer.Write((byte)1);
                writer.Write($"VSS recovery failed (0x{ex.HResult:X8}). {ex.Message}");
                return 1;
            }
            writer.Write((byte)0);
            foreach (var record in records)
            {
                writer.Write(record.Length != 0);
                writer.Write(record);
            }
            return 0;
        }
        catch (Exception) { return 2; } // Parent exited or pipe closed.
    }

    private static void ValidatePath(string path)
    {
        if (path.Length < 7 || !char.IsAsciiLetter(path[0]) || path[1..3] != @":\" ||
            path.AsSpan(2).Contains(':') || !path.EndsWith(".ldf", StringComparison.OrdinalIgnoreCase) ||
            Path.GetFullPath(path) != path || new DriveInfo(path[..3]).DriveType != DriveType.Fixed)
            throw new InvalidDataException("Expected a local log file on a fixed drive.");
        for (string? part = path; part != null; part = Path.GetDirectoryName(part))
            if (File.GetAttributes(part).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Log paths through reparse points are unsupported.");
    }
}
