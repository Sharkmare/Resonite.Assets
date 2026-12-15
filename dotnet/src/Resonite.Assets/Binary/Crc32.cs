namespace Resonite.Assets.Binary;

/// CRC-32 as PNG and zlib compute it (reflected 0xEDB88320); four tables let the loop take four bytes a step.
public static class Crc32
{
    private const uint Polynomial = 0xEDB88320;
    private static readonly uint[][] Tables = BuildTables();

    public static uint Compute(ReadOnlySpan<byte> bytes) => Append(0, bytes);

    /// Continues a CRC already computed over earlier bytes, so a chunk's type and data can be checked without joining them.
    public static uint Append(uint crc, ReadOnlySpan<byte> bytes)
    {
        uint[] table0 = Tables[0], table1 = Tables[1], table2 = Tables[2], table3 = Tables[3];
        uint state = ~crc;
        int index = 0;
        for (; index + 4 <= bytes.Length; index += 4)
        {
            state ^= (uint)(bytes[index] | bytes[index + 1] << 8 | bytes[index + 2] << 16 | bytes[index + 3] << 24);
            state = table3[state & 0xFF] ^ table2[(state >> 8) & 0xFF] ^ table1[(state >> 16) & 0xFF] ^ table0[state >> 24];
        }
        for (; index < bytes.Length; index++) state = table0[(state ^ bytes[index]) & 0xFF] ^ (state >> 8);
        return ~state;
    }

    private static uint[][] BuildTables()
    {
        var tables = new uint[4][];
        for (int table = 0; table < 4; table++) tables[table] = new uint[256];
        for (uint value = 0; value < 256; value++)
        {
            uint crc = value;
            for (int bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? Polynomial ^ (crc >> 1) : crc >> 1;
            tables[0][value] = crc;
        }
        for (int value = 0; value < 256; value++)
        {
            for (int table = 1; table < 4; table++)
                tables[table][value] = tables[0][tables[table - 1][value] & 0xFF] ^ (tables[table - 1][value] >> 8);
        }
        return tables;
    }
}
