using Resonite.Assets.Values;

namespace Resonite.Assets.Animations;

public sealed class Animation
{
    public string Name { get; set; } = "";

    // AnimX defaults the global duration to float.MaxValue, which plays until the longest track ends.
    public float GlobalDuration { get; set; } = float.MaxValue;

    public List<AnimationTrack> Tracks { get; } = [];

    public float MaxTrackDuration => Tracks.Count == 0 ? 0f : Tracks.Max(track => track.Duration);

    public AnimationTrack? FindTrack(string node, string property)
        => Tracks.Find(track => track.Node == node && track.Property == property);
}

// TrackType in Elements.Assets. Bezier exists in the enum, but AnimX.GetTrackType refuses it.
public enum TrackKind : byte
{
    Raw,
    Discrete,
    Curve,
    Bezier,
}

public enum KeyframeInterpolation : byte
{
    Hold,
    Linear,
    Tangent,
    CubicBezier,
}

public static class KeyframeInterpolations
{
    public static bool RequiresTangents(this KeyframeInterpolation interpolation) => interpolation switch
    {
        KeyframeInterpolation.Hold or KeyframeInterpolation.Linear => false,
        KeyframeInterpolation.Tangent or KeyframeInterpolation.CubicBezier => true,
        _ => throw new NotSupportedException($"Unknown interpolation {interpolation}."),
    };
}

public readonly record struct Keyframe<T>(float Time, T Value);

public readonly record struct Tangents<T>(T Left, T Right);

public abstract class AnimationTrack
{
    public string Node { get; set; } = "";
    public string Property { get; set; } = "";

    public abstract TrackKind Kind { get; }
    public abstract ElementType ElementType { get; }
    public abstract int FrameCount { get; }
    public abstract float Duration { get; }

    internal abstract void WriteFrames(BinaryWriter writer);
    internal abstract void ReadFrames(BinaryReader reader, int count);
}

public abstract class AnimationTrack<T> : AnimationTrack
{
    protected static ValueCodec<T> Codec => ValueCodec<T>.Default;

    // Raw and discrete tracks store strings as nullable; every other element type is coded the same in all kinds.
    protected static ValueCodec<T> NullableCodec { get; } = typeof(T) == typeof(string)
        ? (ValueCodec<T>)(object)ValueCodecs.NullableString
        : ValueCodec<T>.Default;

    public override ElementType ElementType => ElementTypes.Of<T>();
}

public sealed class RawTrack<T> : AnimationTrack<T>
{
    public float Interval { get; set; }
    public List<T> Frames { get; } = [];

    public override TrackKind Kind => TrackKind.Raw;
    public override int FrameCount => Frames.Count;
    public override float Duration => Frames.Count * Interval;

    internal override void WriteFrames(BinaryWriter writer)
    {
        writer.Write(Interval);
        foreach (T frame in Frames)
            NullableCodec.Write(writer, frame);
    }

    internal override void ReadFrames(BinaryReader reader, int count)
    {
        Interval = reader.ReadSingle();
        Frames.Capacity = count;
        for (int index = 0; index < count; index++)
            Frames.Add(NullableCodec.Read(reader));
    }
}

public sealed class DiscreteTrack<T> : AnimationTrack<T>
{
    public List<Keyframe<T>> Keyframes { get; } = [];

    public override TrackKind Kind => TrackKind.Discrete;
    public override int FrameCount => Keyframes.Count;
    public override float Duration => Keyframes.Count == 0 ? 0f : Keyframes[^1].Time;

    // DiscreteAnimationTrack.InsertKeyFrame: after every keyframe at an earlier time, and after the last one at an equal or later time.
    public int Insert(float time, T value)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(time);
        int index = KeyframeOrder.InsertionIndex(Keyframes.Count, index => Keyframes[index].Time, time);
        Keyframes.Insert(index, new Keyframe<T>(time, value));
        return index;
    }

    internal override void WriteFrames(BinaryWriter writer)
    {
        foreach (Keyframe<T> keyframe in Keyframes)
        {
            writer.Write(keyframe.Time);
            NullableCodec.Write(writer, keyframe.Value);
        }
    }

    internal override void ReadFrames(BinaryReader reader, int count)
    {
        Keyframes.Capacity = count;
        for (int index = 0; index < count; index++)
        {
            float time = reader.ReadSingle();
            Keyframes.Add(new Keyframe<T>(time, NullableCodec.Read(reader)));
        }
    }
}

public sealed class CurveTrack<T> : AnimationTrack<T>
{
    private const byte PerKeyframeInterpolationFlag = 1;
    private const byte TangentsFlag = 2;

    public List<Keyframe<T>> Keyframes { get; } = [];
    public KeyframeInterpolation SharedInterpolation { get; set; }
    public List<KeyframeInterpolation>? Interpolations { get; set; }
    public List<Tangents<T>>? Tangents { get; set; }

    public override TrackKind Kind => TrackKind.Curve;
    public override int FrameCount => Keyframes.Count;
    public override float Duration => Keyframes.Count == 0 ? 0f : Keyframes[^1].Time;

    public KeyframeInterpolation InterpolationAt(int index) => Interpolations?[index] ?? SharedInterpolation;

    // CurveAnimationTrack.InsertKeyFrame with its EnsureArrays: the first keyframe sets the shared interpolation, a different one later switches to per-keyframe interpolations, and an interpolation that needs tangents adds them.
    public int Insert(float time, T value, KeyframeInterpolation interpolation = KeyframeInterpolation.Linear, T? leftTangent = default, T? rightTangent = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(time);
        if (interpolation.RequiresTangents() && Tangents is null)
            Tangents = [.. Enumerable.Repeat(default(Tangents<T>), Keyframes.Count)];
        if (Interpolations is null && interpolation != SharedInterpolation)
        {
            if (Keyframes.Count == 0)
                SharedInterpolation = interpolation;
            else
                Interpolations = [.. Enumerable.Repeat(SharedInterpolation, Keyframes.Count)];
        }

        int index = KeyframeOrder.InsertionIndex(Keyframes.Count, index => Keyframes[index].Time, time);
        Interpolations?.Insert(index, interpolation);
        Tangents?.Insert(index, new Tangents<T>(leftTangent!, rightTangent!));
        Keyframes.Insert(index, new Keyframe<T>(time, value));
        return index;
    }

    internal override void WriteFrames(BinaryWriter writer)
    {
        Validate();
        byte flags = (byte)((Interpolations is null ? 0 : PerKeyframeInterpolationFlag) | (Tangents is null ? 0 : TangentsFlag));
        writer.Write(flags);
        if (Interpolations is null)
            writer.Write((byte)SharedInterpolation);
        else
            foreach (KeyframeInterpolation interpolation in Interpolations)
                writer.Write((byte)interpolation);
        foreach (Keyframe<T> keyframe in Keyframes)
        {
            Codec.Write(writer, keyframe.Value);
            writer.Write(keyframe.Time);
        }
        if (Tangents is null)
            return;
        foreach (Tangents<T> tangents in Tangents)
        {
            Codec.Write(writer, tangents.Left);
            Codec.Write(writer, tangents.Right);
        }
    }

    internal override void ReadFrames(BinaryReader reader, int count)
    {
        byte flags = reader.ReadByte();
        if ((flags & PerKeyframeInterpolationFlag) != 0)
        {
            Interpolations = new List<KeyframeInterpolation>(count);
            for (int index = 0; index < count; index++)
                Interpolations.Add((KeyframeInterpolation)reader.ReadByte());
        }
        else
        {
            SharedInterpolation = (KeyframeInterpolation)reader.ReadByte();
        }
        Keyframes.Capacity = count;
        for (int index = 0; index < count; index++)
        {
            T value = Codec.Read(reader);
            Keyframes.Add(new Keyframe<T>(reader.ReadSingle(), value));
        }
        if ((flags & TangentsFlag) == 0)
            return;
        Tangents = new List<Tangents<T>>(count);
        for (int index = 0; index < count; index++)
        {
            T left = Codec.Read(reader);
            Tangents.Add(new Tangents<T>(left, Codec.Read(reader)));
        }
    }

    private void Validate()
    {
        if (Interpolations is not null && Interpolations.Count != Keyframes.Count)
            throw new InvalidOperationException($"Track {Node}.{Property} has {Interpolations.Count} interpolations for {Keyframes.Count} keyframes.");
        if (Tangents is not null && Tangents.Count != Keyframes.Count)
            throw new InvalidOperationException($"Track {Node}.{Property} has {Tangents.Count} tangent pairs for {Keyframes.Count} keyframes.");
    }
}

internal static class KeyframeOrder
{
    public static int InsertionIndex(int count, Func<int, float> timeAt, float time)
    {
        if (count == 0 || time >= timeAt(count - 1))
            return count;
        int index = 0;
        while (index < count && timeAt(index) < time)
            index++;
        return index;
    }
}
