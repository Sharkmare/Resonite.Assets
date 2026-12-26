using Resonite.Assets.Binary;
using System.Globalization;
using System.Text.Json;
using Resonite.Assets.Values;

namespace Resonite.Assets.Animations;

// Follows Elements.Assets.AnimJImporter and its track property order: trackType, valueType, data.
public static class AnimJFormat
{
    public static Animation Read(string path) => Parse(File.ReadAllBytes(path));

    public static Animation Parse(ReadOnlySpan<byte> utf8Json)
    {
        JsonInput.Validate(utf8Json);
        var reader = new Utf8JsonReader(utf8Json, new JsonReaderOptions { AllowTrailingCommas = false });
        using JsonDocument document = JsonDocument.ParseValue(ref reader);
        JsonElement root = document.RootElement;
        var animation = new Animation
        {
            Name = root.TryGetProperty("name", out JsonElement name) && name.ValueKind == JsonValueKind.String ? name.GetString()! : "",
            GlobalDuration = root.TryGetProperty("globalDuration", out JsonElement duration) ? At("globalDuration", () => Number(duration)) : 0f,
        };

        float longestTrack = 0f;
        if (root.TryGetProperty("tracks", out JsonElement tracks) && tracks.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement trackJson in tracks.EnumerateArray())
            {
                (TrackKind kind, ElementType elementType, JsonElement data) = ReadTrackEnvelope(trackJson);
                (AnimationTrack track, float trackDuration) = elementType.Visit(new TrackReader(kind, data, animation.Tracks.Count));
                animation.Tracks.Add(track);
                longestTrack = Math.Max(longestTrack, trackDuration);
            }
        }
        if (animation.GlobalDuration == 0f)
            animation.GlobalDuration = longestTrack;
        return animation;
    }

    public static void Write(string path, Animation animation)
    {
        StagedFile.Write(path, staged =>
        {
            using FileStream file = File.Create(staged);
            Write(file, animation);
        });
    }

    public static void Write(Stream output, Animation animation, bool indented = true)
    {
        using var json = new Utf8JsonWriter(output, new JsonWriterOptions { Indented = indented, NewLine = "\n" });
        json.WriteStartObject();
        json.WriteString("name", animation.Name);
        if (!float.IsFinite(animation.GlobalDuration))
            throw new NotSupportedException($"globalDuration: {animation.GlobalDuration.ToString(CultureInfo.InvariantCulture)} cannot be written to AnimJ.");
        json.WriteNumber("globalDuration", animation.GlobalDuration);
        json.WriteStartArray("tracks");
        for (int index = 0; index < animation.Tracks.Count; index++)
            animation.Tracks[index].ElementType.Visit(new TrackWriter(json, animation.Tracks[index], index));
        json.WriteEndArray();
        json.WriteEndObject();
    }

    private static (TrackKind Kind, ElementType ElementType, JsonElement Data) ReadTrackEnvelope(JsonElement track)
    {
        using JsonElement.ObjectEnumerator properties = track.EnumerateObject();
        string[] expected = ["trackType", "valueType", "data"];
        var values = new JsonElement[expected.Length];
        for (int index = 0; index < expected.Length; index++)
        {
            if (!properties.MoveNext() || properties.Current.Name != expected[index])
                throw new InvalidDataException($"An AnimJ track must list trackType, valueType and data in that order; property {index + 1} is not '{expected[index]}'.");
            values[index] = properties.Current.Value;
        }
        if (properties.MoveNext())
            throw new InvalidDataException($"An AnimJ track ends after data; found '{properties.Current.Name}'.");

        // Enum.Parse in AnimationTrackConverter is case sensitive and also takes the numeric value.
        if (values[0].GetString()?.Contains(',') != false
            || !Enum.TryParse(values[0].GetString(), ignoreCase: false, out TrackKind kind) || !Enum.IsDefined(kind))
            throw new InvalidDataException($"'{values[0].GetString()}' is not a track type.");
        if (kind == TrackKind.Bezier)
            throw new NotSupportedException("AnimJ has no Bezier track data.");
        return (kind, ElementTypes.FromEngineName(values[1].GetString() ?? ""), values[2]);
    }

    private static float Number(JsonElement json) => ValueCodec<float>.Default.FromJson(json);

    // Names the track, keyframe and field in a refusal, which the value alone does not place.
    private static T At<T>(string where, Func<T> read)
    {
        try
        {
            return read();
        }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException or FormatException or ArgumentException)
        {
            throw new InvalidDataException($"{where}: {error.Message}", error);
        }
    }

    private sealed class TrackReader(TrackKind kind, JsonElement data, int trackIndex) : IElementVisitor<(AnimationTrack, float)>
    {
        public (AnimationTrack, float) Visit<T>()
        {
            ValueCodec<T> codec = ValueCodec<T>.Default;
            string node = data.TryGetProperty("node", out JsonElement nodeJson) ? nodeJson.GetString() ?? "" : "";
            string property = data.TryGetProperty("property", out JsonElement propertyJson) ? propertyJson.GetString() ?? "" : "";
            IEnumerable<JsonElement> keyframes = data.TryGetProperty("keyframes", out JsonElement list) ? list.EnumerateArray() : [];

            string here = $"track {trackIndex} ({node}.{property})";
            switch (kind)
            {
                case TrackKind.Raw:
                {
                    var raw = new RawTrack<T> { Node = node, Property = property, Interval = data.TryGetProperty("interval", out JsonElement interval) ? At($"{here}, interval", () => Number(interval)) : 0f };
                    raw.Frames.AddRange(keyframes.Select((frame, index) => At($"{here}, keyframe {index}, value", () => codec.FromJson(frame))));
                    // RawAnimationTrackData.AddTo reports its interval as the track's duration.
                    return (raw, raw.Interval);
                }
                case TrackKind.Discrete:
                {
                    var discrete = new DiscreteTrack<T> { Node = node, Property = property };
                    foreach ((int index, JsonElement keyframe) in keyframes.Index())
                    {
                        string at = $"{here}, keyframe {index}";
                        T value = ValueOf(keyframe, at, "value", codec);
                        At($"{at}, time", () => discrete.Insert(TimeOf(keyframe), value));
                    }
                    return (discrete, discrete.Duration);
                }
                default:
                {
                    var curve = new CurveTrack<T> { Node = node, Property = property };
                    foreach ((int index, JsonElement keyframe) in keyframes.Index())
                    {
                        string at = $"{here}, keyframe {index}";
                        T value = ValueOf(keyframe, at, "value", codec);
                        KeyframeInterpolation interpolation = At($"{at}, interpolation", () => InterpolationOf(keyframe));
                        T left = ValueOf(keyframe, at, "leftTangent", codec);
                        T right = ValueOf(keyframe, at, "rightTangent", codec);
                        At($"{at}, time", () => curve.Insert(TimeOf(keyframe), value, interpolation, left, right));
                    }
                    return (curve, curve.Duration);
                }
            }
        }

        private static float TimeOf(JsonElement keyframe) => keyframe.TryGetProperty("time", out JsonElement time) ? Number(time) : 0f;

        private static T ValueOf<T>(JsonElement keyframe, string at, string name, ValueCodec<T> codec)
            => keyframe.TryGetProperty(name, out JsonElement value) && value.ValueKind != JsonValueKind.Null
                ? At($"{at}, {name}", () => codec.FromJson(value))
                : default!;

        // Reads interpolation as JsonStringEnumConverter does, and a keyframe without one holds.
        private static KeyframeInterpolation InterpolationOf(JsonElement keyframe)
        {
            if (!keyframe.TryGetProperty("interpolation", out JsonElement interpolation))
                return KeyframeInterpolation.Hold;
            if (interpolation.ValueKind == JsonValueKind.Number)
                return (KeyframeInterpolation)ValueCodec<byte>.Default.FromJson(interpolation);
            // Enum.TryParse would also combine a comma separated list of names.
            return interpolation.GetString()?.Contains(',') == false && Enum.TryParse(interpolation.GetString(), ignoreCase: true, out KeyframeInterpolation parsed)
                ? parsed
                : throw new InvalidDataException($"'{interpolation.GetString()}' is not a keyframe interpolation.");
        }
    }

    private sealed class TrackWriter(Utf8JsonWriter json, AnimationTrack track, int trackIndex) : IElementVisitor<bool>
    {
        public bool Visit<T>()
        {
            ValueCodec<T> codec = ValueCodec<T>.Default;
            if (!codec.HasJsonForm)
                throw new NotSupportedException($"Track {track.Node}.{track.Property} holds {track.ElementType.EngineName()}, which AnimJ cannot carry.");
            json.WriteStartObject();
            json.WriteString("trackType", track.Kind.ToString());
            json.WriteString("valueType", track.ElementType.EngineName());
            json.WriteStartObject("data");
            json.WriteString("node", track.Node);
            json.WriteString("property", track.Property);
            string here = $"track {trackIndex} ({track.Node}.{track.Property})";
            switch (track)
            {
                case RawTrack<T> raw:
                    Put($"{here}, interval", "interval", raw.Interval);
                    json.WriteStartArray("keyframes");
                    for (int index = 0; index < raw.Frames.Count; index++)
                        Put($"{here}, keyframe {index}, value", codec, raw.Frames[index]);
                    json.WriteEndArray();
                    break;
                case DiscreteTrack<T> discrete:
                    json.WriteStartArray("keyframes");
                    for (int index = 0; index < discrete.Keyframes.Count; index++)
                    {
                        Keyframe<T> keyframe = discrete.Keyframes[index];
                        json.WriteStartObject();
                        Put($"{here}, keyframe {index}, time", "time", keyframe.Time);
                        json.WritePropertyName("value");
                        Put($"{here}, keyframe {index}, value", codec, keyframe.Value);
                        json.WriteEndObject();
                    }
                    json.WriteEndArray();
                    break;
                case CurveTrack<T> curve:
                    json.WriteStartArray("keyframes");
                    for (int index = 0; index < curve.Keyframes.Count; index++)
                    {
                        json.WriteStartObject();
                        Put($"{here}, keyframe {index}, time", "time", curve.Keyframes[index].Time);
                        json.WritePropertyName("value");
                        Put($"{here}, keyframe {index}, value", codec, curve.Keyframes[index].Value);
                        json.WriteString("interpolation", curve.InterpolationAt(index).ToString());
                        if (curve.Tangents is not null)
                        {
                            json.WritePropertyName("leftTangent");
                            Put($"{here}, keyframe {index}, leftTangent", codec, curve.Tangents[index].Left);
                            json.WritePropertyName("rightTangent");
                            Put($"{here}, keyframe {index}, rightTangent", codec, curve.Tangents[index].Right);
                        }
                        json.WriteEndObject();
                    }
                    json.WriteEndArray();
                    break;
            }
            json.WriteEndObject();
            json.WriteEndObject();
            return true;
        }

        private void Put(string where, string name, float value)
        {
            json.WritePropertyName(name);
            Put(where, ValueCodec<float>.Default, value);
        }

        private void Put<TValue>(string where, ValueCodec<TValue> codec, TValue value)
        {
            try
            {
                codec.ToJson(json, value);
            }
            catch (NotSupportedException error)
            {
                throw new NotSupportedException($"{where}: {error.Message}", error);
            }
        }
    }
}
