namespace Resonite.Assets.Textures;

public static partial class JpegFormat
{
    private sealed partial class Decoder(byte[] file)
    {
        private readonly ushort[]?[] _quantTables = new ushort[4][];
        private readonly HuffmanTable?[] _dcTables = new HuffmanTable[4];
        private readonly HuffmanTable?[] _acTables = new HuffmanTable[4];
        private readonly List<string> _skipped = [];
        private readonly SortedDictionary<int, byte[]> _iccChunks = [];
        private Component[] _components = [];
        private int _width, _height, _maxHorizontal, _maxVertical, _mcusWide, _mcusHigh;
        private bool _frameSeen, _progressive, _adobeSeen;
        private int _adobeTransform = -1;
        private bool _jfifSeen;
        private int _restartInterval;
        private int _scans;
        private int? _orientation;
        private int _position;

        public void ReadMarkers()
        {
            if (!IsJpeg(file)) throw new InvalidDataException("Not a JPEG file: it does not start with an SOI marker.");
            _position = 2;
            while (true)
            {
                byte marker = NextMarker();
                if (marker == 0) break;
                if (marker == Eoi) break;
                switch (marker)
                {
                    case 0xC0:
                    case 0xC1:
                        ReadFrame(Segment(), progressive: false);
                        break;
                    case 0xC2:
                        ReadFrame(Segment(), progressive: true);
                        break;
                    case 0xC3:
                        throw new NotSupportedException("The file is lossless JPEG (SOF3), which this reader does not decode.");
                    case 0xC5:
                    case 0xC6:
                    case 0xC7:
                    case 0xDE:
                    case 0xDF:
                        throw new NotSupportedException($"The file is hierarchical JPEG (marker {marker:X2}), which this reader does not decode.");
                    case >= 0xC9 and <= 0xCB:
                    case >= 0xCD and <= 0xCF:
                    case Dac:
                        throw new NotSupportedException($"The file uses arithmetic coding (marker {marker:X2}), which this reader does not decode.");
                    case Dht:
                        ReadHuffmanTables(Segment());
                        break;
                    case Dqt:
                        ReadQuantTables(Segment());
                        break;
                    case Dri:
                        ReadOnlySpan<byte> restart = Segment();
                        if (restart.Length != 2) throw new InvalidDataException($"DRI holds {restart.Length} bytes, not 2.");
                        _restartInterval = ReadUInt16(restart, 0);
                        break;
                    case Sos:
                        ReadScan(Segment());
                        break;
                    case Dnl:
                        throw new NotSupportedException("The file sets its height with a DNL marker, which this reader does not support.");
                    case >= Rst0 and <= Rst7:
                        _skipped.Add(marker.ToString("X2"));
                        break;
                    default:
                        ReadOnlySpan<byte> segment = Segment();
                        if (marker == App0 && segment.StartsWith("JFIF\0"u8)) _jfifSeen = true;
                        else if (marker == App1 && segment.StartsWith("Exif\0\0"u8)) _orientation ??= ExifOrientation(segment);
                        else if (marker == App2 && segment.StartsWith("ICC_PROFILE\0"u8) && segment.Length >= 14) _iccChunks.TryAdd(segment[12], segment[14..].ToArray());
                        else if (marker == App14 && segment.StartsWith("Adobe"u8) && segment.Length >= 12)
                        {
                            _adobeSeen = true;
                            _adobeTransform = segment[11];
                        }
                        else _skipped.Add(marker.ToString("X2"));
                        break;
                }
            }
            if (!_frameSeen) throw new InvalidDataException("The file has no frame header (SOF).");
            if (_scans == 0) throw new InvalidDataException("The file has no scan.");
        }

        /// <summary>The next marker's code past any fill bytes, or 0 at the end of the file.</summary>
        private byte NextMarker()
        {
            while (_position < file.Length && file[_position] != MarkerPrefix) _position++;
            while (_position < file.Length && file[_position] == MarkerPrefix) _position++;
            if (_position >= file.Length) return 0;
            return file[_position++];
        }

        private ReadOnlySpan<byte> Segment()
        {
            if (_position + 2 > file.Length) throw new InvalidDataException($"The file ends at byte {file.Length} inside a marker segment.");
            int length = ReadUInt16(file, _position);
            if (length < 2 || _position + length > file.Length)
                throw new InvalidDataException($"A marker segment at byte {_position} claims {length} bytes, past the end of the file.");
            var segment = new ReadOnlySpan<byte>(file, _position + 2, length - 2);
            _position += length;
            return segment;
        }

        private void ReadFrame(ReadOnlySpan<byte> segment, bool progressive)
        {
            if (_frameSeen) throw new InvalidDataException("The file has a second frame header.");
            if (segment.Length < 6) throw new InvalidDataException($"The frame header holds {segment.Length} bytes.");
            int precision = segment[0];
            if (precision != 8) throw new NotSupportedException($"The file stores {precision}-bit samples; this reader decodes 8-bit JPEG only.");
            _height = ReadUInt16(segment, 1);
            _width = ReadUInt16(segment, 3);
            int count = segment[5];
            if (_height == 0) throw new NotSupportedException("The frame height is 0, to be given by a DNL marker, which this reader does not support.");
            if (_width == 0) throw new InvalidDataException("The frame width is 0.");
            if (count == 4) throw new NotSupportedException("The file has four components (CMYK or YCCK), which this reader does not decode.");
            if (count != 1 && count != 3) throw new NotSupportedException($"The file has {count} components; this reader decodes gray (1) and colour (3).");
            if (segment.Length != 6 + count * 3) throw new InvalidDataException($"The frame header holds {segment.Length} bytes for {count} components.");
            _components = new Component[count];
            for (int index = 0; index < count; index++)
            {
                int offset = 6 + index * 3;
                int horizontal = segment[offset + 1] >> 4, vertical = segment[offset + 1] & 15, table = segment[offset + 2];
                if (horizontal is < 1 or > MaxSamplingFactor || vertical is < 1 or > MaxSamplingFactor)
                    throw new InvalidDataException($"Component {segment[offset]} has sampling factors {horizontal}x{vertical}; each is 1 to 4.");
                if (table > 3) throw new InvalidDataException($"Component {segment[offset]} uses quantisation table {table}; there are 4.");
                for (int earlier = 0; earlier < index; earlier++)
                {
                    if (_components[earlier].Id == segment[offset]) throw new InvalidDataException($"Two components have the id {segment[offset]}.");
                }
                _components[index] = new Component { Id = segment[offset], Horizontal = horizontal, Vertical = vertical, QuantTable = table };
            }
            _maxHorizontal = _components.Max(component => component.Horizontal);
            _maxVertical = _components.Max(component => component.Vertical);
            _mcusWide = DivideUp(_width, 8 * _maxHorizontal);
            _mcusHigh = DivideUp(_height, 8 * _maxVertical);
            foreach (Component component in _components)
            {
                if (_maxHorizontal % component.Horizontal != 0 || _maxVertical % component.Vertical != 0)
                    throw new NotSupportedException($"Component {component.Id} has sampling factors {component.Horizontal}x{component.Vertical}, which do not divide the largest ({_maxHorizontal}x{_maxVertical}).");
                component.SampleWidth = DivideUp(_width * component.Horizontal, _maxHorizontal);
                component.SampleHeight = DivideUp(_height * component.Vertical, _maxVertical);
                component.BlocksWide = DivideUp(component.SampleWidth, 8);
                component.BlocksHigh = DivideUp(component.SampleHeight, 8);
                component.BlocksPerLine = _mcusWide * component.Horizontal;
                component.BlocksPerColumn = _mcusHigh * component.Vertical;
                long coefficients = (long)component.BlocksPerLine * component.BlocksPerColumn * BlockSize;
                if (coefficients > Array.MaxLength) throw new InvalidDataException($"A {_width}x{_height} image does not fit in one array.");
                component.Coefficients = new short[coefficients];
            }
            _progressive = progressive;
            _frameSeen = true;
        }

        private static int DivideUp(int value, int divisor) => (int)(((long)value + divisor - 1) / divisor);

        private void ReadQuantTables(ReadOnlySpan<byte> segment)
        {
            int offset = 0;
            while (offset < segment.Length)
            {
                int precision = segment[offset] >> 4, index = segment[offset] & 15;
                if (index > 3) throw new InvalidDataException($"DQT defines table {index}; there are 4.");
                if (precision > 1) throw new InvalidDataException($"DQT gives precision {precision}; it is 0 or 1.");
                int size = precision == 0 ? BlockSize : BlockSize * 2;
                if (offset + 1 + size > segment.Length) throw new InvalidDataException("DQT ends inside a table.");
                var table = new ushort[BlockSize];
                for (int position = 0; position < BlockSize; position++)
                {
                    int value = precision == 0 ? segment[offset + 1 + position] : ReadUInt16(segment, offset + 1 + position * 2);
                    if (value == 0) throw new InvalidDataException($"Quantisation table {index} has a zero entry.");
                    table[ZigZag[position]] = (ushort)value;
                }
                _quantTables[index] = table;
                offset += 1 + size;
            }
        }

        private void ReadHuffmanTables(ReadOnlySpan<byte> segment)
        {
            int offset = 0;
            while (offset < segment.Length)
            {
                if (offset + 17 > segment.Length) throw new InvalidDataException("DHT ends inside a table header.");
                int tableClass = segment[offset] >> 4, index = segment[offset] & 15;
                if (tableClass > 1 || index > 3) throw new InvalidDataException($"DHT defines class {tableClass} table {index}.");
                ReadOnlySpan<byte> counts = segment.Slice(offset + 1, 16);
                int total = 0;
                foreach (byte count in counts) total += count;
                if (total > 256 || offset + 17 + total > segment.Length) throw new InvalidDataException($"DHT table {tableClass}/{index} claims {total} symbols.");
                var table = new HuffmanTable(counts, segment.Slice(offset + 17, total));
                if (tableClass == 0) _dcTables[index] = table;
                else _acTables[index] = table;
                offset += 17 + total;
            }
        }

        public JpegImage Finish()
        {
            JpegColourTransform transform = _components.Length == 1 ? JpegColourTransform.None : ChooseTransform();
            PixelImage pixels = Reconstruct(transform);
            byte[]? icc = null;
            if (_iccChunks.Count > 0)
            {
                using var joined = new MemoryStream();
                foreach (byte[] chunk in _iccChunks.Values) joined.Write(chunk);
                icc = joined.ToArray();
            }
            var info = new JpegInfo
            {
                Progressive = _progressive,
                Components = _components.Length,
                Sampling = string.Join(",", _components.Select(component => $"{component.Horizontal}x{component.Vertical}")),
                ColourTransform = transform,
                RestartInterval = _restartInterval,
                Scans = _scans,
                Orientation = _orientation,
                IccProfile = icc,
                SkippedMarkers = _skipped,
            };
            return new JpegImage(pixels, info);
        }

        /// <summary>libjpeg's order: the Adobe flag, then JFIF means YCbCr, then ids 'R', 'G', 'B' mean RGB, else YCbCr.</summary>
        private JpegColourTransform ChooseTransform()
        {
            if (_adobeSeen) return _adobeTransform == 0 ? JpegColourTransform.Rgb : JpegColourTransform.YCbCr;
            if (_jfifSeen) return JpegColourTransform.YCbCr;
            bool namedRgb = _components[0].Id == 'R' && _components[1].Id == 'G' && _components[2].Id == 'B';
            return namedRgb ? JpegColourTransform.Rgb : JpegColourTransform.YCbCr;
        }
    }
}
