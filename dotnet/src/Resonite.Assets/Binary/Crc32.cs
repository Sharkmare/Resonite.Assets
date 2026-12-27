using System.Buffers.Binary;

namespace Resonite.Assets.Binary;

/// <summary>CRC-32 as PNG and zlib compute it, with eight tables so the loop takes eight bytes a step.</summary>
public static class Crc32
{
    private const uint Polynomial = 0xEDB88320;
    private static readonly uint[][] Tables = BuildTables();

    public static uint Compute(ReadOnlySpan<byte> bytes) => Append(0, bytes);

    /// <summary>Continues a CRC over earlier bytes, so a chunk's type and data are checked without joining them.</summary>
    public static uint Append(uint crc, ReadOnlySpan<byte> bytes)
    {
        uint[] table0 = Tables[0], table1 = Tables[1], table2 = Tables[2], table3 = Tables[3];
        uint state = ~crc;
        int index = 0;
        uint[] table4 = Tables[4], table5 = Tables[5], table6 = Tables[6], table7 = Tables[7];
        for (; index + 8 <= bytes.Length; index += 8)
        {
            state ^= BinaryPrimitives.ReadUInt32LittleEndian(bytes[index..]);
            uint next = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(index + 4)..]);
            state = table7[state & 0xFF] ^ table6[(state >> 8) & 0xFF] ^ table5[(state >> 16) & 0xFF] ^ table4[state >> 24]
                ^ table3[next & 0xFF] ^ table2[(next >> 8) & 0xFF] ^ table1[(next >> 16) & 0xFF] ^ table0[next >> 24];
        }
        for (; index < bytes.Length; index++) state = table0[(state ^ bytes[index]) & 0xFF] ^ (state >> 8);
        return ~state;
    }

    private static uint[][] BuildTables()
    {
        var tables = new uint[8][];
        for (int table = 0; table < 8; table++) tables[table] = new uint[256];
        for (uint value = 0; value < 256; value++)
        {
            uint crc = value;
            for (int bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? Polynomial ^ (crc >> 1) : crc >> 1;
            tables[0][value] = crc;
        }
        for (int value = 0; value < 256; value++)
        {
            for (int table = 1; table < 8; table++)
                tables[table][value] = tables[0][tables[table - 1][value] & 0xFF] ^ (tables[table - 1][value] >> 8);
        }
        return tables;
    }
}
