using System.Text;
using Resonite.Assets.Binary;
using Resonite.Assets.Compression;
using Resonite.Assets.Values;

namespace Resonite.Assets.Animations;

public static class AnimXFormat
{
    public const string Magic = "AnimX";
    public const int Version = 1;

    public static Animation Read(string path)
    {
        using FileStream file = File.OpenRead(path);
        return Read(file);
    }

    public static Animation Read(Stream input)
    {
        BinaryExtensions.RequireLittleEndian();
        using var header = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);
        if (header.ReadString() != Magic)
            throw new InvalidDataException("Invalid AnimX header.");
        int version = header.ReadInt32();
        if (version > Version)
            throw new InvalidDataException($"AnimX version {version} is newer than the supported {Version}.");
        int trackCount = header.ReadVarCount();
        var animation = new Animation { GlobalDuration = header.ReadSingle(), Name = header.ReadString() };
        var encoding = (AssetEncoding)header.ReadByte();

        using var body = new BinaryReader(new MemoryStream(AssetPayload.Read(input, encoding), writable: false), Encoding.UTF8);
        for (int index = 0; index < trackCount; index++)
        {
            (TrackKind kind, ElementType elementType) = ReadTrackType(body, version);
            AnimationTrack track = Tracks.Create(kind, elementType);
            track.Node = body.ReadString();
            track.Property = body.ReadString();
            track.ReadFrames(body, body.ReadVarCount());
            animation.Tracks.Add(track);
        }
        return animation;
    }

    public static void Write(string path, Animation animation, AssetEncoding encoding = AssetEncoding.Lzma)
    {
        StagedFile.Write(path, staged =>
        {
            using FileStream file = File.Create(staged);
            Write(file, animation, encoding);
        });
    }

    public static byte[] ToArray(Animation animation, AssetEncoding encoding = AssetEncoding.Lzma)
    {
        using var buffer = new MemoryStream();
        Write(buffer, animation, encoding);
        return buffer.ToArray();
    }

    public static void Write(Stream output, Animation animation, AssetEncoding encoding = AssetEncoding.Lzma)
    {
        BinaryExtensions.RequireLittleEndian();
        if (animation.GlobalDuration < 0)
            throw new InvalidOperationException("Global duration cannot be negative.");
        using (var header = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true))
        {
            header.Write(Magic);
            header.Write(Version);
            header.WriteVarUInt((ulong)animation.Tracks.Count);
            header.Write(animation.GlobalDuration);
            header.Write(animation.Name);
            header.Write((byte)encoding);
        }

        using var body = new MemoryStream();
        using (var writer = new BinaryWriter(body, Encoding.UTF8, leaveOpen: true))
        {
            foreach (AnimationTrack track in animation.Tracks)
            {
                if (track.Kind == TrackKind.Bezier)
                    throw new NotSupportedException("AnimX has no Bezier track implementation.");
                writer.Write((byte)track.Kind);
                writer.Write((byte)track.ElementType);
                writer.Write(track.Node);
                writer.Write(track.Property);
                writer.WriteVarUInt((ulong)track.FrameCount);
                track.WriteFrames(writer);
            }
        }
        AssetPayload.Write(output, body.GetBuffer().AsSpan(0, (int)body.Length), encoding);
    }

    // Version 0 packed the kind into bit 0 (raw or curve) and the element type above it.
    private static (TrackKind Kind, ElementType ElementType) ReadTrackType(BinaryReader reader, int version)
    {
        if (version == 0)
        {
            byte packed = reader.ReadByte();
            return ((packed & 1) == 0 ? TrackKind.Raw : TrackKind.Curve, ElementTypes.FromIndex(packed >> 1));
        }
        var kind = (TrackKind)reader.ReadByte();
        return (kind, ElementTypes.FromIndex(reader.ReadByte()));
    }
}

public static class Tracks
{
    public static AnimationTrack Create(TrackKind kind, ElementType elementType) => kind switch
    {
        TrackKind.Raw or TrackKind.Discrete or TrackKind.Curve => elementType.Visit(new TrackFactory(kind)),
        _ => throw new NotSupportedException($"Track kind {kind} has no AnimX implementation."),
    };

    private sealed class TrackFactory(TrackKind kind) : IElementVisitor<AnimationTrack>
    {
        public AnimationTrack Visit<T>() => kind switch
        {
            TrackKind.Raw => new RawTrack<T>(),
            TrackKind.Discrete => new DiscreteTrack<T>(),
            _ => new CurveTrack<T>(),
        };
    }
}
