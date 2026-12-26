using System.Text;
using Resonite.Assets.Animations;
using Resonite.Assets.Binary;
using Resonite.Assets.Compression;
using Resonite.Assets.Tests.Fixtures;
using Resonite.Assets.Values;

namespace Resonite.Assets.Tests;

public class AnimationTests
{
    public static TheoryData<string> AnimationNames() => [.. FixtureCatalog.Animations.Keys];

    [Theory]
    [MemberData(nameof(AnimationNames))]
    public void Every_track_and_value_reads_back(string name)
    {
        Animation written = FixtureCatalog.Animations[name]();
        Animation read = AnimXFormat.Read(new MemoryStream(AnimXFormat.ToArray(written, AssetEncoding.Lzma)));

        Assert.Equal(written.Name, read.Name);
        Assert.Equal(written.GlobalDuration, read.GlobalDuration);
        Assert.Equal(written.Tracks.Count, read.Tracks.Count);
        for (int index = 0; index < written.Tracks.Count; index++)
            Assert.True(TrackComparer.Same(written.Tracks[index], read.Tracks[index]), $"Track {index} ({written.Tracks[index].ElementType}) differs.");
    }

    [Fact]
    public void Nan_times_and_values_keep_their_bits()
    {
        static float Single(uint bits) => BitConverter.UInt32BitsToSingle(bits);
        var raw = new RawTrack<float> { Node = "n", Property = "raw", Interval = Single(0x7FC00001) };
        raw.Frames.AddRange([0.5f, Single(0x7F800001), Single(0xFFC00000)]);
        var discrete = new DiscreteTrack<Float3> { Node = "n", Property = "discrete" };
        discrete.Insert(1f, new Float3(Single(0x7FA00000), -0f, float.PositiveInfinity));
        discrete.Insert(Single(0x7FC00002), new Float3(1, 2, 3));
        var curve = new CurveTrack<double> { Node = "n", Property = "curve" };
        curve.Insert(1f, BitConverter.UInt64BitsToDouble(0x7FF0000000000001));
        curve.Insert(Single(0x7FC00004), 2.0);
        curve.Insert(2f, 3.0);
        var built = new Animation { Name = "nan", GlobalDuration = Single(0x7FC00003) };
        built.Tracks.AddRange([raw, discrete, curve]);
        byte[] expected = File.ReadAllBytes(FixtureFiles.PathOf("number_edges/containers/nan.animx"));

        Assert.Equal(expected, AnimXFormat.ToArray(built, AssetEncoding.Plain));
        Assert.Equal(expected, AnimXFormat.ToArray(AnimXFormat.Read(new MemoryStream(expected)), AssetEncoding.Plain));
        Assert.Equal(2f, built.MaxTrackDuration);
    }

    [Fact]
    public void Curve_insert_follows_the_engine_order_and_array_rules()
    {
        Animation animation = FixtureCatalog.Animations["curve_interpolations"]();
        var mixed = (CurveTrack<Float3>)animation.Tracks[1];

        Assert.Equal([0f, 0.5f, 1f, 1f], mixed.Keyframes.Select(keyframe => keyframe.Time));
        Assert.Equal(new Float3(4, 5, 6), mixed.Keyframes[3].Value);
        Assert.Equal([KeyframeInterpolation.Linear, KeyframeInterpolation.Hold, KeyframeInterpolation.Tangent, KeyframeInterpolation.CubicBezier], mixed.Interpolations!);
        Assert.Equal(default, mixed.Tangents![0]);
        Assert.Null(((CurveTrack<FloatQ>)animation.Tracks[2]).Interpolations);
    }

    [Fact]
    public void Version_0_packs_kind_and_element_type_into_one_byte()
    {
        using var file = new MemoryStream();
        using (var writer = new BinaryWriter(file, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write("AnimX");
            writer.Write(0);
            writer.WriteVarUInt(1);
            writer.Write(1f);
            writer.Write("Old");
            writer.Write((byte)AssetEncoding.Plain);
            writer.Write((byte)(((int)ElementType.Float << 1) | 1));
            writer.Write("Node");
            writer.Write("Property");
            writer.WriteVarUInt(1);
            writer.Write((byte)0);
            writer.Write((byte)KeyframeInterpolation.Linear);
            writer.Write(0.5f);
            writer.Write(0f);
        }
        file.Position = 0;

        Animation animation = AnimXFormat.Read(file);

        var track = Assert.IsType<CurveTrack<float>>(Assert.Single(animation.Tracks));
        Assert.Equal(KeyframeInterpolation.Linear, track.SharedInterpolation);
        Assert.Equal(new Keyframe<float>(0f, 0.5f), track.Keyframes[0]);
    }

    [Fact]
    public void AnimJ_refuses_a_track_whose_properties_are_out_of_order()
    {
        const string json = """{"tracks":[{"valueType":"float","trackType":"Raw","data":{}}]}""";
        Assert.Throws<InvalidDataException>(() => AnimJFormat.Parse(Encoding.UTF8.GetBytes(json)));
    }

    [Fact]
    public void AnimJ_applies_the_importer_defaults()
    {
        const string json = """
            {"name":"Defaults","tracks":[
              {"trackType":"Curve","valueType":"color","data":{"node":"N","property":"Tint","keyframes":[
                {"time":2,"value":{"r":1,"g":0,"b":0}},{"time":1,"value":{"r":0,"g":1,"b":0},"interpolation":"linear"}]}},
              {"trackType":"Raw","valueType":"float","data":{"node":"N","property":"Raw","interval":4,"keyframes":[1,2,3]}}]}
            """;
        Animation animation = AnimJFormat.Parse(Encoding.UTF8.GetBytes(json));

        var tint = (CurveTrack<Color>)animation.Tracks[0];
        Assert.Equal(new Color(0, 1, 0, 1), tint.Keyframes[0].Value);
        Assert.Equal(KeyframeInterpolation.Linear, tint.InterpolationAt(0));
        Assert.Equal(KeyframeInterpolation.Hold, tint.InterpolationAt(1));
        // A zero global duration takes the longest track, and a raw track reports its interval.
        Assert.Equal(4f, animation.GlobalDuration);
    }

    [Fact]
    public void AnimJ_cannot_write_a_matrix_track()
    {
        var animation = new Animation();
        animation.Tracks.Add(new RawTrack<Float4x4> { Interval = 1, Frames = { Float4x4.Identity } });
        Assert.Throws<NotSupportedException>(() => AnimJFormat.Write(new MemoryStream(), animation));
    }

    [Fact]
    public void Bezier_tracks_are_refused()
    {
        Assert.Throws<NotSupportedException>(() => Tracks.Create(TrackKind.Bezier, ElementType.Float));
    }

    private static class TrackComparer
    {
        public static bool Same(AnimationTrack left, AnimationTrack right)
            => left.GetType() == right.GetType() && left.Node == right.Node && left.Property == right.Property
               && left.ElementType.Visit(new Visitor(left, right));

        private sealed class Visitor(AnimationTrack left, AnimationTrack right) : IElementVisitor<bool>
        {
            public bool Visit<T>() => (left, right) switch
            {
                (RawTrack<T> a, RawTrack<T> b) => a.Interval == b.Interval && a.Frames.SequenceEqual(b.Frames),
                (DiscreteTrack<T> a, DiscreteTrack<T> b) => a.Keyframes.SequenceEqual(b.Keyframes),
                (CurveTrack<T> a, CurveTrack<T> b) => a.Keyframes.SequenceEqual(b.Keyframes)
                    && Enumerable.Range(0, a.FrameCount).All(index => a.InterpolationAt(index) == b.InterpolationAt(index))
                    && (a.Tangents is null ? b.Tangents is null : b.Tangents is not null && a.Tangents.SequenceEqual(b.Tangents)),
                _ => false,
            };
        }
    }
}
