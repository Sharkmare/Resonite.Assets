using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Resonite.Assets.Textures;

public static partial class JpegFormat
{
    private const int FastBits = 9;

    /// <summary>A DHT table (T.81 Annex C) where codes up to FastBits long take one lookup, longer ones by length.</summary>
    private sealed class HuffmanTable
    {
        /// <summary>Entry = code length &lt;&lt; 8 | symbol, or 0 where the code is longer than FastBits.</summary>
        public readonly ushort[] Fast = new ushort[1 << FastBits];
        /// <summary>The largest code of each length, -1 for a length with no codes.</summary>
        public readonly int[] MaxCode = new int[17];
        /// <summary>Added to a code of a length to give its index into Symbols.</summary>
        public readonly int[] ValueOffset = new int[17];
        public readonly byte[] Symbols;
        /// <summary>value &lt;&lt; 8 | run &lt;&lt; 4 | bits used where code and magnitude fit FastBits, else 0 as for EOB and ZRL.</summary>
        public readonly int[] FastAc = new int[1 << FastBits];

        public HuffmanTable(ReadOnlySpan<byte> counts, ReadOnlySpan<byte> symbols)
        {
            Symbols = symbols.ToArray();
            int code = 0, index = 0;
            for (int length = 1; length <= 16; length++)
            {
                int count = counts[length - 1];
                ValueOffset[length] = index - code;
                if (count == 0)
                {
                    MaxCode[length] = -1;
                }
                else
                {
                    if (code + count > 1 << length) throw new InvalidDataException("A Huffman table assigns more codes than its lengths allow.");
                    for (int symbol = 0; symbol < count; symbol++, code++, index++)
                    {
                        if (length > FastBits) continue;
                        int shift = FastBits - length;
                        for (int fill = 0; fill < 1 << shift; fill++) Fast[(code << shift) | fill] = (ushort)(length << 8 | Symbols[index]);
                    }
                    MaxCode[length] = code - 1;
                }
                code <<= 1;
            }
            for (int peek = 0; peek < 1 << FastBits; peek++)
            {
                int entry = Fast[peek];
                if (entry == 0) continue;
                int length = entry >> 8, symbol = entry & 0xFF;
                int run = symbol >> 4, magnitude = symbol & 15;
                if (magnitude == 0 || length + magnitude > FastBits) continue;
                int bits = (peek >> (FastBits - length - magnitude)) & ((1 << magnitude) - 1);
                int value = bits < 1 << (magnitude - 1) ? bits - (1 << magnitude) + 1 : bits;
                FastAc[peek] = value << 8 | run << 4 | (length + magnitude);
            }
        }
    }

    private sealed partial class Decoder
    {
        private ulong _bitBuffer;
        private int _bitCount;
        private int _paddedBytes;
        /// <summary>The entropy-coded data ended at a marker, _position on its first 0xFF, or at the end of the file.</summary>
        private bool _atMarker;
        private int _endOfBandRun;
        private int _scanStart, _componentId, _blockIndex;

        private void ResetBits()
        {
            _bitBuffer = 0;
            _bitCount = 0;
            _paddedBytes = 0;
            _atMarker = false;
        }

        /// <summary>At a marker or the file's end, zero bytes are fed and counted so CheckNotPastData catches them.</summary>
        private void Fill()
        {
            while (_bitCount <= 56)
            {
                int value = 0;
                if (!_atMarker && _position < file.Length)
                {
                    value = file[_position];
                    if (value == MarkerPrefix && _position + 1 < file.Length && file[_position + 1] == 0)
                    {
                        _position += 2;
                    }
                    else if (value == MarkerPrefix)
                    {
                        _atMarker = true;
                        value = 0;
                        _paddedBytes++;
                    }
                    else
                    {
                        _position++;
                    }
                }
                else
                {
                    _atMarker = true;
                    _paddedBytes++;
                }
                _bitBuffer |= (ulong)value << (56 - _bitCount);
                _bitCount += 8;
            }
        }

        private void CheckNotPastData()
        {
            if (_paddedBytes * 8 > _bitCount)
                throw new InvalidDataException($"The entropy-coded data ends before the scan does (at byte {_position}).");
        }

        private int Bits(int count)
        {
            if (count == 0) return 0;
            if (_bitCount < count) Fill();
            int value = (int)(_bitBuffer >> (64 - count));
            _bitBuffer <<= count;
            _bitCount -= count;
            return value;
        }

        private int Bit() => Bits(1);

        private int Decode(HuffmanTable table)
        {
            if (_bitCount < 16) Fill();
            int entry = table.Fast[(int)(_bitBuffer >> (64 - FastBits))];
            if (entry != 0)
            {
                int length = entry >> 8;
                _bitBuffer <<= length;
                _bitCount -= length;
                return entry & 0xFF;
            }
            int peek = (int)(_bitBuffer >> 48);
            for (int length = FastBits + 1; length <= 16; length++)
            {
                int code = peek >> (16 - length);
                if (code <= table.MaxCode[length])
                {
                    _bitBuffer <<= length;
                    _bitCount -= length;
                    return table.Symbols[code + table.ValueOffset[length]];
                }
            }
            throw new InvalidDataException($"The entropy-coded data holds a code its Huffman table does not have (near byte {_position}).");
        }

        /// <summary>RECEIVE then EXTEND (T.81 F.2.2.1): count bits read as a signed magnitude.</summary>
        private int Signed(int count)
        {
            if (count == 0) return 0;
            int value = Bits(count);
            return value < 1 << (count - 1) ? value - (1 << count) + 1 : value;
        }

        private void ReadScan(ReadOnlySpan<byte> segment)
        {
            if (!_frameSeen) throw new InvalidDataException("A scan comes before the frame header.");
            if (segment.Length < 1) throw new InvalidDataException("SOS is empty.");
            int count = segment[0];
            if (count < 1 || count > 4 || segment.Length != 4 + count * 2) throw new InvalidDataException($"SOS holds {segment.Length} bytes for {count} components.");
            var scanComponents = new Component[count];
            for (int index = 0; index < count; index++)
            {
                int id = segment[1 + index * 2], tables = segment[2 + index * 2];
                Component component = _components.FirstOrDefault(candidate => candidate.Id == id)
                    ?? throw new InvalidDataException($"A scan names component {id}, which the frame does not have.");
                if (Array.IndexOf(scanComponents, component) >= 0) throw new InvalidDataException($"A scan names component {id} twice.");
                component.DcTable = tables >> 4;
                component.AcTable = tables & 15;
                if (component.DcTable > 3 || component.AcTable > 3) throw new InvalidDataException($"A scan gives component {id} Huffman table {tables:X2}.");
                scanComponents[index] = component;
            }
            int start = segment[1 + count * 2], end = segment[2 + count * 2];
            int high = segment[3 + count * 2] >> 4, low = segment[3 + count * 2] & 15;
            if (_progressive)
            {
                bool dcScan = start == 0;
                if ((dcScan && end != 0) || (!dcScan && (end < start || end > 63)) || (!dcScan && count != 1) || low > 13 || (high != 0 && high != low + 1))
                    throw new InvalidDataException($"A progressive scan has spectral selection {start} to {end} and successive approximation {high}/{low}.");
            }
            else if (start != 0 || end != 63 || high != 0 || low != 0)
            {
                throw new InvalidDataException($"A sequential scan has spectral selection {start} to {end} and successive approximation {high}/{low}.");
            }
            int blocksInMcu = count == 1 ? 1 : scanComponents.Sum(component => component.Horizontal * component.Vertical);
            if (blocksInMcu > MaxBlocksInMcu) throw new InvalidDataException($"An MCU holds {blocksInMcu} blocks; the limit is 10.");

            foreach (Component component in scanComponents)
            {
                ushort[] quant = _quantTables[component.QuantTable] ?? throw new InvalidDataException($"Component {component.Id} uses quantisation table {component.QuantTable}, which is not defined.");
                component.LatchedQuant ??= (ushort[])quant.Clone();
                bool needsDc = !_progressive || (start == 0 && high == 0);
                bool needsAc = !_progressive || start > 0;
                if (needsDc && _dcTables[component.DcTable] == null) throw new InvalidDataException($"Component {component.Id} uses DC Huffman table {component.DcTable}, which is not defined.");
                if (needsAc && _acTables[component.AcTable] == null) throw new InvalidDataException($"Component {component.Id} uses AC Huffman table {component.AcTable}, which is not defined.");
                component.DcPredictor = 0;
            }

            DecodeScan(scanComponents, start, end, high, low);
            _scans++;
        }

        private void DecodeScan(Component[] scanComponents, int start, int end, int high, int low)
        {
            _scanStart = _position;
            ResetBits();
            _endOfBandRun = 0;
            bool single = scanComponents.Length == 1;
            Component first = scanComponents[0];
            int mcusWide = single ? first.BlocksWide : _mcusWide;
            int mcusHigh = single ? first.BlocksHigh : _mcusHigh;
            int total = mcusWide * mcusHigh;
            int restartsSeen = 0;
            for (int mcu = 0; mcu < total; mcu++)
            {
                if (_restartInterval > 0 && mcu > 0 && mcu % _restartInterval == 0)
                {
                    ExpectRestart(restartsSeen++);
                    foreach (Component component in scanComponents) component.DcPredictor = 0;
                    _endOfBandRun = 0;
                }
                int mcuX = mcu % mcusWide, mcuY = mcu / mcusWide;
                if (single)
                {
                    DecodeBlock(first, mcuY * first.BlocksPerLine + mcuX, start, end, high, low);
                    continue;
                }
                foreach (Component component in scanComponents)
                {
                    for (int row = 0; row < component.Vertical; row++)
                    {
                        for (int column = 0; column < component.Horizontal; column++)
                        {
                            int blockX = mcuX * component.Horizontal + column, blockY = mcuY * component.Vertical + row;
                            DecodeBlock(component, blockY * component.BlocksPerLine + blockX, start, end, high, low);
                        }
                    }
                }
            }
            CheckNotPastData();
            if (!_atMarker) SkipToMarker();
        }

        private void ExpectRestart(int restartsSeen)
        {
            CheckNotPastData();
            if (!_atMarker) SkipToMarker();
            int at = _position;
            byte expected = (byte)(Rst0 + restartsSeen % 8);
            byte found = NextMarker();
            if (found != expected)
                throw new InvalidDataException($"Expected restart marker {expected:X2} at byte {at}, found {(found == 0 ? "the end of the file" : "marker " + found.ToString("X2"))}.");
            ResetBits();
        }

        /// <summary>After a scan or interval's last MCU, leaves _position on the next marker's first 0xFF.</summary>
        private void SkipToMarker()
        {
            while (_position < file.Length)
            {
                if (file[_position] == MarkerPrefix && _position + 1 < file.Length && file[_position + 1] != 0) return;
                _position++;
            }
        }

        private void DecodeBlock(Component component, int blockIndex, int start, int end, int high, int low)
        {
            Span<short> block = component.Coefficients.AsSpan(blockIndex * BlockSize, BlockSize);
            (_componentId, _blockIndex) = (component.Id, blockIndex);
            if (!_progressive)
            {
                DecodeSequential(component, block);
            }
            else if (start == 0)
            {
                if (high == 0) DecodeDcFirst(component, block, low);
                else if (Bit() != 0) block[0] |= (short)(1 << low);
            }
            else if (high == 0)
            {
                DecodeAcFirst(component, block, start, end, low);
            }
            else
            {
                DecodeAcRefine(component, block, start, end, low);
            }
        }

        /// <summary>Refilled below 32 bits: the longest code (16) plus its magnitude (15).</summary>
        private void DecodeSequential(Component component, Span<short> block)
        {
            HuffmanTable dc = _dcTables[component.DcTable]!, ac = _acTables[component.AcTable]!;
            ulong buffer = _bitBuffer;
            int count = _bitCount;
            Refill(ref buffer, ref count);
            int size = DecodeLocal(dc, ref buffer, ref count);
            if (size > 11) throw new InvalidDataException($"A DC difference of {size} bits is too large for 8-bit samples.");
            component.DcPredictor += TakeSigned(size, ref buffer, ref count);
            block[0] = Coefficient(component.DcPredictor);
            ref short first = ref MemoryMarshal.GetReference(block);
            for (int index = 1; index < BlockSize;)
            {
                Refill(ref buffer, ref count);
                int combined = ac.FastAc[(int)(buffer >> (64 - FastBits))];
                if (combined != 0)
                {
                    int used = combined & 15;
                    buffer <<= used;
                    count -= used;
                    index += (combined >> 4) & 15;
                    if (index >= BlockSize) throw new InvalidDataException("An AC coefficient runs past the end of its block.");
                    Unsafe.Add(ref first, ZigZag[index]) = (short)(combined >> 8);
                    index++;
                    continue;
                }
                int symbol = DecodeLocal(ac, ref buffer, ref count);
                int run = symbol >> 4, magnitude = symbol & 15;
                if (magnitude == 0)
                {
                    if (run != 15) break;
                    index += 16;
                    continue;
                }
                index += run;
                if (index >= BlockSize) throw new InvalidDataException("An AC coefficient runs past the end of its block.");
                Unsafe.Add(ref first, ZigZag[index]) = (short)TakeSigned(magnitude, ref buffer, ref count);
                index++;
            }
            _bitBuffer = buffer;
            _bitCount = count;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Refill(ref ulong buffer, ref int count)
        {
            if (count >= 32) return;
            _bitBuffer = buffer;
            _bitCount = count;
            Fill();
            buffer = _bitBuffer;
            count = _bitCount;
        }

        /// <summary>Needs at least 16 bits in the buffer.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int DecodeLocal(HuffmanTable table, ref ulong buffer, ref int count)
        {
            int entry = table.Fast[(int)(buffer >> (64 - FastBits))];
            if (entry != 0)
            {
                int length = entry >> 8;
                buffer <<= length;
                count -= length;
                return entry & 0xFF;
            }
            int peek = (int)(buffer >> 48);
            for (int length = FastBits + 1; length <= 16; length++)
            {
                int code = peek >> (16 - length);
                if (code <= table.MaxCode[length])
                {
                    buffer <<= length;
                    count -= length;
                    return table.Symbols[code + table.ValueOffset[length]];
                }
            }
            throw new InvalidDataException($"The entropy-coded data holds a code its Huffman table does not have (near byte {_position}).");
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int TakeSigned(int bitCount, ref ulong buffer, ref int count)
        {
            if (bitCount == 0) return 0;
            int value = (int)(buffer >> (64 - bitCount));
            buffer <<= bitCount;
            count -= bitCount;
            return value < 1 << (bitCount - 1) ? value - (1 << bitCount) + 1 : value;
        }

        private void DecodeDcFirst(Component component, Span<short> block, int low)
        {
            int size = Decode(_dcTables[component.DcTable]!);
            if (size > 11) throw new InvalidDataException($"A DC difference of {size} bits is too large for 8-bit samples.");
            component.DcPredictor += Signed(size);
            block[0] = Coefficient((long)component.DcPredictor << low);
        }

        private void DecodeAcFirst(Component component, Span<short> block, int start, int end, int low)
        {
            if (_endOfBandRun > 0)
            {
                _endOfBandRun--;
                return;
            }
            HuffmanTable ac = _acTables[component.AcTable]!;
            for (int index = start; index <= end; index++)
            {
                int symbol = Decode(ac);
                int run = symbol >> 4, magnitude = symbol & 15;
                if (magnitude == 0)
                {
                    if (run < 15)
                    {
                        _endOfBandRun = (1 << run) - 1 + Bits(run);
                        break;
                    }
                    index += 15;
                    continue;
                }
                index += run;
                if (index > end) throw new InvalidDataException("An AC coefficient runs past the end of its spectral band.");
                block[ZigZag[index]] = Coefficient(Signed(magnitude) * (1 << low));
            }
        }

        /// <summary>T.81 G.1.2.3: one more bit per coefficient already non-zero, and new ones of magnitude 1 &lt;&lt; low.</summary>
        private void DecodeAcRefine(Component component, Span<short> block, int start, int end, int low)
        {
            HuffmanTable ac = _acTables[component.AcTable]!;
            int plus = 1 << low, minus = -1 << low;
            int index = start;
            if (_endOfBandRun == 0)
            {
                for (; index <= end; index++)
                {
                    int symbol = Decode(ac);
                    int run = symbol >> 4, magnitude = symbol & 15;
                    int newValue = 0;
                    if (magnitude != 0)
                    {
                        if (magnitude != 1) throw new InvalidDataException("A refinement scan gives a new coefficient a magnitude other than 1.");
                        newValue = Bit() != 0 ? plus : minus;
                    }
                    else if (run != 15)
                    {
                        _endOfBandRun = (1 << run) + Bits(run);
                        break;
                    }
                    while (index <= end)
                    {
                        int position = ZigZag[index];
                        if (block[position] != 0)
                        {
                            Refine(block, position, plus, minus);
                        }
                        else
                        {
                            if (run == 0) break;
                            run--;
                        }
                        index++;
                    }
                    if (newValue != 0)
                    {
                        if (index > end) throw new InvalidDataException("A refinement scan places a coefficient past the end of its spectral band.");
                        block[ZigZag[index]] = (short)newValue;
                    }
                }
            }
            if (_endOfBandRun > 0)
            {
                for (; index <= end; index++)
                {
                    int position = ZigZag[index];
                    if (block[position] != 0) Refine(block, position, plus, minus);
                }
                _endOfBandRun--;
            }
        }

        private void Refine(Span<short> block, int position, int plus, int minus)
        {
            if (Bit() == 0 || (block[position] & plus) != 0) return;
            block[position] = Coefficient(block[position] >= 0 ? block[position] + plus : block[position] + minus);
        }

        private short Coefficient(long value) => value is >= short.MinValue and <= short.MaxValue
            ? (short)value
            : throw new InvalidDataException($"The scan at byte {_scanStart} gives component {_componentId} block {_blockIndex} the coefficient {value}, which does not fit 16 bits.");
    }
}
