using System.Runtime.InteropServices;

namespace Resonite.Assets.Binary;

public static class BinaryExtensions
{
    public static ulong ReadVarUInt(this BinaryReader reader)
    {
        long? start = PositionOf(reader);
        ulong value = 0;
        int shift = 0;
        byte current;
        do
        {
            current = reader.ReadByte();
            if (shift == 63 && current > 1)
                throw new InvalidDataException($"7-bit encoded integer{At(start)} is longer than 64 bits: its tenth byte is 0x{current:X2}.");
            value |= (ulong)(current & 0x7F) << shift;
            shift += 7;
        }
        while ((current & 0x80) != 0);
        return value;
    }

    public static int ReadVarCount(this BinaryReader reader)
    {
        long? start = PositionOf(reader);
        ulong value = reader.ReadVarUInt();
        if (value > int.MaxValue)
            throw new InvalidDataException($"Count {value}{At(start)} does not fit a 32-bit index.");
        return (int)value;
    }

    // The engine stores a signed int as (ulong)value, so -1 is a ten-byte varint that (int) truncates.
    public static int ReadVarInt32(this BinaryReader reader)
    {
        long? start = PositionOf(reader);
        ulong value = reader.ReadVarUInt();
        if (unchecked((ulong)(int)value) != value)
            throw new InvalidDataException($"7-bit encoded integer {value}{At(start)} does not fit a signed 32-bit integer.");
        return unchecked((int)value);
    }

    private static long? PositionOf(BinaryReader reader) => reader.BaseStream.CanSeek ? reader.BaseStream.Position : null;

    private static string At(long? position) => position is null ? "" : $" at byte {position}";

    public static void WriteVarInt32(this BinaryWriter writer, int value) => writer.WriteVarUInt(unchecked((ulong)value));

    public static void WriteVarUInt(this BinaryWriter writer, ulong value)
    {
        do
        {
            byte current = (byte)(value & 0x7F);
            value >>= 7;
            if (value != 0)
                current |= 0x80;
            writer.Write(current);
        }
        while (value != 0);
    }

    public static TEnum ReadEnumName<TEnum>(this BinaryReader reader) where TEnum : struct, Enum
    {
        string name = reader.ReadString();
        return Enum.TryParse(name, out TEnum value)
            ? value
            : throw new InvalidDataException($"'{name}' is not a {typeof(TEnum).Name}.");
    }

    public static void WriteEnumName<TEnum>(this BinaryWriter writer, TEnum value) where TEnum : struct, Enum
        => writer.Write(value.ToString());

    public static T[] ReadUnmanagedArray<T>(this BinaryReader reader, int count) where T : unmanaged
    {
        var values = new T[count];
        reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(values.AsSpan()));
        return values;
    }

    public static void WriteUnmanagedArray<T>(this BinaryWriter writer, ReadOnlySpan<T> values) where T : unmanaged
    {
        writer.Flush();
        writer.BaseStream.Write(MemoryMarshal.AsBytes(values));
    }

    internal static void RequireLittleEndian()
    {
        if (!BitConverter.IsLittleEndian)
            throw new PlatformNotSupportedException("Resonite asset formats are little endian; big-endian hosts are not supported.");
    }
}
