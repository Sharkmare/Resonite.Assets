using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Resonite.Assets.Values;

public sealed class ValueCodec<T>
{
    public required Func<BinaryReader, T> Read { get; init; }
    public required Action<BinaryWriter, T> Write { get; init; }
    public required Func<JsonElement, T> FromJson { get; init; }
    public required Action<Utf8JsonWriter, T> ToJson { get; init; }
    public bool HasJsonForm { get; init; } = true;

    public static ValueCodec<T> Default { get; } = ValueCodecs.Resolve<T>();
}

internal static class ValueCodecs
{
    private static readonly Dictionary<Type, object> Codecs = Build();

    // Composites take their component codec from the table, so primitives go in first.
    private static Dictionary<Type, object> Build()
    {
        var codecs = new Dictionary<Type, object>();
        codecs[typeof(bool)] = Primitive(reader => reader.ReadBoolean(), (writer, value) => writer.Write(value), json => json.GetBoolean(), (json, value) => json.WriteBooleanValue(value));
        codecs[typeof(byte)] = Primitive(reader => reader.ReadByte(), (writer, value) => writer.Write(value), Integer<byte>, (json, value) => json.WriteNumberValue(value));
        codecs[typeof(ushort)] = Primitive(reader => reader.ReadUInt16(), (writer, value) => writer.Write(value), Integer<ushort>, (json, value) => json.WriteNumberValue(value));
        codecs[typeof(uint)] = Primitive(reader => reader.ReadUInt32(), (writer, value) => writer.Write(value), Integer<uint>, (json, value) => json.WriteNumberValue(value));
        codecs[typeof(ulong)] = Primitive(reader => reader.ReadUInt64(), (writer, value) => writer.Write(value), Integer<ulong>, (json, value) => json.WriteNumberValue(value));
        codecs[typeof(sbyte)] = Primitive(reader => reader.ReadSByte(), (writer, value) => writer.Write(value), Integer<sbyte>, (json, value) => json.WriteNumberValue(value));
        codecs[typeof(short)] = Primitive(reader => reader.ReadInt16(), (writer, value) => writer.Write(value), Integer<short>, (json, value) => json.WriteNumberValue(value));
        codecs[typeof(int)] = Primitive(reader => reader.ReadInt32(), (writer, value) => writer.Write(value), Integer<int>, (json, value) => json.WriteNumberValue(value));
        codecs[typeof(long)] = Primitive(reader => reader.ReadInt64(), (writer, value) => writer.Write(value), Integer<long>, (json, value) => json.WriteNumberValue(value));
        codecs[typeof(float)] = Primitive(reader => reader.ReadSingle(), (writer, value) => writer.Write(value), Single, (json, value) =>
        {
            RequireWritable(value);
            json.WriteNumberValue(value);
        });
        codecs[typeof(double)] = Primitive(reader => reader.ReadDouble(), (writer, value) => writer.Write(value), Double, (json, value) =>
        {
            RequireWritable(value);
            json.WriteNumberValue(value);
        });
        codecs[typeof(string)] = Primitive(reader => reader.ReadString(), (writer, value) => writer.Write(value ?? throw new InvalidOperationException("A null string cannot be stored; BinaryWriter refuses it in the engine too.")), json => json.GetString()!, (json, value) => json.WriteStringValue(value));
        codecs[typeof(Bool2)] = Composite<Bool2, bool>(codecs);
        codecs[typeof(Bool3)] = Composite<Bool3, bool>(codecs);
        codecs[typeof(Bool4)] = Composite<Bool4, bool>(codecs);
        codecs[typeof(Int2)] = Composite<Int2, int>(codecs);
        codecs[typeof(Int3)] = Composite<Int3, int>(codecs);
        codecs[typeof(Int4)] = Composite<Int4, int>(codecs);
        codecs[typeof(UInt2)] = Composite<UInt2, uint>(codecs);
        codecs[typeof(UInt3)] = Composite<UInt3, uint>(codecs);
        codecs[typeof(UInt4)] = Composite<UInt4, uint>(codecs);
        codecs[typeof(Long2)] = Composite<Long2, long>(codecs);
        codecs[typeof(Long3)] = Composite<Long3, long>(codecs);
        codecs[typeof(Long4)] = Composite<Long4, long>(codecs);
        codecs[typeof(Float2)] = Composite<Float2, float>(codecs);
        codecs[typeof(Float3)] = Composite<Float3, float>(codecs);
        codecs[typeof(Float4)] = Composite<Float4, float>(codecs);
        codecs[typeof(FloatQ)] = Composite<FloatQ, float>(codecs);
        codecs[typeof(Float2x2)] = Composite<Float2x2, float>(codecs);
        codecs[typeof(Float3x3)] = Composite<Float3x3, float>(codecs);
        codecs[typeof(Float4x4)] = Composite<Float4x4, float>(codecs);
        codecs[typeof(Double2)] = Composite<Double2, double>(codecs);
        codecs[typeof(Double3)] = Composite<Double3, double>(codecs);
        codecs[typeof(Double4)] = Composite<Double4, double>(codecs);
        codecs[typeof(DoubleQ)] = Composite<DoubleQ, double>(codecs);
        codecs[typeof(Double2x2)] = Composite<Double2x2, double>(codecs);
        codecs[typeof(Double3x3)] = Composite<Double3x3, double>(codecs);
        codecs[typeof(Double4x4)] = Composite<Double4x4, double>(codecs);
        codecs[typeof(Color)] = Composite<Color, float>(codecs);
        codecs[typeof(Color32)] = Composite<Color32, byte>(codecs);
        return codecs;
    }

    // BinaryWriterExtensions.WriteNullable, used by raw and discrete string tracks but not curve tracks.
    public static readonly ValueCodec<string?> NullableString = new()
    {
        Read = reader => reader.ReadBoolean() ? reader.ReadString() : null,
        Write = (writer, value) =>
        {
            writer.Write(value is not null);
            if (value is not null)
                writer.Write(value);
        },
        FromJson = json => json.ValueKind == JsonValueKind.Null ? null : json.GetString(),
        ToJson = (json, value) => json.WriteStringValue(value),
    };

    public static ValueCodec<T> Resolve<T>() => Codecs.TryGetValue(typeof(T), out object? codec)
        ? (ValueCodec<T>)codec
        : throw new NotSupportedException($"{typeof(T).Name} is not a Resonite asset value type.");

    private static T Integer<T>(JsonElement json) where T : struct, IBinaryInteger<T>, IMinMaxValue<T>
    {
        if (json.ValueKind != JsonValueKind.Number)
            throw new InvalidDataException($"Expected an integer, found {json.ValueKind}.");
        string text = json.GetRawText();
        if (text.AsSpan().IndexOfAny('.', 'e', 'E') >= 0)
            throw new InvalidDataException($"{text} is not an integer.");
        // Int128 reads -0 as zero, which GetByte and the other unsigned readers refuse.
        if (!Int128.TryParse(text, CultureInfo.InvariantCulture, out Int128 wide)
            || wide < Int128.CreateChecked(T.MinValue) || wide > Int128.CreateChecked(T.MaxValue))
            throw new InvalidDataException($"{text} does not fit {ElementTypes.Of<T>().EngineName()}.");
        return T.CreateChecked(wide);
    }

    private static float Single(JsonElement json)
    {
        float value = json.GetSingle();
        return float.IsFinite(value) ? value : throw new InvalidDataException($"{json.GetRawText()} is not a finite float.");
    }

    private static double Double(JsonElement json)
    {
        double value = json.GetDouble();
        return double.IsFinite(value) ? value : throw new InvalidDataException($"{json.GetRawText()} is not a finite double.");
    }

    private static void RequireWritable(double value)
    {
        if (!double.IsFinite(value))
            throw new NotSupportedException($"{value.ToString(CultureInfo.InvariantCulture)} cannot be written to AnimJ.");
    }

    private static T Named<T>(string name, Func<T> read)
    {
        try
        {
            return read();
        }
        catch (InvalidDataException error)
        {
            throw new InvalidDataException($"{name}: {error.Message}", error);
        }
    }

    private static ValueCodec<T> Primitive<T>(
        Func<BinaryReader, T> read, Action<BinaryWriter, T> write,
        Func<JsonElement, T> fromJson, Action<Utf8JsonWriter, T> toJson)
        => new() { Read = read, Write = write, FromJson = fromJson, ToJson = toJson };

    private static ValueCodec<TSelf> Composite<TSelf, TComponent>(Dictionary<Type, object> codecs)
        where TSelf : unmanaged, IComposite<TSelf, TComponent>
        where TComponent : unmanaged
    {
        int count = Unsafe.SizeOf<TSelf>() / Unsafe.SizeOf<TComponent>();
        string[] names = TSelf.Layout.Names;
        if (names.Length != count)
            throw new InvalidOperationException($"{typeof(TSelf).Name} has {count} components but {names.Length} names.");
        var component = (ValueCodec<TComponent>)codecs[typeof(TComponent)];
        bool packedFlags = typeof(TComponent) == typeof(bool);
        bool hasJsonForm = TSelf.Layout.HasJsonForm;
        int? opaqueAlphaIndex = TSelf.Layout == CompositeLayout.Rgba ? count - 1 : null;

        return new ValueCodec<TSelf>
        {
            HasJsonForm = TSelf.Layout.HasJsonForm,
            Read = reader =>
            {
                TSelf value = default;
                Span<TComponent> parts = Components<TSelf, TComponent>(ref value, count);
                if (packedFlags)
                {
                    byte flags = reader.ReadByte();
                    Span<bool> bits = MemoryMarshal.Cast<TComponent, bool>(parts);
                    for (int index = 0; index < count; index++)
                        bits[index] = (flags & (1 << index)) != 0;
                }
                else
                {
                    for (int index = 0; index < count; index++)
                        parts[index] = component.Read(reader);
                }
                return value;
            },
            Write = (writer, value) =>
            {
                Span<TComponent> parts = Components<TSelf, TComponent>(ref value, count);
                if (packedFlags)
                {
                    Span<bool> bits = MemoryMarshal.Cast<TComponent, bool>(parts);
                    byte flags = 0;
                    for (int index = 0; index < count; index++)
                        flags |= (byte)(bits[index] ? 1 << index : 0);
                    writer.Write(flags);
                }
                else
                {
                    foreach (TComponent part in parts)
                        component.Write(writer, part);
                }
            },
            FromJson = json =>
            {
                RequireJsonForm<TSelf>(hasJsonForm);
                TSelf value = default;
                Span<TComponent> parts = Components<TSelf, TComponent>(ref value, count);
                for (int index = 0; index < count; index++)
                {
                    if (json.TryGetProperty(names[index], out JsonElement part))
                        parts[index] = Named(names[index], () => component.FromJson(part));
                    else if (index == opaqueAlphaIndex)
                        parts[index] = OpaqueAlpha<TComponent>();
                }
                return value;
            },
            ToJson = (json, value) =>
            {
                RequireJsonForm<TSelf>(hasJsonForm);
                Span<TComponent> parts = Components<TSelf, TComponent>(ref value, count);
                json.WriteStartObject();
                for (int index = 0; index < count; index++)
                {
                    json.WritePropertyName(names[index]);
                    component.ToJson(json, parts[index]);
                }
                json.WriteEndObject();
            },
        };
    }

    private static Span<TComponent> Components<TSelf, TComponent>(ref TSelf value, int count)
        where TSelf : unmanaged where TComponent : unmanaged
        => MemoryMarshal.CreateSpan(ref Unsafe.As<TSelf, TComponent>(ref value), count);

    private static void RequireJsonForm<TSelf>(bool hasJsonForm) where TSelf : unmanaged
    {
        if (!hasJsonForm)
            throw new NotSupportedException($"{typeof(TSelf).Name} has no JSON form the engine can read.");
    }

    // color and color32 default a missing alpha to opaque in their JSON constructors, others to 0.
    private static TComponent OpaqueAlpha<TComponent>() where TComponent : unmanaged
        => typeof(TComponent) == typeof(byte) ? (TComponent)(object)byte.MaxValue : (TComponent)(object)1f;
}
