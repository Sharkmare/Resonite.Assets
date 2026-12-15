using Resonite.Assets.Binary;
using Resonite.Assets.Compression;

namespace Resonite.Assets.Tests;

public class CompressionTests
{
    [Theory]
    [InlineData(0UL, new byte[] { 0x00 })]
    [InlineData(127UL, new byte[] { 0x7F })]
    [InlineData(128UL, new byte[] { 0x80, 0x01 })]
    [InlineData(ulong.MaxValue, new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x01 })]
    public void Seven_bit_integers_match_the_engine_encoding(ulong value, byte[] encoded)
    {
        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer, System.Text.Encoding.UTF8, leaveOpen: true))
            writer.WriteVarUInt(value);
        Assert.Equal(encoded, buffer.ToArray());
        Assert.Equal(value, new BinaryReader(new MemoryStream(encoded)).ReadVarUInt());
    }

    [Fact]
    public void Lz4_stores_an_incompressible_chunk_raw()
    {
        byte[] noise = new byte[4096];
        new Random(7).NextBytes(noise);
        using var packed = new MemoryStream();
        Lz4Chunks.Compress(noise, packed);

        Assert.Equal(2, packed.ToArray()[0]);
        packed.Position = 0;
        Assert.Equal(noise, Lz4Chunks.Decompress(packed));
    }

    [Fact]
    public void Lz4_splits_into_one_mebibyte_chunks()
    {
        byte[] data = [.. Enumerable.Range(0, Lz4Chunks.ChunkBytes + 1000).Select(index => (byte)(index % 251))];
        using var packed = new MemoryStream();
        Lz4Chunks.Compress(data, packed);
        packed.Position = 0;
        Assert.Equal(data, Lz4Chunks.Decompress(packed));
    }

    [Fact]
    public void Lz4_refuses_multi_pass_chunks()
    {
        Assert.Throws<InvalidDataException>(() => Lz4Chunks.Decompress(new MemoryStream([0x07, 0x01, 0x01, 0x00])));
    }

    [Fact]
    public void Lzma_envelope_round_trips_and_records_both_lengths()
    {
        byte[] data = System.Text.Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("Resonite ", 500)));
        using var packed = new MemoryStream();
        LzmaEnvelope.Compress(data, packed);
        byte[] bytes = packed.ToArray();

        Assert.Equal(data.Length, BitConverter.ToInt64(bytes, 5));
        Assert.Equal(bytes.Length - 21, BitConverter.ToInt64(bytes, 13));
        Assert.Equal(data, LzmaEnvelope.Decompress(new MemoryStream(bytes)));
    }
}
