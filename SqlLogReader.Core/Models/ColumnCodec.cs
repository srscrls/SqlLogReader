using System.Globalization;
using System.Numerics;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace SqlLogReader.Core.Models;

public static class ColumnCodec
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static readonly Encoding Unicode = new UnicodeEncoding(false, false, true);
    public static bool Generated(this ColumnLayout c) => c.Type is "timestamp" or "rowversion";
    public static bool Variable(this ColumnLayout c) => c.Type is "varchar" or "nvarchar" or "varbinary";
    public static bool Text(this ColumnLayout c) => c.Type is "varchar" or "nvarchar" or "char" or "nchar";
    private static int TimeBytes(int scale) => scale <= 2 ? 3 : scale <= 4 ? 4 : 5;

    public static int Width(this ColumnLayout c) => c.Type switch
    {
        "tinyint" or "bit" => 1,
        "smallint" => 2,
        "date" => 3,
        "int" or "real" or "smallmoney" or "smalldatetime" => 4,
        "bigint" or "float" or "money" or "datetime" or "timestamp" or "rowversion" => 8,
        "uniqueidentifier" => 16,
        "char" or "nchar" or "binary" when c.Size is > 0 and <= 8000 => c.Size,
        "decimal" or "numeric" when c.Precision is >= 1 and <= 38 && c.Scale >= 0 && c.Scale <= c.Precision =>
            c.Precision <= 9 ? 5 : c.Precision <= 19 ? 9 : c.Precision <= 28 ? 13 : 17,
        "time" or "datetime2" or "datetimeoffset" when c.Scale is >= 0 and <= 7 =>
            TimeBytes(c.Scale) + (c.Type == "time" ? 0 : c.Type == "datetime2" ? 3 : 5),
        _ => -1
    };

    // CONVERT(varbinary(max), column) includes type-specific headers and byte ordering.
    public static byte[]? Physical(this ColumnLayout c, byte[] bytes)
    {
        if (c.Type is "decimal" or "numeric")
        {
            if (bytes.Length < 4 || bytes[0] != c.Precision || bytes[1] != c.Scale || bytes.Length > c.Size + 3)
                return null;
            bytes = bytes[3..];
            Array.Resize(ref bytes, c.Size);
        }
        else if (c.Type is "time" or "datetime2" or "datetimeoffset")
        {
            if (bytes.Length != c.Size + 1 || bytes[0] != c.Scale) return null;
            bytes = bytes[1..];
        }
        else if (c.Type is "bigint" or "smallint" or "int" or "money" or "smallmoney" or
                 "float" or "real" or "datetime" or "smalldatetime")
            Array.Reverse(bytes);
        return bytes.Length == c.Size ? bytes : null;
    }

    public static Encoding Ansi(ColumnLayout column)
    {
        if (column.CodePage == 65001) return new UTF8Encoding(false, true);
        if (column.CodePage is int page && page > 0 &&
            CodePagesEncodingProvider.Instance.GetEncoding(page,
                EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback) is Encoding encoding)
            return encoding;
        throw new InvalidDataException($"Missing or unsupported code page for {column.Name}.");
    }

    public static string Decode(this ColumnLayout c, ReadOnlySpan<byte> b, int bit = 0)
    {
        try
        {
            return c.Type switch
            {
                "char" or "varchar" => Ansi(c).GetString(b),
                "nchar" or "nvarchar" => Unicode.GetString(b),
                "binary" or "varbinary" or "timestamp" or "rowversion" => "0x" + Convert.ToHexString(b),
                "uniqueidentifier" => new Guid(b).ToString(),
                "tinyint" => b[0].ToString(Invariant),
                "smallint" => ReadInt16LittleEndian(b).ToString(Invariant),
                "int" => ReadInt32LittleEndian(b).ToString(Invariant),
                "bigint" => ReadInt64LittleEndian(b).ToString(Invariant),
                "bit" => ((b[0] >> bit) & 1).ToString(Invariant),
                "money" => (ReadInt64LittleEndian(b) / 10000m).ToString("F4", Invariant),
                "smallmoney" => (ReadInt32LittleEndian(b) / 10000m).ToString("F4", Invariant),
                "decimal" or "numeric" => Exact(c, b),
                "float" or "real" => Approximate(b),
                "date" => Day(b).ToString("yyyy-MM-dd", Invariant),
                "smalldatetime" or "datetime" => LegacyDate(b),
                "time" or "datetime2" or "datetimeoffset" => Temporal(c, b),
                _ => throw new InvalidDataException($"Unsupported type {c.Type} ({c.Name}).")
            };
        }
        catch (ArgumentOutOfRangeException ex) { throw new InvalidDataException($"Invalid {c.Type} value.", ex); }
    }

    private static string Exact(ColumnLayout c, ReadOnlySpan<byte> b)
    {
        string digits = new BigInteger(b[1..], isUnsigned: true).ToString(Invariant);
        if (b[0] > 1 || digits.Length > c.Precision) throw new InvalidDataException("Invalid decimal.");
        digits = digits.PadLeft(c.Scale + 1, '0');
        return (b[0] == 0 ? "-" : "") + (c.Scale == 0 ? digits : digits.Insert(digits.Length - c.Scale, "."));
    }

    private static string Approximate(ReadOnlySpan<byte> b)
    {
        double number = b.Length == 4 ? ReadSingleLittleEndian(b) : ReadDoubleLittleEndian(b);
        if (!double.IsFinite(number)) throw new InvalidDataException("Invalid floating point number.");
        return number.ToString("R", Invariant);
    }

    private static DateTime Day(ReadOnlySpan<byte> b) =>
        DateTime.MinValue.AddDays(b[0] | b[1] << 8 | b[2] << 16);

    private static string LegacyDate(ReadOnlySpan<byte> b)
    {
        bool small = b.Length == 4;
        int days = small ? ReadUInt16LittleEndian(b[2..]) : ReadInt32LittleEndian(b[4..]);
        long millis = small ? ReadUInt16LittleEndian(b) * 60000L : (ReadUInt32LittleEndian(b) * 10L + 1) / 3;
        if (millis >= 86400000 || days < -53690) throw new InvalidDataException("Invalid datetime.");
        return new DateTime(1900, 1, 1).AddDays(days).AddMilliseconds(millis).ToString("yyyy-MM-ddTHH:mm:ss.fff", Invariant);
    }

    private static string Temporal(ColumnLayout c, ReadOnlySpan<byte> b)
    {
        int width = TimeBytes(c.Scale);
        long ticks = 0;
        for (int i = width - 1; i >= 0; i--) ticks = ticks * 256 + b[i];
        for (int i = c.Scale; i < 7; i++) ticks *= 10;
        if (ticks >= TimeSpan.TicksPerDay) throw new InvalidDataException("Invalid time.");
        string clock = "HH:mm:ss" + (c.Scale == 0 ? "" : "." + new string('f', c.Scale));
        if (c.Type == "time") return new DateTime(ticks).ToString(clock, Invariant);
        var date = Day(b[width..]).AddTicks(ticks);
        string format = "yyyy-MM-ddTHH:mm:ss" + clock[8..];
        if (c.Type == "datetime2") return date.ToString(format, Invariant);
        int minutes = ReadInt16LittleEndian(b[^2..]);
        if (Math.Abs(minutes) > 840) throw new InvalidDataException("Invalid time zone.");
        return new DateTimeOffset(date, TimeSpan.Zero).ToOffset(TimeSpan.FromMinutes(minutes))
            .ToString(format + "zzz", Invariant);
    }

    public static string Literal(this ColumnLayout c, string value, ReadOnlySpan<byte> bytes)
    {
        if (c.Text())
            return value.Any(char.IsControl) || value.Contains("$(")
                ? "0x" + Convert.ToHexString(bytes) : "N'" + value.Replace("'", "''") + "'";
        if (c.Type is "float" or "real") return value.Contains('E') ? value : value + "E0";
        return c.Type is "uniqueidentifier" or "date" or "time" or "datetime" or "smalldatetime"
            or "datetime2" or "datetimeoffset" ? "'" + value + "'" : value;
    }
}
