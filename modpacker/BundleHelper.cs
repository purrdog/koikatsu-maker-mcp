using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AssetsTools.NET;
using AssetsTools.NET.Extra;
using AssetsTools.NET.Texture;

namespace KoikatsuModPacker;

internal sealed class ExchangeMesh
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("positions")] public float[] Positions { get; set; } = [];
    [JsonPropertyName("normals")] public float[]? Normals { get; set; }
    [JsonPropertyName("uv0")] public float[]? Uv0 { get; set; }
    [JsonPropertyName("tangents")] public float[]? Tangents { get; set; }
    [JsonPropertyName("submeshes")] public List<int[]> SubMeshes { get; set; } = [];
    [JsonPropertyName("bone_names")] public List<string>? BoneNames { get; set; }
    [JsonPropertyName("bind_poses")] public float[]? BindPoses { get; set; }
    [JsonPropertyName("bone_indices")] public int[]? BoneIndices { get; set; }
    [JsonPropertyName("bone_weights")] public float[]? BoneWeights { get; set; }
    [JsonPropertyName("blendshapes")] public ShapeChannel[]? Shapes { get; set; }
    [JsonPropertyName("blendshape_count")] public int BlendShapeCount { get; set; }
}

internal static class BundleHelper
{
    public static (AssetsManager mgr, BundleFileInstance bundle, AssetsFileInstance afi, int afIndex) OpenBundle(
        string path, string? entryInZip = null)
    {
        var mgr = new AssetsManager { UseQuickLookup = true };
        BundleFileInstance bundle;
        if (path.EndsWith(".zipmod", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            using ZipArchive zip = ZipFile.OpenRead(path);
            ZipArchiveEntry? entry = string.IsNullOrEmpty(entryInZip)
                ? zip.Entries.FirstOrDefault(e => e.FullName.EndsWith(".unity3d", StringComparison.OrdinalIgnoreCase) && !e.FullName.Contains("/thumb/", StringComparison.OrdinalIgnoreCase))
                : zip.Entries.FirstOrDefault(e => e.FullName.Replace('\\', '/').Equals(entryInZip.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase));
            if (entry == null) throw new FileNotFoundException($"Bundle entry '{entryInZip ?? "*.unity3d"}' not found in {path}");
            var ms = new MemoryStream();
            using (Stream es = entry.Open()) es.CopyTo(ms);
            ms.Position = 0;
            bundle = mgr.LoadBundleFile(ms, entry.FullName, true);
        }
        else
        {
            bundle = mgr.LoadBundleFile(path, true);
        }

        int index = -1;
        for (int i = 0; i < bundle.file.BlockAndDirInfo.DirectoryInfos.Count; i++)
        {
            if (bundle.file.IsAssetsFile(i)) { index = i; break; }
        }
        if (index < 0) throw new InvalidDataException("No serialized AssetsFile inside bundle.");
        AssetsFileInstance afi = mgr.LoadAssetsFileFromBundle(bundle, index, false);
        return (mgr, bundle, afi, index);
    }

    public static void Inspect(string path, string? entryInZip)
    {
        var (mgr, bundle, afi, idx) = OpenBundle(path, entryInZip);
        try
        {
            Console.WriteLine($"Bundle: {path} (entry={entryInZip ?? "<first>"}, cab={bundle.file.GetFileName(idx)})");
            foreach (AssetFileInfo abInfo in afi.file.GetAssetsOfType(AssetClassID.AssetBundle))
            {
                AssetTypeValueField ab = mgr.GetBaseField(afi, abInfo);
                Console.WriteLine($"  AssetBundle '{ab["m_Name"].AsString}':");
                foreach (AssetTypeValueField c in ab["m_Container.Array"])
                {
                    long pid = c["second.asset.m_PathID"].AsLong;
                    AssetFileInfo? t = afi.file.GetAssetInfo(pid);
                    Console.WriteLine($"    container '{c["first"].AsString}' -> PathID={pid} ({(t == null ? "ext" : ((AssetClassID)t.TypeId).ToString())})");
                }
            }

            foreach (AssetFileInfo mInfo in afi.file.GetAssetsOfType(AssetClassID.Mesh))
            {
                AssetTypeValueField m = mgr.GetBaseField(afi, mInfo);
                int vCount = m["m_VertexData"]["m_VertexCount"].AsInt;
                int subCount = m["m_SubMeshes.Array"].Children.Count;
                int skinCount = m["m_Skin.Array"].Children.Count;
                int bindCount = m["m_BindPose.Array"].Children.Count;
                int shapeCount = m["m_Shapes"]["channels.Array"].Children.Count;
                int comp = m["m_MeshCompression"].AsInt;
                Console.WriteLine($"  Mesh PathID={mInfo.PathId} '{m["m_Name"].AsString}': verts={vCount}, submeshes={subCount}, skin={skinCount}, binds={bindCount}, shapes={shapeCount}, comp={comp}");
            }

            foreach (AssetFileInfo smrInfo in afi.file.GetAssetsOfType(AssetClassID.SkinnedMeshRenderer))
            {
                AssetTypeValueField smr = mgr.GetBaseField(afi, smrInfo);
                long meshPid = smr["m_Mesh"]["m_PathID"].AsLong;
                int boneCount = smr["m_Bones.Array"].Children.Count;
                Console.WriteLine($"  SkinnedMeshRenderer PathID={smrInfo.PathId}: meshPathID={meshPid}, bones={boneCount}");
            }

            foreach (var info in afi.file.GetAssetsOfType(AssetClassID.Transform))
            {
                var tf = mgr.GetBaseField(afi, info);
                var go = afi.file.GetAssetInfo(tf["m_GameObject.m_PathID"].AsLong);
                string name = go == null ? "?" : mgr.GetBaseField(afi, go)["m_Name"].AsString;
                static string Vec(AssetTypeValueField v) => $"({v["x"].AsFloat}, {v["y"].AsFloat}, {v["z"].AsFloat})";
                Console.WriteLine($"  Transform PathID={info.PathId} '{name}': parent={tf["m_Father.m_PathID"].AsLong}, position={Vec(tf["m_LocalPosition"])}, scale={Vec(tf["m_LocalScale"])}");
            }

            foreach (AssetFileInfo mfInfo in afi.file.GetAssetsOfType(AssetClassID.MeshFilter))
            {
                AssetTypeValueField mf = mgr.GetBaseField(afi, mfInfo);
                Console.WriteLine($"  MeshFilter PathID={mfInfo.PathId}: meshPathID={mf["m_Mesh"]["m_PathID"].AsLong}");
            }

            foreach (AssetFileInfo matInfo in afi.file.GetAssetsOfType(AssetClassID.Material))
            {
                AssetTypeValueField mat = mgr.GetBaseField(afi, matInfo);
                var texs = new List<string>();
                foreach (AssetTypeValueField te in mat["m_SavedProperties"]["m_TexEnvs.Array"])
                {
                    long tpid = te["second"]["m_Texture"]["m_PathID"].AsLong;
                    if (tpid != 0) texs.Add($"{te["first"].AsString}={tpid}");
                }
                Console.WriteLine($"  Material PathID={matInfo.PathId} '{mat["m_Name"].AsString}': texs=[{string.Join(", ", texs)}]");
            }

            foreach (AssetFileInfo texInfo in afi.file.GetAssetsOfType(AssetClassID.Texture2D))
            {
                AssetTypeValueField tex = mgr.GetBaseField(afi, texInfo);
                Console.WriteLine($"  Texture2D PathID={texInfo.PathId} '{tex["m_Name"].AsString}': {tex["m_Width"].AsInt}x{tex["m_Height"].AsInt} fmt={tex["m_TextureFormat"].AsInt} mips={tex["m_MipCount"].AsInt}");
            }
        }
        finally
        {
            mgr.UnloadAll();
        }
    }

    public static ExchangeMesh ExtractMesh(string path, string? entryInZip, string? meshFilter)
    {
        var (mgr, _, afi, _) = OpenBundle(path, entryInZip);
        try
        {
            AssetFileInfo? mInfo = null;
            foreach (AssetFileInfo info in afi.file.GetAssetsOfType(AssetClassID.Mesh))
            {
                AssetTypeValueField mf = mgr.GetBaseField(afi, info);
                string n = mf["m_Name"].AsString;
                if (string.IsNullOrEmpty(meshFilter) || n.Equals(meshFilter, StringComparison.OrdinalIgnoreCase) || info.PathId.ToString() == meshFilter)
                {
                    mInfo = info;
                    break;
                }
            }
            if (mInfo == null) throw new InvalidOperationException($"Mesh '{meshFilter ?? "<first>"}' not found.");

            AssetTypeValueField m = mgr.GetBaseField(afi, mInfo);
            if (m["m_MeshCompression"].AsInt != 0) throw new NotSupportedException("Compressed mesh not supported.");

            AssetTypeValueField vd = m["m_VertexData"];
            int vCount = vd["m_VertexCount"].AsInt;
            var channels = vd["m_Channels.Array"].Children
                .Select(c => (Stream: c["stream"].AsInt, Offset: c["offset"].AsInt, Format: c["format"].AsInt, Dim: c["dimension"].AsInt & 0xF))
                .ToArray();
            byte[] data = vd["m_DataSize"].AsByteArray;

            int streamCount = channels.Max(c => c.Stream) + 1;
            int[] strides = new int[streamCount];
            foreach (var c in channels) strides[c.Stream] += c.Dim * SizeOf(c.Format);
            int[] starts = new int[streamCount];
            for (int s = 1; s < streamCount; s++) starts[s] = (starts[s - 1] + strides[s - 1] * vCount + 15) & ~15;

            float[]? ReadChan(int idx, int comps)
            {
                if (idx >= channels.Length || channels[idx].Dim == 0) return null;
                var c = channels[idx];
                var arr = new float[vCount * comps];
                for (int v = 0; v < vCount; v++)
                for (int k = 0; k < Math.Min(comps, c.Dim); k++)
                {
                    int at = starts[c.Stream] + v * strides[c.Stream] + c.Offset + k * SizeOf(c.Format);
                    arr[v * comps + k] = c.Format switch
                    {
                        0 => BitConverter.ToSingle(data, at),
                        1 => (float)BitConverter.ToHalf(data, at),
                        _ => throw new NotSupportedException("Unsupported vertex format " + c.Format),
                    };
                }
                return arr;
            }

            byte[] idxBytes = ReadByteArray(m["m_IndexBuffer.Array"]);
            var subMeshes = new List<int[]>();
            foreach (AssetTypeValueField sub in m["m_SubMeshes.Array"])
            {
                int first = sub["firstByte"].AsInt;
                int count = sub["indexCount"].AsInt;
                var tris = new int[count];
                for (int i = 0; i < count; i++) tris[i] = BitConverter.ToUInt16(idxBytes, first + i * 2);
                subMeshes.Add(tris);
            }

            float[]? weights = null;
            int[]? bIndices = null;
            var skinArr = m["m_Skin.Array"].Children;
            if (skinArr.Count == vCount)
            {
                weights = new float[vCount * 4];
                bIndices = new int[vCount * 4];
                for (int v = 0; v < vCount; v++)
                for (int k = 0; k < 4; k++)
                {
                    weights[v * 4 + k] = skinArr[v][$"weight[{k}]"].AsFloat;
                    bIndices[v * 4 + k] = skinArr[v][$"boneIndex[{k}]"].AsInt;
                }
            }

            var boneNames = BoneNames(mgr, afi, mInfo.PathId).FirstOrDefault();

            float[] bindPoses = m["m_BindPose.Array"].Children
                .SelectMany(b => Enumerable.Range(0, 16).Select(i => b[$"e{i / 4}{i % 4}"].AsFloat)).ToArray();

            return new ExchangeMesh
            {
                Name = m["m_Name"].AsString,
                Positions = ReadChan(0, 3) ?? throw new InvalidDataException("Mesh has no positions."),
                Normals = ReadChan(1, 3),
                Uv0 = ReadChan(3, 2),
                Tangents = ReadChan(7, 4),
                SubMeshes = subMeshes,
                BoneNames = boneNames,
                BindPoses = bindPoses.Length > 0 ? bindPoses : null,
                BoneIndices = bIndices,
                BoneWeights = weights,
                Shapes = BlendShapes.Read(m["m_Shapes"]),
                BlendShapeCount = m["m_Shapes"]["channels.Array"].Children.Count,
            };
        }
        finally
        {
            mgr.UnloadAll();
        }
    }

    public static IEnumerable<List<string>> BoneNames(AssetsManager mgr, AssetsFileInstance afi, long meshId)
    {
        foreach (var info in afi.file.GetAssetsOfType(AssetClassID.SkinnedMeshRenderer))
        {
            var smr = mgr.GetBaseField(afi, info);
            if (smr["m_Mesh.m_FileID"].AsInt != 0 || smr["m_Mesh.m_PathID"].AsLong != meshId) continue;
            var names = new List<string>();
            foreach (var bone in smr["m_Bones.Array"].Children)
            {
                var tf = bone["m_FileID"].AsInt == 0 ? afi.file.GetAssetInfo(bone["m_PathID"].AsLong) : null;
                var go = tf == null ? null : afi.file.GetAssetInfo(mgr.GetBaseField(afi, tf)["m_GameObject.m_PathID"].AsLong);
                names.Add(go == null ? "" : mgr.GetBaseField(afi, go)["m_Name"].AsString);
            }
            yield return names;
        }
    }

    public static void PatchMesh(AssetTypeValueField m, ExchangeMesh src, string mode)
    {
        if (m["m_MeshCompression"].AsInt != 0) throw new NotSupportedException("Cannot patch compressed mesh.");

        if (mode == "reshape")
        {
            PatchMeshReshape(m, src);
            if (src.Shapes != null) BlendShapes.Write(m["m_Shapes"], src.Shapes, src.Positions.Length / 3);
            return;
        }

        int vCount = src.Positions.Length / 3;
        if (vCount <= 0 || vCount > 65535) throw new ArgumentException($"Vertex count {vCount} out of uint16 Unity 5.6 range (1..65535).");
        if (src.SubMeshes.Count == 0) throw new ArgumentException("At least one submesh is required.");

        bool hasNormals = src.Normals != null && src.Normals.Length == vCount * 3;
        bool hasUv0 = src.Uv0 != null && src.Uv0.Length == vCount * 2;
        bool hasTangents = src.Tangents != null && src.Tangents.Length == vCount * 4;

        // Build single interleaved stream 0: pos(12) + normal(12) + uv0(8) [+ tangent(16)]
        int offset = 0;
        int posOff = offset; offset += 12;
        int nrmOff = hasNormals ? offset : 0; if (hasNormals) offset += 12;
        int uv0Off = hasUv0 ? offset : 0; if (hasUv0) offset += 8;
        int tanOff = hasTangents ? offset : 0; if (hasTangents) offset += 16;
        int stride = offset;

        byte[] vbuf = new byte[vCount * stride];
        for (int v = 0; v < vCount; v++)
        {
            int b = v * stride;
            WriteF3(vbuf, b + posOff, src.Positions, v * 3);
            if (hasNormals) WriteF3(vbuf, b + nrmOff, src.Normals!, v * 3);
            if (hasUv0) WriteF2(vbuf, b + uv0Off, src.Uv0!, v * 2);
            if (hasTangents) WriteF4(vbuf, b + tanOff, src.Tangents!, v * 4);
        }

        AssetTypeValueField vd = m["m_VertexData"];
        uint chanMask = 1u | (hasNormals ? 2u : 0u) | (hasUv0 ? 8u : 0u) | (hasTangents ? 128u : 0u);
        vd["m_CurrentChannels"].AsUInt = chanMask;
        vd["m_VertexCount"].AsUInt = (uint)vCount;

        var chans = vd["m_Channels.Array"].Children;
        void SetChan(int idx, int stream, int off, int fmt, int dim)
        {
            if (idx >= chans.Count) return;
            chans[idx]["stream"].AsByte = (byte)stream;
            chans[idx]["offset"].AsByte = (byte)off;
            chans[idx]["format"].AsByte = (byte)fmt;
            chans[idx]["dimension"].AsByte = (byte)dim;
        }
        for (int i = 0; i < chans.Count; i++) SetChan(i, 0, 0, 0, 0);
        SetChan(0, 0, posOff, 0, 3);
        if (hasNormals) SetChan(1, 0, nrmOff, 0, 3);
        if (hasUv0) SetChan(3, 0, uv0Off, 0, 2);
        if (hasTangents) SetChan(7, 0, tanOff, 0, 4);
        vd["m_DataSize"].AsByteArray = vbuf;

        // Index buffer (uint16) & SubMeshes
        int totalIndices = src.SubMeshes.Sum(sm => sm.Length);
        byte[] idxBuf = new byte[totalIndices * 2];
        var (minX, minY, minZ, maxX, maxY, maxZ) = ComputeBounds(src.Positions);
        float cx = (minX + maxX) * 0.5f, cy = (minY + maxY) * 0.5f, cz = (minZ + maxZ) * 0.5f;
        float ex = (maxX - minX) * 0.5f, ey = (maxY - minY) * 0.5f, ez = (maxZ - minZ) * 0.5f;

        AssetTypeValueField subArr = m["m_SubMeshes.Array"];
        AssetTypeValueField subProto = subArr.Children[0];
        subArr.Children.Clear();
        int cursor = 0;
        for (int sIdx = 0; sIdx < src.SubMeshes.Count; sIdx++)
        {
            int[] tris = src.SubMeshes[sIdx];
            if (tris.Length == 0 || tris.Length % 3 != 0 || tris.Any(i => i < 0 || i >= vCount))
                throw new InvalidDataException($"Invalid triangle list in submesh {sIdx}.");
            int firstByte = cursor * 2;
            for (int i = 0; i < tris.Length; i++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(idxBuf.AsSpan((cursor + i) * 2), checked((ushort)tris[i]));
            }
            cursor += tris.Length;
            AssetTypeValueField sub = ValueBuilder.DefaultValueFieldFromTemplate(subProto.TemplateField);
            sub["firstByte"].AsUInt = (uint)firstByte;
            sub["indexCount"].AsUInt = (uint)tris.Length;
            sub["topology"].AsInt = 0;
            sub["firstVertex"].AsUInt = 0;
            sub["vertexCount"].AsUInt = (uint)vCount;
            SetAabb(sub["localAABB"], cx, cy, cz, ex, ey, ez);
            subArr.Children.Add(sub);
        }

        WriteByteArray(m["m_IndexBuffer.Array"], idxBuf);
        SetAabb(m["m_LocalAABB"], cx, cy, cz, ex, ey, ez);

        // Never reuse old vertex indices on replacement topology.
        BlendShapes.Write(m["m_Shapes"], src.Shapes ?? [], vCount);

        // Skin weights: Stage 1 rigid vs Stage 3 skinned
        AssetTypeValueField skinField = m["m_Skin.Array"];
        int templateBindCount = m["m_BindPose.Array"].Children.Count;
        if (mode == "replace-skinned")
        {
            if (src.BoneIndices == null || src.BoneWeights == null ||
                src.BoneIndices.Length != vCount * 4 || src.BoneWeights.Length != vCount * 4)
            {
                throw new ArgumentException("replace-skinned requires bone_indices and bone_weights of length 4*vertexCount.");
            }
            AssetTypeTemplateField elemTpl = skinField.TemplateField.Children[1];
            skinField.Children.Clear();
            for (int v = 0; v < vCount; v++)
            {
                AssetTypeValueField bw = ValueBuilder.DefaultValueFieldFromTemplate(elemTpl);
                float wsum = 0f;
                for (int k = 0; k < 4; k++) wsum += Math.Max(0f, src.BoneWeights[v * 4 + k]);
                for (int k = 0; k < 4; k++)
                {
                    float w = wsum > 1e-6f ? Math.Max(0f, src.BoneWeights[v * 4 + k]) / wsum : (k == 0 ? 1f : 0f);
                    int bi = w == 0 ? 0 : src.BoneIndices[v * 4 + k];
                    if (bi < 0 || bi >= templateBindCount)
                        throw new InvalidDataException($"Vertex {v}: bone index {bi} outside {templateBindCount} bind poses.");
                    bw[$"weight[{k}]"].AsFloat = w;
                    bw[$"boneIndex[{k}]"].AsInt = bi;
                }
                skinField.Children.Add(bw);
            }
        }
        else if (templateBindCount > 0)
        {
            // Template uses SkinnedMeshRenderer (very common in Koikatu accessories bound to 1 root bone!):
            // bind all new vertices 100% to bone 0 so it moves with the accessory root!
            AssetTypeTemplateField elemTpl = skinField.TemplateField.Children[1];
            skinField.Children.Clear();
            for (int v = 0; v < vCount; v++)
            {
                AssetTypeValueField bw = ValueBuilder.DefaultValueFieldFromTemplate(elemTpl);
                bw["weight[0]"].AsFloat = 1f;
                bw["weight[1]"].AsFloat = 0f;
                bw["weight[2]"].AsFloat = 0f;
                bw["weight[3]"].AsFloat = 0f;
                bw["boneIndex[0]"].AsInt = 0;
                bw["boneIndex[1]"].AsInt = 0;
                bw["boneIndex[2]"].AsInt = 0;
                bw["boneIndex[3]"].AsInt = 0;
                skinField.Children.Add(bw);
            }
        }
        else
        {
            skinField.Children.Clear();
        }
    }

    private static void PatchMeshReshape(AssetTypeValueField m, ExchangeMesh src)
    {
        AssetTypeValueField vd = m["m_VertexData"];
        int vCount = vd["m_VertexCount"].AsInt;
        if (src.Positions.Length != vCount * 3)
            throw new ArgumentException($"Reshape vertex count mismatch: template={vCount}, input={src.Positions.Length / 3}.");

        var channels = vd["m_Channels.Array"].Children
            .Select(c => (Stream: c["stream"].AsInt, Offset: c["offset"].AsInt, Format: c["format"].AsInt, Dim: c["dimension"].AsInt & 0xF))
            .ToArray();
        byte[] data = (byte[])vd["m_DataSize"].AsByteArray.Clone();
        int streamCount = channels.Max(c => c.Stream) + 1;
        int[] strides = new int[streamCount];
        foreach (var c in channels) strides[c.Stream] += c.Dim * SizeOf(c.Format);
        int[] starts = new int[streamCount];
        for (int s = 1; s < streamCount; s++) starts[s] = (starts[s - 1] + strides[s - 1] * vCount + 15) & ~15;

        void WriteChan(int idx, float[] vals, int comps)
        {
            if (idx >= channels.Length || channels[idx].Dim == 0) return;
            var c = channels[idx];
            for (int v = 0; v < vCount; v++)
            for (int k = 0; k < Math.Min(comps, c.Dim); k++)
            {
                int at = starts[c.Stream] + v * strides[c.Stream] + c.Offset + k * SizeOf(c.Format);
                float f = vals[v * comps + k];
                if (c.Format == 0) BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(at), f);
                else if (c.Format == 1) BinaryPrimitives.WriteHalfLittleEndian(data.AsSpan(at), (Half)f);
                else throw new NotSupportedException("Unsupported vertex format " + c.Format);
            }
        }

        WriteChan(0, src.Positions, 3);
        if (src.Normals != null && src.Normals.Length == vCount * 3) WriteChan(1, src.Normals, 3);
        vd["m_DataSize"].AsByteArray = data;

        var (minX, minY, minZ, maxX, maxY, maxZ) = ComputeBounds(src.Positions);
        float cx = (minX + maxX) * 0.5f, cy = (minY + maxY) * 0.5f, cz = (minZ + maxZ) * 0.5f;
        float ex = (maxX - minX) * 0.5f, ey = (maxY - minY) * 0.5f, ez = (maxZ - minZ) * 0.5f;
        SetAabb(m["m_LocalAABB"], cx, cy, cz, ex, ey, ez);
        foreach (AssetTypeValueField sub in m["m_SubMeshes.Array"])
            SetAabb(sub["localAABB"], cx, cy, cz, ex, ey, ez);
    }

    public static void PatchTextureRgba32(AssetTypeValueField tex, byte[] rgbaBottomUp, int width, int height)
    {
        tex["m_Width"].AsInt = width;
        tex["m_Height"].AsInt = height;
        tex["m_CompleteImageSize"].AsInt = rgbaBottomUp.Length;
        tex["m_TextureFormat"].AsInt = (int)TextureFormat.RGBA32; // 4
        tex["m_MipCount"].AsInt = 1;
        tex["m_IsReadable"].AsBool = true;
        tex["m_ImageCount"].AsInt = 1;
        tex["m_TextureDimension"].AsInt = 2;
        tex["image data"].AsByteArray = rgbaBottomUp;
        if (!tex["m_StreamData"].IsDummy)
        {
            tex["m_StreamData"]["offset"].AsUInt = 0;
            tex["m_StreamData"]["size"].AsUInt = 0;
            tex["m_StreamData"]["path"].AsString = "";
        }
    }

    public static byte[] SaveModifiedBundle(BundleFileInstance bundle, AssetsFileInstance afi, int afIndex, string newCabName)
    {
        byte[] afBytes;
        using (var afMs = new MemoryStream())
        using (var afWriter = new AssetsFileWriter(afMs))
        {
            afi.file.Write(afWriter);
            afBytes = afMs.ToArray();
        }

        var dirInfo = bundle.file.BlockAndDirInfo.DirectoryInfos[afIndex];
        dirInfo.Name = newCabName;
        dirInfo.SetNewData(afBytes);

        // Write uncompressed first, then pack LZ4 so Koikatu loads fast & cleanly
        byte[] rawBundle;
        using (var rawMs = new MemoryStream())
        using (var rawWriter = new AssetsFileWriter(rawMs))
        {
            bundle.file.Write(rawWriter);
            rawBundle = rawMs.ToArray();
        }

        using var readMs = new MemoryStream(rawBundle);
        using var reader = new AssetsFileReader(readMs);
        var packed = new AssetBundleFile();
        packed.Read(reader);
        using var outMs = new MemoryStream();
        using var outWriter = new AssetsFileWriter(outMs);
        packed.Pack(outWriter, AssetBundleCompressionType.LZ4);
        return outMs.ToArray();
    }

    public static AssetFileInfo ResolveAsset(AssetsManager mgr, AssetsFileInstance afi, AssetClassID type, string? target)
    {
        var matches = afi.file.GetAssetsOfType(type);
        if (string.IsNullOrEmpty(target)) return matches.First();
        var found = matches.Where(i => i.PathId.ToString() == target ||
            mgr.GetBaseField(afi, i)["m_Name"].AsString.Equals(target, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
        if (found.Count != 1) throw new InvalidDataException($"Missing or ambiguous {type} '{target}'; specify a unique PathID.");
        return found[0];
    }

    public static void AssignMaterials(AssetsManager mgr, AssetsFileInstance afi, Dictionary<long, string[]> slots,
        Dictionary<long, AssetTypeValueField> renderers)
    {
        var assigned = new HashSet<long>();
        var filters = new Dictionary<long, long>();
        foreach (var info in afi.file.GetAssetsOfType(AssetClassID.MeshFilter))
        {
            var filter = mgr.GetBaseField(afi, info);
            if (filter["m_Mesh.m_FileID"].AsInt == 0)
                filters.Add(filter["m_GameObject.m_PathID"].AsLong, filter["m_Mesh.m_PathID"].AsLong);
        }
        foreach (var type in new[] { AssetClassID.MeshRenderer, AssetClassID.SkinnedMeshRenderer })
        foreach (var info in afi.file.GetAssetsOfType(type))
        {
            var renderer = mgr.GetBaseField(afi, info);
            long meshId;
            if (type == AssetClassID.MeshRenderer)
            {
                if (!filters.TryGetValue(renderer["m_GameObject.m_PathID"].AsLong, out meshId)) continue;
            }
            else
            {
                if (renderer["m_Mesh.m_FileID"].AsInt != 0) continue;
                meshId = renderer["m_Mesh.m_PathID"].AsLong;
            }
            if (!slots.TryGetValue(meshId, out var targets)) continue;
            var materials = renderer["m_Materials.Array"];
            materials.Children.Clear();
            foreach (string target in targets)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(target);
                var material = ResolveAsset(mgr, afi, AssetClassID.Material, target);
                var ptr = ValueBuilder.DefaultValueFieldFromTemplate(materials.TemplateField.Children[1]);
                ptr["m_FileID"].AsInt = 0;
                ptr["m_PathID"].AsLong = material.PathId;
                materials.Children.Add(ptr);
            }
            renderers.Add(info.PathId, renderer);
            assigned.Add(meshId);
        }
        if (assigned.Count != slots.Count) throw new InvalidDataException("No local renderer for a MaterialSlots target.");
    }

    // Mesh coordinates and Unity's renderer culling box are in different spaces.
    // Keep the old animation envelope and union it with the new rest geometry.
    public static void ExpandSkinnedBounds(AssetsManager mgr, AssetsFileInstance afi, Dictionary<long, float[]> meshes,
        Dictionary<long, AssetTypeValueField> renderers)
    {
        static Vector3 Vec(AssetTypeValueField v) => new(v["x"].AsFloat, v["y"].AsFloat, v["z"].AsFloat);
        static long LocalId(AssetTypeValueField ptr) => ptr["m_FileID"].AsInt == 0
            ? ptr["m_PathID"].AsLong : throw new InvalidDataException("External transform reference.");
        var transforms = afi.file.GetAssetsOfType(AssetClassID.Transform)
            .ToDictionary(i => i.PathId, i => mgr.GetBaseField(afi, i));
        var byObject = transforms.ToDictionary(pair => LocalId(pair.Value["m_GameObject"]), pair => pair.Key);

        (long root, Matrix4x4 matrix) ToWorld(long id)
        {
            var matrix = Matrix4x4.Identity;
            var seen = new HashSet<long>();
            while (seen.Add(id))
            {
                var tf = transforms[id];
                var q = tf["m_LocalRotation"];
                matrix *= Matrix4x4.CreateScale(Vec(tf["m_LocalScale"]))
                    * Matrix4x4.CreateFromQuaternion(new Quaternion(Vec(q), q["w"].AsFloat))
                    * Matrix4x4.CreateTranslation(Vec(tf["m_LocalPosition"]));
                long parent = LocalId(tf["m_Father"]);
                if (parent == 0) return (id, matrix);
                id = parent;
            }
            throw new InvalidDataException("Cyclic transform hierarchy.");
        }

        foreach (var info in afi.file.GetAssetsOfType(AssetClassID.SkinnedMeshRenderer))
        {
            var smr = renderers.GetValueOrDefault(info.PathId) ?? mgr.GetBaseField(afi, info);
            if (smr["m_Mesh.m_FileID"].AsInt != 0 ||
                !meshes.TryGetValue(smr["m_Mesh.m_PathID"].AsLong, out var positions)) continue;
            long renderer = byObject[LocalId(smr["m_GameObject"])];
            long bone = LocalId(smr["m_RootBone"]);
            var source = ToWorld(renderer);
            var target = ToWorld(bone == 0 ? renderer : bone);
            if (source.root != target.root || !Matrix4x4.Invert(target.matrix, out var inverse))
                throw new InvalidDataException($"Invalid root bone space for renderer {info.PathId}.");
            var relative = source.matrix * inverse;
            var box = smr["m_AABB"];
            var center = Vec(box["m_Center"]);
            var extent = Vec(box["m_Extent"]);
            var min = center - extent;
            var max = center + extent;
            for (int i = 0; i < positions.Length; i += 3)
            {
                var point = Vector3.Transform(new Vector3(positions.AsSpan(i, 3)), relative);
                min = Vector3.Min(min, point);
                max = Vector3.Max(max, point);
            }
            center = (min + max) / 2;
            extent = (max - min) / 2;
            SetAabb(box, center.X, center.Y, center.Z, extent.X, extent.Y, extent.Z);
            renderers[info.PathId] = smr;
        }
    }

    private static (float, float, float, float, float, float) ComputeBounds(float[] pos)
    {
        float minX = float.PositiveInfinity, minY = float.PositiveInfinity, minZ = float.PositiveInfinity;
        float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity, maxZ = float.NegativeInfinity;
        for (int i = 0; i < pos.Length; i += 3)
        {
            if (pos[i] < minX) minX = pos[i]; if (pos[i] > maxX) maxX = pos[i];
            if (pos[i + 1] < minY) minY = pos[i + 1]; if (pos[i + 1] > maxY) maxY = pos[i + 1];
            if (pos[i + 2] < minZ) minZ = pos[i + 2]; if (pos[i + 2] > maxZ) maxZ = pos[i + 2];
        }
        return (minX, minY, minZ, maxX, maxY, maxZ);
    }

    private static void SetAabb(AssetTypeValueField aabb, float cx, float cy, float cz, float ex, float ey, float ez)
    {
        aabb["m_Center"]["x"].AsFloat = cx; aabb["m_Center"]["y"].AsFloat = cy; aabb["m_Center"]["z"].AsFloat = cz;
        aabb["m_Extent"]["x"].AsFloat = Math.Max(0.001f, ex);
        aabb["m_Extent"]["y"].AsFloat = Math.Max(0.001f, ey);
        aabb["m_Extent"]["z"].AsFloat = Math.Max(0.001f, ez);
    }

    private static void WriteF2(byte[] buf, int at, float[] src, int i)
    {
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(at), src[i]);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(at + 4), src[i + 1]);
    }

    private static void WriteF3(byte[] buf, int at, float[] src, int i)
    {
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(at), src[i]);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(at + 4), src[i + 1]);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(at + 8), src[i + 2]);
    }

    private static void WriteF4(byte[] buf, int at, float[] src, int i)
    {
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(at), src[i]);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(at + 4), src[i + 1]);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(at + 8), src[i + 2]);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(at + 12), src[i + 3]);
    }

    private static int SizeOf(int fmt) => fmt switch { 0 => 4, 1 => 2, 2 => 1, 3 => 1, _ => throw new NotSupportedException("Format " + fmt) };

    private static byte[] ReadByteArray(AssetTypeValueField arr) =>
        arr.Value?.ValueType == AssetValueType.ByteArray ? arr.AsByteArray : arr.Children.Select(c => c.AsByte).ToArray();

    private static void WriteByteArray(AssetTypeValueField arr, byte[] bytes)
    {
        if (arr.Value?.ValueType == AssetValueType.ByteArray)
        {
            arr.AsByteArray = bytes;
            return;
        }
        AssetTypeTemplateField elemTpl = arr.TemplateField.Children[1];
        arr.Children.Clear();
        for (int i = 0; i < bytes.Length; i++)
        {
            var c = ValueBuilder.DefaultValueFieldFromTemplate(elemTpl);
            c.AsByte = bytes[i];
            arr.Children.Add(c);
        }
    }
}
