namespace Resonite.Assets.Values;

// Index order of the Elements.Assets.AnimX table; files store the index.
public enum ElementType : byte
{
    Bool, Bool2, Bool3, Bool4,
    Byte, UShort, UInt, ULong, SByte, Short, Int, Long,
    Int2, Int3, Int4, UInt2, UInt3, UInt4, Long2, Long3, Long4,
    Float, Float2, Float3, Float4, FloatQ, Float2x2, Float3x3, Float4x4,
    Double, Double2, Double3, Double4, DoubleQ, Double2x2, Double3x3, Double4x4,
    Color, Color32, String,
}

public interface IElementVisitor<out TResult>
{
    TResult Visit<T>();
}

public static class ElementTypes
{
    // Elements.Core GetNiceName: C# keyword aliases for primitives, the engine type name otherwise. AnimJ files use these.
    private static readonly string[] Names =
    [
        "bool", "bool2", "bool3", "bool4",
        "byte", "ushort", "uint", "ulong", "sbyte", "short", "int", "long",
        "int2", "int3", "int4", "uint2", "uint3", "uint4", "long2", "long3", "long4",
        "float", "float2", "float3", "float4", "floatQ", "float2x2", "float3x3", "float4x4",
        "double", "double2", "double3", "double4", "doubleQ", "double2x2", "double3x3", "double4x4",
        "color", "color32", "string",
    ];

    private static readonly Dictionary<string, ElementType> ByName =
        Names.Select((name, index) => (name, index)).ToDictionary(pair => pair.name, pair => (ElementType)pair.index);

    public static int Count => Names.Length;

    public static string EngineName(this ElementType type) => Names[(int)type];

    public static ElementType FromEngineName(string name) => ByName.TryGetValue(name, out ElementType type)
        ? type
        : throw new NotSupportedException($"'{name}' is not an AnimX element type.");

    public static ElementType FromIndex(int index) => index >= 0 && index < Names.Length
        ? (ElementType)index
        : throw new InvalidDataException($"Element type index {index} is outside the AnimX table.");

    // Matrices have no JSON constructor, so an AnimJ file cannot carry them.
    public static bool HasJsonForm(this ElementType type) => type.Visit(new JsonFormVisitor());

    public static ElementType Of<T>() => ElementTypeOf<T>.Value
        ?? throw new NotSupportedException($"{typeof(T).Name} is not an AnimX element type.");

    public static TResult Visit<TResult>(this ElementType type, IElementVisitor<TResult> visitor) => type switch
    {
        ElementType.Bool => visitor.Visit<bool>(),
        ElementType.Bool2 => visitor.Visit<Bool2>(),
        ElementType.Bool3 => visitor.Visit<Bool3>(),
        ElementType.Bool4 => visitor.Visit<Bool4>(),
        ElementType.Byte => visitor.Visit<byte>(),
        ElementType.UShort => visitor.Visit<ushort>(),
        ElementType.UInt => visitor.Visit<uint>(),
        ElementType.ULong => visitor.Visit<ulong>(),
        ElementType.SByte => visitor.Visit<sbyte>(),
        ElementType.Short => visitor.Visit<short>(),
        ElementType.Int => visitor.Visit<int>(),
        ElementType.Long => visitor.Visit<long>(),
        ElementType.Int2 => visitor.Visit<Int2>(),
        ElementType.Int3 => visitor.Visit<Int3>(),
        ElementType.Int4 => visitor.Visit<Int4>(),
        ElementType.UInt2 => visitor.Visit<UInt2>(),
        ElementType.UInt3 => visitor.Visit<UInt3>(),
        ElementType.UInt4 => visitor.Visit<UInt4>(),
        ElementType.Long2 => visitor.Visit<Long2>(),
        ElementType.Long3 => visitor.Visit<Long3>(),
        ElementType.Long4 => visitor.Visit<Long4>(),
        ElementType.Float => visitor.Visit<float>(),
        ElementType.Float2 => visitor.Visit<Float2>(),
        ElementType.Float3 => visitor.Visit<Float3>(),
        ElementType.Float4 => visitor.Visit<Float4>(),
        ElementType.FloatQ => visitor.Visit<FloatQ>(),
        ElementType.Float2x2 => visitor.Visit<Float2x2>(),
        ElementType.Float3x3 => visitor.Visit<Float3x3>(),
        ElementType.Float4x4 => visitor.Visit<Float4x4>(),
        ElementType.Double => visitor.Visit<double>(),
        ElementType.Double2 => visitor.Visit<Double2>(),
        ElementType.Double3 => visitor.Visit<Double3>(),
        ElementType.Double4 => visitor.Visit<Double4>(),
        ElementType.DoubleQ => visitor.Visit<DoubleQ>(),
        ElementType.Double2x2 => visitor.Visit<Double2x2>(),
        ElementType.Double3x3 => visitor.Visit<Double3x3>(),
        ElementType.Double4x4 => visitor.Visit<Double4x4>(),
        ElementType.Color => visitor.Visit<Color>(),
        ElementType.Color32 => visitor.Visit<Color32>(),
        ElementType.String => visitor.Visit<string>(),
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
    };

    private sealed class JsonFormVisitor : IElementVisitor<bool>
    {
        public bool Visit<T>() => ValueCodec<T>.Default.HasJsonForm;
    }

    private sealed class TypeOfVisitor : IElementVisitor<Type>
    {
        public Type Visit<T>() => typeof(T);
    }

    private static class ElementTypeOf<T>
    {
        public static readonly ElementType? Value = Enum.GetValues<ElementType>()
            .Cast<ElementType?>()
            .FirstOrDefault(type => type!.Value.Visit(new TypeOfVisitor()) == typeof(T));
    }
}
