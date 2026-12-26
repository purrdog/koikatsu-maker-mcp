using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AssetsTools.NET;
using AssetsTools.NET.Extra;

namespace KoikatsuModPacker;

internal sealed record MeshPatch(string TargetMesh, string MeshJson, string Mode, string[]? MaterialSlots = null);
internal sealed record TexturePatch(string TargetTexture, string TextureRawRgba, int TextureWidth, int TextureHeight, string? TextureColorSpace = null);
/// <summary>Sets one colour property that the template material already has (RGBA).</summary>
internal sealed record ColorPatch(string TargetMaterial, string Property, float[] Value);
internal sealed record TransformReset(string PathId, bool Position = false, bool Scale = false);

internal sealed class PackSpec
{
    public required string TemplatePath { get; set; }
    public string? TemplateEntry { get; set; }
    public string[]? MaterialSlots { get; set; }
    public TexturePatch[] AdditionalTextures { get; set; } = [];
    public ColorPatch[] AdditionalColors { get; set; } = [];
    public bool ExpandSkinnedBounds { get; set; }
    public MeshPatch[] AdditionalMeshes { get; set; } = [];
    public TransformReset[] ResetTransforms { get; set; } = [];
    public required string Mode { get; set; } // replace-rigid | reshape | replace-skinned | texture-only
    public string? MeshJson { get; set; }
    public string? TargetMesh { get; set; } // name or PathID; null = first Mesh
    public string? TextureRawRgba { get; set; } // raw RGBA32 bottom-up bytes
    public int TextureWidth { get; set; }
    public int TextureHeight { get; set; }
    public string? TargetTexture { get; set; } // name or PathID; null = first Texture2D
    public string? TextureColorSpace { get; set; }
    public required string Guid { get; set; }
    public required string ModName { get; set; }
    public string Author { get; set; } = "KoikatsuMakerMCP";
    public string Version { get; set; } = "1.0.0";
    public required string BundleRelPath { get; set; } // e.g. chara/custom_part.unity3d
    public required string CsvRelPath { get; set; } // e.g. list/characustom/00/custom_part.csv
    public required string CsvContent { get; set; }
    public string? ThumbPngPath { get; set; }
    public string? ThumbRelPath { get; set; } // e.g. chara/thumb/custom_part.png
    public required string OutputZipmod { get; set; }
}

internal static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage:");
            Console.Error.WriteLine("  KoikatsuModPacker inspect <bundle_or_zipmod> [entry_in_zip]");
            Console.Error.WriteLine("  KoikatsuModPacker extract <bundle_or_zipmod> <out.json> [mesh_name_or_pathid] [entry_in_zip]");
            Console.Error.WriteLine("  KoikatsuModPacker pack <spec.json>");
            return 1;
        }

        try
        {
            string cmd = args[0].ToLowerInvariant();
            if (cmd == "inspect")
            {
                BundleHelper.Inspect(args[1], args.Length > 2 ? args[2] : null);
                return 0;
            }
            if (cmd == "extract")
            {
                if (args.Length < 3) throw new ArgumentException("extract requires <bundle_or_zipmod> <out.json> [mesh] [entry]");
                var mesh = BundleHelper.ExtractMesh(args[1], args.Length > 4 ? args[4] : null, args.Length > 3 && args[3] != "-" ? args[3] : null);
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(args[2]))!);
                File.WriteAllText(args[2], JsonSerializer.Serialize(mesh));
                Console.WriteLine($"Extracted '{mesh.Name}': verts={mesh.Positions.Length / 3}, submeshes={mesh.SubMeshes.Count}, bones={mesh.BoneNames?.Count ?? 0}, shapes={mesh.BlendShapeCount}");
                return 0;
            }
            if (cmd == "pack")
            {
                var spec = JsonSerializer.Deserialize<PackSpec>(File.ReadAllText(args[1]), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                    ?? throw new InvalidDataException("Invalid spec JSON.");
                PackZipmod(spec);
                return 0;
            }
            throw new ArgumentException("Unknown command: " + cmd);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("ERROR: " + ex);
            return 1;
        }
    }

    private static void PackZipmod(PackSpec spec)
    {
        var (mgr, bundle, afi, afIndex) = BundleHelper.OpenBundle(spec.TemplatePath, spec.TemplateEntry);
        byte[] bundleBytes;
        try
        {
            var patched = new HashSet<long>();
            var shapeChanges = new Dictionary<long, (string[] Old, string[] New)>();
            var slots = new Dictionary<long, string[]>();
            var skinned = new Dictionary<long, float[]>();
            if (spec.ExpandSkinnedBounds && spec.ResetTransforms.Length != 0)
                throw new ArgumentException("ExpandSkinnedBounds requires unchanged template transforms.");
            if (spec.Mode == "texture-only")
            {
                if (string.IsNullOrWhiteSpace(spec.TextureRawRgba) || string.IsNullOrWhiteSpace(spec.TargetTexture))
                    throw new ArgumentException("texture-only requires TargetTexture and TextureRawRgba.");
                if (spec.MeshJson != null || spec.TargetMesh != null || spec.MaterialSlots != null ||
                    spec.AdditionalMeshes.Length != 0 || spec.ResetTransforms.Length != 0 || spec.ExpandSkinnedBounds)
                    throw new ArgumentException("texture-only cannot modify meshes, transforms or bounds.");
            }
            else
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(spec.MeshJson);
                PatchMeshes(spec.TargetMesh, spec.MeshJson, spec.Mode, spec.MaterialSlots, requireRig: false);
            }
            foreach (var extra in spec.AdditionalMeshes)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(extra.TargetMesh);
                PatchMeshes(extra.TargetMesh, extra.MeshJson, extra.Mode, extra.MaterialSlots, requireRig: true);
            }

            void PatchMeshes(string? target, string json, string mode, string[]? materials, bool requireRig)
            {
                if (mode is not ("replace-rigid" or "reshape" or "replace-skinned"))
                    throw new ArgumentException($"Unknown mesh mode '{mode}'.");
                var mesh = JsonSerializer.Deserialize<ExchangeMesh>(File.ReadAllText(json))
                    ?? throw new InvalidDataException($"Invalid mesh JSON: {json}");
                if (requireRig && mode == "replace-skinned" &&
                    (mesh.BoneNames is not { Count: > 0 } || mesh.BoneNames.Any(string.IsNullOrWhiteSpace)))
                    throw new InvalidDataException($"Additional skinned mesh '{target}' requires bone_names.");
                int count = 0;
                foreach (var info in afi.file.GetAssetsOfType(AssetClassID.Mesh))
                {
                    var mf = mgr.GetBaseField(afi, info);
                    if (!string.IsNullOrEmpty(target) && info.PathId.ToString() != target &&
                        !mf["m_Name"].AsString.Equals(target, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!patched.Add(info.PathId))
                        throw new InvalidDataException($"Duplicate mesh target '{target}' (PathID={info.PathId}).");
                    if (mode == "replace-skinned" && mesh.BoneNames is { Count: > 0 } names)
                    {
                        var rigs = BundleHelper.BoneNames(mgr, afi, info.PathId).ToList();
                        if (rigs.Count == 0 || rigs.Any(r => !r.SequenceEqual(names)))
                            throw new InvalidDataException($"Bone order mismatch for '{target}'. Extract this mesh's own reference rig.");
                    }
                    var oldNames = mf["m_Shapes.channels.Array"].Children.Select(c => c["name"].AsString).ToArray();
                    BundleHelper.PatchMesh(mf, mesh, mode);
                    var newNames = mf["m_Shapes.channels.Array"].Children.Select(c => c["name"].AsString).ToArray();
                    if (!oldNames.SequenceEqual(newNames)) shapeChanges.Add(info.PathId, (oldNames, newNames));
                    if (materials != null)
                    {
                        if (materials.Length == 0 || materials.Length != mf["m_SubMeshes.Array"].Children.Count)
                            throw new InvalidDataException($"Expected one MaterialSlots entry per submesh of '{target}'.");
                        slots.Add(info.PathId, materials);
                    }
                    if (spec.ExpandSkinnedBounds && mode == "replace-skinned")
                        skinned.Add(info.PathId, mesh.Positions);
                    info.SetNewData(mf);
                    count++;
                    if (string.IsNullOrEmpty(target)) break;
                }
                if (count == 0) throw new InvalidOperationException($"Target mesh '{target ?? "<first>"}' not found in template.");
                Console.WriteLine($"Patched {count} mesh asset(s) '{target}' using mode '{mode}'.");
            }

            var renderers = new Dictionary<long, AssetTypeValueField>();
            if (slots.Count > 0) BundleHelper.AssignMaterials(mgr, afi, slots, renderers);
            if (skinned.Count > 0) BundleHelper.ExpandSkinnedBounds(mgr, afi, skinned, renderers);
            if (shapeChanges.Count > 0) BlendShapes.SyncWeights(mgr, afi, shapeChanges, renderers);
            foreach (var (id, renderer) in renderers) afi.file.GetAssetInfo(id).SetNewData(renderer);

            var resetIds = new HashSet<long>();
            foreach (var reset in spec.ResetTransforms)
            {
                if (!long.TryParse(reset.PathId, out long id) || !resetIds.Add(id) || !(reset.Position || reset.Scale))
                    throw new ArgumentException($"Invalid or duplicate Transform reset '{reset.PathId}'.");
                var info = afi.file.GetAssetInfo(id);
                if (info == null || info.TypeId != (int)AssetClassID.Transform)
                    throw new InvalidDataException($"Transform PathID={id} not found.");
                var tf = mgr.GetBaseField(afi, info);
                foreach (string axis in new[] { "x", "y", "z" })
                {
                    if (reset.Position) tf["m_LocalPosition"][axis].AsFloat = 0;
                    if (reset.Scale) tf["m_LocalScale"][axis].AsFloat = 1;
                }
                info.SetNewData(tf);
            }

            var textures = new HashSet<long>();
            if (!string.IsNullOrEmpty(spec.TextureRawRgba))
                PatchTexture(spec.TargetTexture, spec.TextureRawRgba, spec.TextureWidth, spec.TextureHeight, spec.TextureColorSpace);
            foreach (var extra in spec.AdditionalTextures)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(extra.TargetTexture);
                PatchTexture(extra.TargetTexture, extra.TextureRawRgba, extra.TextureWidth, extra.TextureHeight, extra.TextureColorSpace);
            }

            void PatchTexture(string? target, string raw, int width, int height, string? colorSpace)
            {
                var info = BundleHelper.ResolveAsset(mgr, afi, AssetClassID.Texture2D, target);
                if (!textures.Add(info.PathId)) throw new InvalidDataException($"Duplicate texture '{target}'.");
                byte[] rgba = File.ReadAllBytes(raw);
                if (width <= 0 || height <= 0 || rgba.Length != checked(width * height * 4))
                    throw new InvalidDataException($"Invalid RGBA dimensions for '{target}'.");
                var tex = mgr.GetBaseField(afi, info);
                BundleHelper.PatchTextureRgba32(tex, rgba, width, height);
                tex["m_ColorSpace"].AsInt = colorSpace?.ToLowerInvariant() switch
                {
                    null or "srgb" => 1,
                    "linear" => 0,
                    _ => throw new ArgumentException("TextureColorSpace must be sRGB or Linear.")
                };
                info.SetNewData(tex);
            }

            var materials = new Dictionary<long, (AssetFileInfo Info, AssetTypeValueField Field)>();
            foreach (var color in spec.AdditionalColors)
            {
                if (color.Value is not { Length: 4 }) throw new ArgumentException($"Color '{color.Property}' needs four values.");
                var info = BundleHelper.ResolveAsset(mgr, afi, AssetClassID.Material, color.TargetMaterial);
                if (!materials.TryGetValue(info.PathId, out var material))
                    materials[info.PathId] = material = (info, mgr.GetBaseField(afi, info));
                var entry = material.Field["m_SavedProperties.m_Colors.Array"].Children.SingleOrDefault(c => c["first"].AsString == color.Property)
                    ?? throw new InvalidDataException($"Material '{color.TargetMaterial}' has no color '{color.Property}'.");
                for (int i = 0; i < 4; i++) entry["second"]["rgba"[i].ToString()].AsFloat = color.Value[i];
            }
            foreach (var (info, field) in materials.Values) info.SetNewData(field);

            // Generate deterministic-unique CAB name from GUID + bundle path so it NEVER collides with template!
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(spec.Guid + "|" + spec.BundleRelPath + "|" + spec.Version));
            string cabName = "CAB-" + Convert.ToHexString(hash).ToLowerInvariant().Substring(0, 32);
            bundleBytes = BundleHelper.SaveModifiedBundle(bundle, afi, afIndex, cabName);
            Console.WriteLine($"Built Unity 5.6 bundle '{cabName}' ({bundleBytes.Length:N0} B)");
        }
        finally
        {
            mgr.UnloadAll();
        }

        // Assemble .zipmod (Store/Optimal ZIP)
        string outPath = Path.GetFullPath(spec.OutputZipmod);
        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        if (File.Exists(outPath)) File.Delete(outPath);

        using (ZipArchive zip = ZipFile.Open(outPath, ZipArchiveMode.Create))
        {
            string manifest =
                "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" +
                "<manifest schema-ver=\"1\">\n" +
                $"  <guid>{XmlEsc(spec.Guid)}</guid>\n" +
                $"  <name>{XmlEsc(spec.ModName)}</name>\n" +
                $"  <version>{XmlEsc(spec.Version)}</version>\n" +
                $"  <author>{XmlEsc(spec.Author)}</author>\n" +
                $"  <description>Custom part built with Blender + KoikatsuModPacker ({XmlEsc(spec.Mode)})</description>\n" +
                "</manifest>\n";
            WriteZipBytes(zip, "manifest.xml", Encoding.UTF8.GetBytes(manifest));
            WriteZipBytes(zip, "abdata/" + spec.BundleRelPath.TrimStart('/'), bundleBytes);
            WriteZipBytes(zip, "abdata/" + spec.CsvRelPath.TrimStart('/'), Encoding.UTF8.GetBytes(spec.CsvContent));
            if (!string.IsNullOrEmpty(spec.ThumbPngPath) && !string.IsNullOrEmpty(spec.ThumbRelPath))
            {
                WriteZipBytes(zip, "abdata/" + spec.ThumbRelPath.TrimStart('/'), File.ReadAllBytes(spec.ThumbPngPath));
            }
        }
        Console.WriteLine($"Wrote zipmod: {outPath} ({new FileInfo(outPath).Length:N0} B)");
    }

    private static void WriteZipBytes(ZipArchive zip, string entryName, byte[] data)
    {
        ZipArchiveEntry entry = zip.CreateEntry(entryName.Replace('\\', '/'), CompressionLevel.Optimal);
        using Stream s = entry.Open();
        s.Write(data, 0, data.Length);
    }

    private static string XmlEsc(string s) =>
        s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
}
