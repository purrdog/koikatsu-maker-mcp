using System.IO.Hashing;
using System.Text;
using System.Text.Json.Serialization;
using AssetsTools.NET;
using AssetsTools.NET.Extra;

namespace KoikatsuModPacker;

internal sealed record ShapeChannel(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("frames")] ShapeFrame[] Frames);

internal sealed record ShapeFrame(
    [property: JsonPropertyName("weight")] float Weight,
    [property: JsonPropertyName("indices")] int[] Indices,
    [property: JsonPropertyName("positions")] float[] Positions,
    [property: JsonPropertyName("normals")] float[]? Normals = null,
    [property: JsonPropertyName("tangents")] float[]? Tangents = null);

internal static class BlendShapes
{
    public static ShapeChannel[] Read(AssetTypeValueField data)
    {
        var vertices = data["vertices.Array"].Children;
        var frames = data["shapes.Array"].Children;
        var weights = data["fullWeights.Array"].Children;
        ShapeFrame ReadFrame(int index)
        {
            var frame = frames[index];
            var changes = vertices.GetRange(frame["firstVertex"].AsInt, frame["vertexCount"].AsInt);
            float[] Deltas(string key)
            {
                var values = new float[changes.Count * 3];
                for (int i = 0; i < changes.Count; i++)
                {
                    var v = changes[i][key];
                    values[3 * i] = v["x"].AsFloat;
                    values[3 * i + 1] = v["y"].AsFloat;
                    values[3 * i + 2] = v["z"].AsFloat;
                }
                return values;
            }
            return new ShapeFrame(weights[index].AsFloat, changes.Select(v => v["index"].AsInt).ToArray(),
                Deltas("vertex"), frame["hasNormals"].AsBool ? Deltas("normal") : null,
                frame["hasTangents"].AsBool ? Deltas("tangent") : null);
        }
        return data["channels.Array"].Children.Select(c => new ShapeChannel(c["name"].AsString,
            Enumerable.Range(c["frameIndex"].AsInt, c["frameCount"].AsInt).Select(ReadFrame).ToArray())).ToArray();
    }

    private static AssetTypeValueField Append(AssetTypeValueField array)
    {
        var item = ValueBuilder.DefaultValueFieldFromTemplate(array.TemplateField.Children[1]);
        array.Children.Add(item);
        return item;
    }

    public static void Write(AssetTypeValueField data, ShapeChannel[] channels, int vertexCount)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var entries = data["channels.Array"];
        var frames = data["shapes.Array"];
        var weights = data["fullWeights.Array"];
        var vertices = data["vertices.Array"];
        foreach (var array in new[] { entries, frames, weights, vertices }) array.Children.Clear();
        foreach (var channel in channels)
        {
            if (string.IsNullOrWhiteSpace(channel.Name) || !names.Add(channel.Name) || channel.Frames is not { Length: > 0 })
                throw new InvalidDataException($"Invalid or duplicate blendshape '{channel.Name}'.");
            var entry = Append(entries);
            entry["name"].AsString = channel.Name;
            entry["nameHash"].AsUInt = Crc32.HashToUInt32(Encoding.UTF8.GetBytes(channel.Name));
            entry["frameIndex"].AsInt = frames.Children.Count;
            entry["frameCount"].AsInt = channel.Frames.Length;
            float previous = float.NegativeInfinity;
            foreach (var f in channel.Frames)
            {
                if (!float.IsFinite(f.Weight) || f.Weight <= previous || f.Indices == null || f.Positions == null ||
                    f.Positions.Length != checked(3 * f.Indices.Length) ||
                    (f.Normals != null && f.Normals.Length != f.Positions.Length) ||
                    (f.Tangents != null && f.Tangents.Length != f.Positions.Length))
                    throw new InvalidDataException($"Invalid frame weight or delta lengths in '{channel.Name}'.");
                previous = f.Weight;
                Append(weights).AsFloat = f.Weight;
                var frame = Append(frames);
                frame["firstVertex"].AsUInt = (uint)vertices.Children.Count;
                frame["vertexCount"].AsUInt = (uint)f.Indices.Length;
                frame["hasNormals"].AsBool = f.Normals != null;
                frame["hasTangents"].AsBool = f.Tangents != null;
                for (int i = 0; i < f.Indices.Length; i++)
                {
                    int index = f.Indices[i];
                    if ((uint)index >= vertexCount || (i > 0 && index <= f.Indices[i - 1]))
                        throw new InvalidDataException($"Invalid or unsorted vertex {index} in '{channel.Name}'.");
                    var vertex = Append(vertices);
                    vertex["index"].AsUInt = (uint)index;
                    void Set(string key, float[]? values)
                    {
                        if (values == null) return;
                        var v = vertex[key];
                        v["x"].AsFloat = values[3 * i];
                        v["y"].AsFloat = values[3 * i + 1];
                        v["z"].AsFloat = values[3 * i + 2];
                    }
                    Set("vertex", f.Positions);
                    Set("normal", f.Normals);
                    Set("tangent", f.Tangents);
                }
            }
        }
    }

    // Unity stores default weights on each renderer, indexed by the mesh channel order.
    public static void SyncWeights(AssetsManager mgr, AssetsFileInstance afi,
        Dictionary<long, (string[] Old, string[] New)> changes, Dictionary<long, AssetTypeValueField> renderers)
    {
        foreach (var info in afi.file.GetAssetsOfType(AssetClassID.SkinnedMeshRenderer))
        {
            var smr = renderers.GetValueOrDefault(info.PathId) ?? mgr.GetBaseField(afi, info);
            if (smr["m_Mesh.m_FileID"].AsInt != 0 || !changes.TryGetValue(smr["m_Mesh.m_PathID"].AsLong, out var names)) continue;
            var weights = smr["m_BlendShapeWeights.Array"];
            var defaults = names.Old.Zip(weights.Children).ToDictionary(p => p.First, p => p.Second.AsFloat);
            weights.Children.Clear();
            foreach (string name in names.New) Append(weights).AsFloat = defaults.GetValueOrDefault(name);
            renderers[info.PathId] = smr;
        }
    }
}
