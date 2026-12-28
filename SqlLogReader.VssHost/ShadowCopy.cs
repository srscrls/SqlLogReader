using System.Runtime.InteropServices;

namespace SqlLogReader.VssHost;

// Windows SDK vsbackup.h and vss.h. One MTA thread owns all VSS objects.
// This is a temporary read-only view of log blocks, not a database backup.
internal static class ShadowCopy
{
    private const int FileShareBackup = 0x10; // VSS_CTX_FILE_SHARE_BACKUP: auto-release, no writers
    private const int SnapshotObject = 3;
    private const int PacketPrivacy = 6;
    private const int Impersonate = 3;
    private const int AsyncFinished = 0x4230A;

    public static T Read<T>(string volume, Func<string, T> read)
    {
        Marshal.ThrowExceptionForHR(CoInitializeSecurity(0, -1, 0, 0, PacketPrivacy, Impersonate, 0, 0, 0));
        Marshal.ThrowExceptionForHR(CreateVssBackupComponentsInternal(out var backup));
        try
        {
            backup.InitializeForBackup(0);
            backup.SetContext(FileShareBackup);
            backup.StartSnapshotSet(out _);
            backup.AddToSnapshotSet(volume, Guid.Empty, out var id);
            backup.DoSnapshotSet(out var operation);
            try
            {
                operation.Wait(120000);
                operation.QueryStatus(out int status, 0);
                Marshal.ThrowExceptionForHR(status);
                if (status != AsyncFinished)
                {
                    operation.Cancel();
                    throw new IOException($"VSS did not complete (0x{status:X8}).");
                }
            }
            finally { Marshal.FinalReleaseComObject(operation); }

            try
            {
                backup.GetSnapshotProperties(id, out var properties);
                try
                {
                    var device = Marshal.PtrToStringUni(properties.Device);
                    if (string.IsNullOrEmpty(device)) throw new IOException("VSS returned no device.");
                    return read(device);
                }
                finally { VssFreeSnapshotProperties(ref properties); }
            }
            finally
            {
                // Delete only this request's snapshot. Releasing the requester
                // also releases nonpersistent snapshots on exceptional exits.
                backup.DeleteSnapshots(id, SnapshotObject, false, out int deleted, out _);
                if (deleted != 1) throw new IOException($"Could not confirm removal of snapshot {id}.");
            }
        }
        finally { Marshal.FinalReleaseComObject(backup); }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("ole32.dll")]
    private static extern int CoInitializeSecurity(nint descriptor, int services, nint auth, nint reserved,
        int authenticationLevel, int impersonationLevel, nint authList, int capabilities, nint reserved2);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("vssapi.dll")]
    private static extern int CreateVssBackupComponentsInternal(out IBackupComponents backup);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("vssapi.dll")]
    private static extern void VssFreeSnapshotProperties(ref SnapshotProperties properties);

    [StructLayout(LayoutKind.Sequential)]
    private struct SnapshotProperties
    {
        public Guid Id, SetId;
        public int Count;
        public nint Device, Volume, Machine, Service, Name, Path;
        public Guid Provider;
        public int Attributes;
        public long Created;
        public int State;
    }

    [ComImport, Guid("507C37B4-CF5B-4e95-B0AF-14EB9767467E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IVssAsync
    {
        void Cancel();
        void Wait(uint milliseconds);
        void QueryStatus(out int status, nint reserved);
    }

    // Keep unused vtable entries in SDK order. Only named slots are callable.
    [ComImport, Guid("665C1D5F-C218-414D-A05D-7FEF5F9D5C86"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IBackupComponents
    {
        void Reserved00();
        void Reserved01();
        void InitializeForBackup(nint xml);
        void Reserved03();
        void Reserved04();
        void Reserved05();
        void Reserved06();
        void Reserved07();
        void Reserved08();
        void Reserved09();
        void Reserved10();
        void Reserved11();
        void Reserved12();
        void Reserved13();
        void Reserved14();
        void Reserved15();
        void Reserved16();
        void Reserved17();
        void Reserved18();
        void Reserved19();
        void Reserved20();
        void Reserved21();
        void Reserved22();
        void Reserved23();
        void Reserved24();
        void Reserved25();
        void Reserved26();
        void Reserved27();
        void Reserved28();
        void Reserved29();
        void Reserved30();
        void Reserved31();
        void SetContext(int context);
        void StartSnapshotSet(out Guid setId);
        void AddToSnapshotSet([MarshalAs(UnmanagedType.LPWStr)] string volume, Guid provider, out Guid id);
        void DoSnapshotSet(out IVssAsync operation);
        void DeleteSnapshots(Guid id, int type, [MarshalAs(UnmanagedType.Bool)] bool force,
            out int deleted, out Guid remaining);
        void Reserved37();
        void Reserved38();
        void GetSnapshotProperties(Guid id, out SnapshotProperties properties);
    }
}
