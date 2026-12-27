namespace SqlLogReader.Core.Models;

// SQL Server 2025 sysobjvalues direct LOB roots. Each pointer holds the
// cumulative length followed by the page, file and slot of one fragment.
public static class ModuleFragments
{
    public static bool IsDefinition(byte[] b) =>
        b.Length >= 32 && BitConverter.ToUInt16(b, 0) == 0x30 && BitConverter.ToUInt16(b, 2) == 17 &&
        b[4] == 1 && BitConverter.ToInt32(b, 9) == 1 && BitConverter.ToInt32(b, 13) == 0 &&
        BitConverter.ToUInt16(b, 17) == 6 && BitConverter.ToUInt16(b, 20) == 2 &&
        BitConverter.ToUInt16(b, 22) == 32 && (BitConverter.ToUInt16(b, 24) & 0x7fff) == b.Length &&
        BitConverter.ToUInt16(b, 26) == 0x138;

    public static IEnumerable<(string Page, string Slot, int End)> Pointers(byte[] root)
    {
        if (root.Length < 56 || (root.Length - 44) % 12 != 0 ||
            (root[25] & 0x80) == 0 || BitConverter.ToUInt16(root, 32) != 4) yield break;
        for (int pos = 44; pos < root.Length; pos += 12)
        {
            string page = $"{BitConverter.ToUInt16(root, pos + 8):x4}:{BitConverter.ToInt32(root, pos + 4):x8}";
            yield return (page, BitConverter.ToUInt16(root, pos + 10).ToString(), BitConverter.ToInt32(root, pos));
        }
    }
}
