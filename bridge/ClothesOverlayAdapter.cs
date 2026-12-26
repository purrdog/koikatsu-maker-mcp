using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using KKAPI.Chara;
using UnityEngine;

namespace KoikatsuMakerBridge
{
    /// <summary>
    /// Isolated reflection adapter for optional plugin KCOX (KoiClothesOverlayX.KoiClothesOverlayController).
    /// Zero compile-time references to KK_OverlayMods.dll.
    /// Explicitly distinguishes original base texture (DumpBaseTexture) from true mesh UV wireframe guide
    /// rasterized directly from applicable Renderer meshes.
    /// </summary>
    internal static class ClothesOverlayAdapter
    {
        private const string ControllerTypeName = "KoiClothesOverlayX.KoiClothesOverlayController";
        public const int MaxInputPngBytes = 4 * 1024 * 1024;

        private static readonly Regex InputIdPattern = new Regex("^[0-9a-fA-F]{16,64}$");
        private static readonly byte[] PngMagic = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

        internal struct ClothesOverlaySnapshot
        {
            public string ClothesId;
            public int CoordinateType;
            public byte[] PreviousBytes;
            public bool PreviousOverride;
            public bool HadOverlay;
        }

        private sealed class ReflectionCache
        {
            public Type ControllerType;
            public Type MgrType;
            public Type TexDataType;
            public FieldInfo MainClothesNames;
            public FieldInfo SubClothesNames;
            public MethodInfo DumpBaseTexture;
            public MethodInfo GetOverlayTex;
            public MethodInfo GetApplicableRenderers;
            public MethodInfo RefreshTexture;
            public PropertyInfo DataTexture;
            public PropertyInfo DataTextureBytes;
            public FieldInfo DataOverride;
            public MethodInfo DataClear;
            public MethodInfo DataIsEmpty;
        }

        private static ReflectionCache _cache;

        public static MonoBehaviour FindController(ChaControl chaCtrl)
        {
            if (chaCtrl == null) return null;
            try
            {
                IEnumerable<CharaCustomFunctionController> behaviours = CharacterApi.GetBehaviours(chaCtrl);
                if (behaviours != null)
                {
                    foreach (CharaCustomFunctionController b in behaviours)
                    {
                        if (b != null && string.Equals(b.GetType().FullName, ControllerTypeName, StringComparison.Ordinal))
                        {
                            return b;
                        }
                    }
                }
            }
            catch
            {
            }

            MonoBehaviour[] comps = chaCtrl.GetComponents<MonoBehaviour>();
            for (int i = 0; i < comps.Length; i++)
            {
                if (comps[i] != null && string.Equals(comps[i].GetType().FullName, ControllerTypeName, StringComparison.Ordinal))
                {
                    return comps[i];
                }
            }
            return null;
        }

        private static ReflectionCache EnsureCache(MonoBehaviour ctrl)
        {
            if (_cache != null && _cache.ControllerType == ctrl.GetType()) return _cache;
            Type ct = ctrl.GetType();
            Assembly asm = ct.Assembly;
            Type mgr = asm.GetType("KoiClothesOverlayX.KoiClothesOverlayMgr");
            Type texData = asm.GetType("KoiClothesOverlayX.ClothesTexData");
            if (mgr == null || texData == null)
            {
                throw new InvalidOperationException("KoiClothesOverlayX types could not be resolved.");
            }

            _cache = new ReflectionCache
            {
                ControllerType = ct,
                MgrType = mgr,
                TexDataType = texData,
                MainClothesNames = mgr.GetField("MainClothesNames", BindingFlags.Public | BindingFlags.Static),
                SubClothesNames = mgr.GetField("SubClothesNames", BindingFlags.Public | BindingFlags.Static),
                DumpBaseTexture = ct.GetMethod("DumpBaseTexture", new[] { typeof(string), typeof(Action<Texture2D>) }),
                GetOverlayTex = ct.GetMethod("GetOverlayTex", new[] { typeof(string), typeof(bool) }),
                GetApplicableRenderers = ct.GetMethod("GetApplicableRenderers", new[] { typeof(string) }),
                RefreshTexture = ct.GetMethod("RefreshTexture", new[] { typeof(string) }),
                DataTexture = texData.GetProperty("Texture"),
                DataTextureBytes = texData.GetProperty("TextureBytes"),
                DataOverride = texData.GetField("Override"),
                DataClear = texData.GetMethod("Clear", Type.EmptyTypes),
                DataIsEmpty = texData.GetMethod("IsEmpty", Type.EmptyTypes)
            };
            return _cache;
        }

        public static List<string> GetAllKnownClothesIds(MonoBehaviour ctrl)
        {
            ReflectionCache c = EnsureCache(ctrl);
            var ids = new List<string>();
            string[] mains = c.MainClothesNames != null ? c.MainClothesNames.GetValue(null) as string[] : null;
            string[] subs = c.SubClothesNames != null ? c.SubClothesNames.GetValue(null) as string[] : null;
            if (mains != null) ids.AddRange(mains);
            if (subs != null) ids.AddRange(subs);
            return ids;
        }

        public static void AppendFingerprint(ChaControl chaCtrl, StringBuilder sb)
        {
            MonoBehaviour ctrl = FindController(chaCtrl);
            if (ctrl == null) return;
            try
            {
                ReflectionCache c = EnsureCache(ctrl);
                List<string> ids = GetAllKnownClothesIds(ctrl);
                for (int i = 0; i < ids.Count; i++)
                {
                    object td = c.GetOverlayTex.Invoke(ctrl, new object[] { ids[i], false });
                    if (td == null) continue;
                    bool empty = c.DataIsEmpty != null && (bool)c.DataIsEmpty.Invoke(td, null);
                    if (empty) continue;
                    byte[] bytes = c.DataTextureBytes.GetValue(td, null) as byte[];
                    bool ov = c.DataOverride != null && (bool)c.DataOverride.GetValue(td);
                    sb.Append(ids[i]).Append('=').Append(bytes != null ? bytes.Length : 0).Append(':').Append(ov ? 1 : 0).Append(';');
                }
            }
            catch
            {
            }
        }

        public static List<KeyValuePair<string, object>> ReadClothesOverlaySummary(ChaControl chaCtrl)
        {
            var res = MiniJson.NewObject();
            MonoBehaviour ctrl = FindController(chaCtrl);
            MiniJson.Add(res, "available", ctrl != null);
            if (ctrl == null) return res;

            ReflectionCache c = EnsureCache(ctrl);
            List<string> ids = GetAllKnownClothesIds(ctrl);
            var slots = new List<object>();

            for (int i = 0; i < ids.Count; i++)
            {
                string cid = ids[i];
                List<Renderer> rends = CollectRenderers(ctrl, c, cid);
                object td = c.GetOverlayTex.Invoke(ctrl, new object[] { cid, false });
                bool hasOv = td != null && !(c.DataIsEmpty != null && (bool)c.DataIsEmpty.Invoke(td, null));

                var row = MiniJson.NewObject();
                MiniJson.Add(row, "clothes_id", cid);
                MiniJson.Add(row, "renderer_count", rends.Count);
                MiniJson.Add(row, "has_overlay", hasOv);
                if (hasOv)
                {
                    Texture2D tex = c.DataTexture.GetValue(td, null) as Texture2D;
                    byte[] bytes = c.DataTextureBytes.GetValue(td, null) as byte[];
                    bool ov = c.DataOverride != null && (bool)c.DataOverride.GetValue(td);
                    MiniJson.Add(row, "width", tex != null ? tex.width : 0);
                    MiniJson.Add(row, "height", tex != null ? tex.height : 0);
                    MiniJson.Add(row, "byte_size", bytes != null ? bytes.Length : 0);
                    MiniJson.Add(row, "override_base", ov);
                }
                slots.Add(row);
            }

            MiniJson.Add(res, "coordinate_type", chaCtrl.fileStatus != null ? chaCtrl.fileStatus.coordinateType : 0);
            MiniJson.Add(res, "slots", slots);
            return res;
        }

        public static List<KeyValuePair<string, object>> ExportBaseAndUvGuide(
            ChaControl chaCtrl,
            string capturesDir,
            string clothesId,
            string mode,
            int uvSize)
        {
            MonoBehaviour ctrl = FindController(chaCtrl);
            if (ctrl == null)
            {
                throw new InvalidOperationException("KoiClothesOverlayController (KCOX) is not available.");
            }
            if (string.IsNullOrEmpty(clothesId)) throw new ArgumentException("clothes_id is required.");
            string cid = clothesId.Trim();

            ReflectionCache c = EnsureCache(ctrl);
            List<string> known = GetAllKnownClothesIds(ctrl);
            if (!known.Contains(cid))
            {
                throw new ArgumentException("Unknown clothes_id '" + cid + "'. Valid IDs: " + string.Join(", ", known.ToArray()));
            }

            List<Renderer> renderers = CollectRenderers(ctrl, c, cid);
            if (renderers.Count == 0)
            {
                throw new ArgumentException("No equipped renderers found for clothes_id '" + cid + "' on current outfit.");
            }

            Directory.CreateDirectory(capturesDir);
            bool wantBase = mode == "base" || mode == "both";
            bool wantUv = mode == "uv_guide" || mode == "both";

            string baseCaptureId = null;
            int baseW = 0, baseH = 0;
            if (wantBase)
            {
                Texture2D dumped = null;
                if (c.DumpBaseTexture != null)
                {
                    Action<Texture2D> cb = tex => { dumped = tex; };
                    try { c.DumpBaseTexture.Invoke(ctrl, new object[] { cid, cb }); } catch { dumped = null; }
                }
                Texture srcTex = dumped;
                if (srcTex == null)
                {
                    for (int i = 0; i < renderers.Count && srcTex == null; i++)
                    {
                        Material m = renderers[i].sharedMaterial;
                        if (m != null && m.mainTexture != null) srcTex = m.mainTexture;
                    }
                }
                if (srcTex == null)
                {
                    throw new InvalidOperationException("Could not obtain base texture for '" + cid + "'.");
                }

                int outW = Mathf.Min(srcTex.width, 1024);
                int outH = Mathf.Min(srcTex.height, 1024);
                byte[] png = BlitTextureToPng(srcTex, outW, outH);
                if (dumped != null) UnityEngine.Object.Destroy(dumped);
                baseCaptureId = WriteCapturePng(capturesDir, png);
                baseW = outW;
                baseH = outH;
            }

            string uvCaptureId = null;
            int totalTris = 0;
            if (wantUv)
            {
                byte[] uvPng = RasterizeMeshUvGuide(renderers, uvSize, out totalTris);
                uvCaptureId = WriteCapturePng(capturesDir, uvPng);
            }

            var res = MiniJson.NewObject();
            MiniJson.Add(res, "clothes_id", cid);
            MiniJson.Add(res, "coordinate_type", chaCtrl.fileStatus != null ? chaCtrl.fileStatus.coordinateType : 0);
            MiniJson.Add(res, "mode", mode);
            MiniJson.Add(res, "renderer_count", renderers.Count);
            MiniJson.Add(res, "uv_triangle_count", totalTris);
            MiniJson.Add(res, "base_capture_id", baseCaptureId);
            MiniJson.Add(res, "base_width", baseW);
            MiniJson.Add(res, "base_height", baseH);
            MiniJson.Add(res, "uv_capture_id", uvCaptureId);
            MiniJson.Add(res, "uv_width", wantUv ? uvSize : 0);
            MiniJson.Add(res, "uv_height", wantUv ? uvSize : 0);
            MiniJson.Add(res, "uv_origin_note", "PNG y=0 (top) corresponds to Unity UV v=1 (top); PNG y=height-1 (bottom) corresponds to UV v=0 (bottom).");
            return res;
        }

        public static ClothesOverlaySnapshot SetClothesOverlay(
            ChaControl chaCtrl,
            string inputsDir,
            string clothesId,
            string inputId,
            bool overrideBase,
            out List<KeyValuePair<string, object>> resultPayload,
            out bool needsResync)
        {
            needsResync = false;
            MonoBehaviour ctrl = FindController(chaCtrl);
            if (ctrl == null)
            {
                throw new InvalidOperationException("KoiClothesOverlayController (KCOX) is not available.");
            }
            if (string.IsNullOrEmpty(clothesId)) throw new ArgumentException("clothes_id is required.");
            string cid = clothesId.Trim();

            ReflectionCache c = EnsureCache(ctrl);
            List<string> known = GetAllKnownClothesIds(ctrl);
            if (!known.Contains(cid))
            {
                throw new ArgumentException("Unknown clothes_id '" + cid + "'.");
            }

            byte[] pngBytes = null;
            if (!string.IsNullOrEmpty(inputId))
            {
                string cleanId = inputId.Trim();
                if (!InputIdPattern.IsMatch(cleanId)) throw new ArgumentException("Invalid input_id format.");
                string fullDir = Path.GetFullPath(inputsDir);
                string filePath = Path.GetFullPath(Path.Combine(fullDir, cleanId + ".png"));
                string prefix = fullDir.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                    ? fullDir
                    : fullDir + Path.DirectorySeparatorChar;
                if (!filePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    throw new ArgumentException("input_id escaped session inputs directory.");
                }
                if (!File.Exists(filePath)) throw new ArgumentException("Staged overlay PNG not found.");
                try
                {
                    var fi = new FileInfo(filePath);
                    if (fi.Length <= 0 || fi.Length > MaxInputPngBytes) throw new ArgumentException("Input PNG exceeds size limit.");
                    pngBytes = File.ReadAllBytes(filePath);
                    if (!HasValidPng(pngBytes)) throw new ArgumentException("Input file is not a valid PNG.");
                }
                finally
                {
                    try { File.Delete(filePath); } catch { }
                }
            }

            // Snapshot previous overlay on current coordinate
            object existing = c.GetOverlayTex.Invoke(ctrl, new object[] { cid, false });
            bool hadPrev = existing != null && !(c.DataIsEmpty != null && (bool)c.DataIsEmpty.Invoke(existing, null));
            byte[] prevBytes = null;
            bool prevOverride = false;
            if (hadPrev)
            {
                byte[] rawPrev = c.DataTextureBytes.GetValue(existing, null) as byte[];
                if (rawPrev != null && rawPrev.Length > 0)
                {
                    prevBytes = new byte[rawPrev.Length];
                    Array.Copy(rawPrev, prevBytes, rawPrev.Length);
                }
                if (c.DataOverride != null) prevOverride = (bool)c.DataOverride.GetValue(existing);
            }

            var snapshot = new ClothesOverlaySnapshot
            {
                ClothesId = cid,
                CoordinateType = chaCtrl.fileStatus != null ? chaCtrl.fileStatus.coordinateType : 0,
                PreviousBytes = prevBytes,
                PreviousOverride = prevOverride,
                HadOverlay = hadPrev
            };

            try
            {
                if (pngBytes == null)
                {
                    if (existing != null)
                    {
                        c.DataClear.Invoke(existing, null);
                    }
                }
                else
                {
                    object td = c.GetOverlayTex.Invoke(ctrl, new object[] { cid, true });
                    if (td == null) throw new InvalidOperationException("KCOX GetOverlayTex returned null.");
                    c.DataTextureBytes.SetValue(td, pngBytes, null);
                    if (c.DataOverride != null) c.DataOverride.SetValue(td, overrideBase);
                }

                c.RefreshTexture.Invoke(ctrl, new object[] { cid });
            }
            catch (Exception)
            {
                try { RestoreSnapshot(chaCtrl, snapshot); }
                catch { needsResync = true; }
                throw;
            }

            object after = c.GetOverlayTex.Invoke(ctrl, new object[] { cid, false });
            Texture2D afterTex = after != null ? c.DataTexture.GetValue(after, null) as Texture2D : null;
            bool afterPresent = after != null && !(c.DataIsEmpty != null && (bool)c.DataIsEmpty.Invoke(after, null));

            resultPayload = MiniJson.NewObject();
            MiniJson.Add(resultPayload, "clothes_id", cid);
            MiniJson.Add(resultPayload, "coordinate_type", snapshot.CoordinateType);
            MiniJson.Add(resultPayload, "cleared", pngBytes == null);
            MiniJson.Add(resultPayload, "present", afterPresent);
            MiniJson.Add(resultPayload, "width", afterTex != null ? afterTex.width : 0);
            MiniJson.Add(resultPayload, "height", afterTex != null ? afterTex.height : 0);
            MiniJson.Add(resultPayload, "input_bytes", pngBytes != null ? pngBytes.Length : 0);
            MiniJson.Add(resultPayload, "input_sha256", pngBytes != null ? ComputeSha256Hex(pngBytes) : null);
            MiniJson.Add(resultPayload, "override_base", overrideBase);
            return snapshot;
        }

        public static void RestoreSnapshot(ChaControl chaCtrl, ClothesOverlaySnapshot snap)
        {
            MonoBehaviour ctrl = FindController(chaCtrl);
            if (ctrl == null) throw new InvalidOperationException("KCOX controller unavailable.");
            int curCoord = chaCtrl.fileStatus != null ? chaCtrl.fileStatus.coordinateType : 0;
            if (curCoord != snap.CoordinateType)
            {
                throw new InvalidOperationException("Cannot revert clothes overlay while on a different coordinate (" + curCoord + " != " + snap.CoordinateType + ").");
            }
            ReflectionCache c = EnsureCache(ctrl);
            if (!snap.HadOverlay || snap.PreviousBytes == null)
            {
                object cur = c.GetOverlayTex.Invoke(ctrl, new object[] { snap.ClothesId, false });
                if (cur != null) c.DataClear.Invoke(cur, null);
            }
            else
            {
                object td = c.GetOverlayTex.Invoke(ctrl, new object[] { snap.ClothesId, true });
                c.DataTextureBytes.SetValue(td, snap.PreviousBytes, null);
                if (c.DataOverride != null) c.DataOverride.SetValue(td, snap.PreviousOverride);
            }
            c.RefreshTexture.Invoke(ctrl, new object[] { snap.ClothesId });
        }

        private static List<Renderer> CollectRenderers(MonoBehaviour ctrl, ReflectionCache c, string clothesId)
        {
            var list = new List<Renderer>();
            if (c.GetApplicableRenderers == null) return list;
            try
            {
                IEnumerable items = c.GetApplicableRenderers.Invoke(ctrl, new object[] { clothesId }) as IEnumerable;
                if (items != null)
                {
                    foreach (object o in items)
                    {
                        Renderer r = o as Renderer;
                        if (r != null) list.Add(r);
                    }
                }
            }
            catch
            {
            }
            return list;
        }

        private static byte[] RasterizeMeshUvGuide(List<Renderer> renderers, int size, out int totalTriangles)
        {
            totalTriangles = 0;
            Color32[] pixels = new Color32[size * size];
            Color32 bg = new Color32(18, 22, 30, 255);
            for (int i = 0; i < pixels.Length; i++) pixels[i] = bg;

            // Subtle 10% UV coordinate grid
            Color32 gridCol = new Color32(45, 55, 72, 255);
            for (int g = 1; g < 10; g++)
            {
                int p = (g * size) / 10;
                for (int x = 0; x < size; x++) pixels[p * size + x] = gridCol;
                for (int y = 0; y < size; y++) pixels[y * size + p] = gridCol;
            }

            Color32 wireCol = new Color32(90, 235, 215, 255);

            for (int rIdx = 0; rIdx < renderers.Count; rIdx++)
            {
                Mesh mesh = null;
                SkinnedMeshRenderer smr = renderers[rIdx] as SkinnedMeshRenderer;
                if (smr != null) mesh = smr.sharedMesh;
                else
                {
                    MeshFilter mf = renderers[rIdx].GetComponent<MeshFilter>();
                    if (mf != null) mesh = mf.sharedMesh;
                }
                if (mesh == null) continue;

                Vector2[] uvs = mesh.uv;
                int[] tris = mesh.triangles;
                if (uvs == null || uvs.Length == 0 || tris == null || tris.Length < 3) continue;

                totalTriangles += tris.Length / 3;
                for (int t = 0; t + 2 < tris.Length; t += 3)
                {
                    int i0 = tris[t], i1 = tris[t + 1], i2 = tris[t + 2];
                    if (i0 >= uvs.Length || i1 >= uvs.Length || i2 >= uvs.Length) continue;
                    DrawUvLine(pixels, size, uvs[i0], uvs[i1], wireCol);
                    DrawUvLine(pixels, size, uvs[i1], uvs[i2], wireCol);
                    DrawUvLine(pixels, size, uvs[i2], uvs[i0], wireCol);
                }
            }

            Texture2D tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            try
            {
                tex.SetPixels32(pixels);
                tex.Apply();
                return tex.EncodeToPNG();
            }
            finally
            {
                UnityEngine.Object.Destroy(tex);
            }
        }

        private static void DrawUvLine(Color32[] pixels, int size, Vector2 a, Vector2 b, Color32 col)
        {
            // Unity Texture2D.SetPixels32 has y=0 at bottom (v=0) and y=size-1 at top (v=1).
            int x0 = Mathf.Clamp(Mathf.RoundToInt(a.x * (size - 1)), 0, size - 1);
            int y0 = Mathf.Clamp(Mathf.RoundToInt(a.y * (size - 1)), 0, size - 1);
            int x1 = Mathf.Clamp(Mathf.RoundToInt(b.x * (size - 1)), 0, size - 1);
            int y1 = Mathf.Clamp(Mathf.RoundToInt(b.y * (size - 1)), 0, size - 1);

            int dx = Math.Abs(x1 - x0), sx = x0 < x1 ? 1 : -1;
            int dy = -Math.Abs(y1 - y0), sy = y0 < y1 ? 1 : -1;
            int err = dx + dy;
            while (true)
            {
                pixels[y0 * size + x0] = col;
                if (x0 == x1 && y0 == y1) break;
                int e2 = 2 * err;
                if (e2 >= dy) { err += dy; x0 += sx; }
                if (e2 <= dx) { err += dx; y0 += sy; }
            }
        }

        private static byte[] BlitTextureToPng(Texture src, int w, int h)
        {
            RenderTexture prev = RenderTexture.active;
            RenderTexture rt = null;
            Texture2D copy = null;
            try
            {
                rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default);
                Graphics.Blit(src, rt);
                RenderTexture.active = rt;
                copy = new Texture2D(w, h, TextureFormat.RGBA32, false);
                copy.ReadPixels(new Rect(0f, 0f, w, h), 0, 0);
                copy.Apply();
                return copy.EncodeToPNG();
            }
            finally
            {
                RenderTexture.active = prev;
                if (copy != null) UnityEngine.Object.Destroy(copy);
                if (rt != null) RenderTexture.ReleaseTemporary(rt);
            }
        }

        private static string WriteCapturePng(string capturesDir, byte[] png)
        {
            string id = Guid.NewGuid().ToString("N");
            string finalPath = Path.Combine(capturesDir, id + ".png");
            string tmpPath = finalPath + ".tmp";
            File.WriteAllBytes(tmpPath, png);
            if (File.Exists(finalPath)) File.Replace(tmpPath, finalPath, null);
            else File.Move(tmpPath, finalPath);
            return id;
        }

        private static bool HasValidPng(byte[] data)
        {
            if (data == null || data.Length < PngMagic.Length) return false;
            for (int i = 0; i < PngMagic.Length; i++) if (data[i] != PngMagic[i]) return false;
            return true;
        }

        private static string ComputeSha256Hex(byte[] bytes)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(bytes);
                var sb = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++) sb.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
                return sb.ToString();
            }
        }
    }
}
