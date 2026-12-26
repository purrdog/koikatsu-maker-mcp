using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using BepInEx;
using BepInEx.Bootstrap;
using UnityEngine;

namespace KoikatsuMakerBridge
{
    /// <summary>
    /// Searches real loaded Maker parts via ChaListControl and maps Sideloader mods to
    /// permanent (category, source_guid, original_id) keys via isolated reflection on
    /// UniversalAutoResolver (ZERO compile-time references to Sideloader.dll).
    /// Runtime remapped LocalSlot IDs are never exposed as permanent IDs.
    /// </summary>
    internal static class AssetCatalogAdapter
    {
        private const string SideloaderGuid = "com.bepis.bepinex.sideloader";
        public const int MaxSearchLimit = 24;
        public const int MaxPreviewCount = 16;

        internal struct ResolvedAsset
        {
            public string AssetId;
            public int Category;
            public int LocalId;
            public int OriginalId;
            public string Source; // "base" or "mod"
            public string SourceGuid;
            public string Name;
            public string DefaultParent;
            public ListInfoBase Info;
        }

        private struct UarMeta
        {
            public string Guid;
            public int OriginalSlot;
            public int LocalSlot;
            public int Category;
        }

        private static readonly Dictionary<string, int[]> CategoryAliases = new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase)
        {
            { "all", new[] { 121, 122, 123, 124, 125, 126, 127, 128, 129, 130 } },
            { "accessory", new[] { 121, 122, 123, 124, 125, 126, 127, 128, 129, 130 } },
            { "hair", new[] { 121 } }, // Legacy accessory alias
            { "eyebrow", new[] { 406 } },
            { "eyeline_up", new[] { 412 } },
            { "eyeline_down", new[] { 413 } },
            { "highlight_up", new[] { 410 } },
            { "highlight_down", new[] { 411 } },
            { "eyeshadow", new[] { 401 } },
            { "cheek", new[] { 402 } },
            { "lip", new[] { 403 } },
            { "iris", new[] { 408 } },
            { "top", new[] { 105 } },
            { "bot", new[] { 106 } },
            { "bra", new[] { 107 } },
            { "shorts", new[] { 108 } },
            { "gloves", new[] { 109 } },
            { "panst", new[] { 110 } },
            { "socks", new[] { 111 } },
            { "shoes_inner", new[] { 112 } },
            { "shoes_outer", new[] { 112 } },
            { "sailor_a", new[] { 200 } },
            { "sailor_b", new[] { 201 } },
            { "sailor_c", new[] { 202 } },
            { "jacket_a", new[] { 210 } },
            { "jacket_b", new[] { 211 } },
            { "jacket_c", new[] { 212 } },
            { "pattern", new[] { 430 } },
            { "hair_parts", new[] { 101, 102, 103, 104 } },
            { "head_base", new[] { 100 } },
            { "hair_back", new[] { 101 } },
            { "hair_front", new[] { 102 } },
            { "hair_side", new[] { 103 } },
            { "hair_ext", new[] { 104 } },
            { "ao_hair", new[] { 121 } },
            { "head", new[] { 122 } },
            { "ao_head", new[] { 122 } },
            { "face", new[] { 123 } },
            { "ao_face", new[] { 123 } },
            { "neck", new[] { 124 } },
            { "ao_neck", new[] { 124 } },
            { "body", new[] { 125 } },
            { "ao_body", new[] { 125 } },
            { "waist", new[] { 126 } },
            { "ao_waist", new[] { 126 } },
            { "leg", new[] { 127 } },
            { "ao_leg", new[] { 127 } },
            { "arm", new[] { 128 } },
            { "ao_arm", new[] { 128 } },
            { "hand", new[] { 129 } },
            { "ao_hand", new[] { 129 } },
            { "crotch", new[] { 130 } },
            { "ao_kokan", new[] { 130 } }
        };

        private static bool _uarLoaded;
        private static Dictionary<long, UarMeta> _uarByCatLocal;
        private static Dictionary<string, UarMeta> _uarByCatGuidOrig;

        public static void EnsureUarIndex()
        {
            if (_uarLoaded) return;
            _uarLoaded = true;
            _uarByCatLocal = new Dictionary<long, UarMeta>();
            _uarByCatGuidOrig = new Dictionary<string, UarMeta>(StringComparer.Ordinal);

            try
            {
                PluginInfo info;
                if (Chainloader.PluginInfos == null || !Chainloader.PluginInfos.TryGetValue(SideloaderGuid, out info) || info == null || info.Instance == null)
                {
                    return;
                }

                Assembly asm = info.Instance.GetType().Assembly;
                Type uarType = asm.GetType("Sideloader.AutoResolver.UniversalAutoResolver");
                if (uarType == null) return;

                PropertyInfo loadedProp = uarType.GetProperty("LoadedResolutionInfo", BindingFlags.Public | BindingFlags.Static);
                if (loadedProp == null) return;

                IEnumerable items = loadedProp.GetValue(null, null) as IEnumerable;
                if (items == null) return;

                PropertyInfo pGuid = null;
                PropertyInfo pSlot = null;
                PropertyInfo pLocal = null;
                PropertyInfo pCat = null;

                foreach (object item in items)
                {
                    if (item == null) continue;
                    if (pGuid == null)
                    {
                        Type rt = item.GetType();
                        pGuid = rt.GetProperty("GUID");
                        pSlot = rt.GetProperty("Slot");
                        pLocal = rt.GetProperty("LocalSlot");
                        pCat = rt.GetProperty("CategoryNo");
                        if (pGuid == null || pSlot == null || pLocal == null || pCat == null) break;
                    }

                    string guid = pGuid.GetValue(item, null) as string;
                    if (string.IsNullOrEmpty(guid)) continue;
                    int origSlot = Convert.ToInt32(pSlot.GetValue(item, null), CultureInfo.InvariantCulture);
                    int localSlot = Convert.ToInt32(pLocal.GetValue(item, null), CultureInfo.InvariantCulture);
                    int cat = Convert.ToInt32(pCat.GetValue(item, null), CultureInfo.InvariantCulture);

                    var meta = new UarMeta
                    {
                        Guid = guid,
                        OriginalSlot = origSlot,
                        LocalSlot = localSlot,
                        Category = cat
                    };
                    long key = PackCatId(cat, localSlot);
                    if (!_uarByCatLocal.ContainsKey(key)) _uarByCatLocal[key] = meta;
                    string permKey = cat.ToString(CultureInfo.InvariantCulture) + "|" + guid + "|" + origSlot.ToString(CultureInfo.InvariantCulture);
                    if (!_uarByCatGuidOrig.ContainsKey(permKey)) _uarByCatGuidOrig[permKey] = meta;
                }
            }
            catch
            {
            }
        }

        public static string BuildPermanentAssetId(int category, int localId, out string source, out string sourceGuid, out int originalId)
        {
            EnsureUarIndex();
            UarMeta meta;
            if (_uarByCatLocal != null && _uarByCatLocal.TryGetValue(PackCatId(category, localId), out meta))
            {
                source = "mod";
                sourceGuid = meta.Guid;
                originalId = meta.OriginalSlot;
                return "mod:" + category.ToString(CultureInfo.InvariantCulture) + ":" + meta.Guid + ":" + meta.OriginalSlot.ToString(CultureInfo.InvariantCulture);
            }
            source = "base";
            sourceGuid = null;
            originalId = localId;
            return "base:" + category.ToString(CultureInfo.InvariantCulture) + ":" + localId.ToString(CultureInfo.InvariantCulture);
        }

        public static bool TryResolveAssetId(ChaControl chaCtrl, string assetId, out ResolvedAsset resolved, out string error)
        {
            resolved = default(ResolvedAsset);
            error = null;
            if (chaCtrl == null || chaCtrl.lstCtrl == null)
            {
                error = "ChaListControl is unavailable.";
                return false;
            }
            if (string.IsNullOrEmpty(assetId))
            {
                error = "asset_id is required.";
                return false;
            }

            EnsureUarIndex();
            string trimmed = assetId.Trim();
            int category;
            int localId;
            int originalId;
            string source;
            string sourceGuid = null;

            if (trimmed.StartsWith("base:", StringComparison.Ordinal))
            {
                string[] parts = trimmed.Split(':');
                if (parts.Length != 3 ||
                    !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out category) ||
                    !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out originalId))
                {
                    error = "Invalid base asset_id format (expected base:<category>:<id>).";
                    return false;
                }
                source = "base";
                localId = originalId;
            }
            else if (trimmed.StartsWith("mod:", StringComparison.Ordinal))
            {
                // Format: mod:<category>:<guid>:<original_id> (guid may theoretically contain colons, so parse first 2 and last)
                int c1 = trimmed.IndexOf(':');
                int c2 = trimmed.IndexOf(':', c1 + 1);
                int cLast = trimmed.LastIndexOf(':');
                if (c2 <= c1 || cLast <= c2)
                {
                    error = "Invalid mod asset_id format (expected mod:<category>:<guid>:<original_id>).";
                    return false;
                }
                string catStr = trimmed.Substring(c1 + 1, c2 - c1 - 1);
                sourceGuid = trimmed.Substring(c2 + 1, cLast - c2 - 1);
                string origStr = trimmed.Substring(cLast + 1);
                if (!int.TryParse(catStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out category) ||
                    !int.TryParse(origStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out originalId) ||
                    string.IsNullOrEmpty(sourceGuid))
                {
                    error = "Invalid mod asset_id components.";
                    return false;
                }
                string permKey = category.ToString(CultureInfo.InvariantCulture) + "|" + sourceGuid + "|" + originalId.ToString(CultureInfo.InvariantCulture);
                UarMeta meta;
                if (_uarByCatGuidOrig == null || !_uarByCatGuidOrig.TryGetValue(permKey, out meta))
                {
                    error = "Mod asset is not currently loaded in Sideloader: " + trimmed;
                    return false;
                }
                source = "mod";
                localId = meta.LocalSlot;
            }
            else
            {
                error = "asset_id must start with 'base:' or 'mod:'. Do not pass raw runtime IDs.";
                return false;
            }

            ListInfoBase info = chaCtrl.lstCtrl.GetListInfo((ChaListDefine.CategoryNo)category, localId);
            if (info == null)
            {
                error = "Asset not found in ChaListControl: " + trimmed;
                return false;
            }

            resolved = new ResolvedAsset
            {
                AssetId = trimmed,
                Category = category,
                LocalId = localId,
                OriginalId = originalId,
                Source = source,
                SourceGuid = sourceGuid,
                Name = info.Name ?? string.Empty,
                DefaultParent = info.GetInfo(ChaListDefine.KeyType.Parent) ?? string.Empty,
                Info = info
            };
            return true;
        }

        public static List<KeyValuePair<string, object>> SearchAssets(
            ChaControl chaCtrl,
            string categorySpec,
            string query,
            string sourceFilter,
            int offset,
            int limit)
        {
            if (chaCtrl == null || chaCtrl.lstCtrl == null)
            {
                throw new InvalidOperationException("ChaListControl is unavailable.");
            }
            EnsureUarIndex();

            int[] categories = ParseCategories(categorySpec);
            string needle = (query ?? string.Empty).Trim();
            string src = (sourceFilter ?? "all").Trim().ToLowerInvariant();
            if (src != "all" && src != "base" && src != "mod")
            {
                throw new ArgumentException("source must be 'all', 'base', or 'mod'.");
            }

            var matches = new List<ResolvedAsset>();
            for (int cIdx = 0; cIdx < categories.Length; cIdx++)
            {
                int cat = categories[cIdx];
                Dictionary<int, ListInfoBase> dict = chaCtrl.lstCtrl.GetCategoryInfo((ChaListDefine.CategoryNo)cat);
                if (dict == null) continue;

                foreach (KeyValuePair<int, ListInfoBase> kv in dict)
                {
                    ListInfoBase info = kv.Value;
                    if (info == null) continue;

                    string itemSource;
                    string itemGuid;
                    int origId;
                    string assetId = BuildPermanentAssetId(cat, kv.Key, out itemSource, out itemGuid, out origId);

                    if (src != "all" && !string.Equals(itemSource, src, StringComparison.Ordinal)) continue;

                    string name = info.Name ?? string.Empty;
                    if (needle.Length > 0)
                    {
                        bool hit = name.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                   assetId.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                   (itemGuid != null && itemGuid.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0);
                        if (!hit) continue;
                    }

                    matches.Add(new ResolvedAsset
                    {
                        AssetId = assetId,
                        Category = cat,
                        LocalId = kv.Key,
                        OriginalId = origId,
                        Source = itemSource,
                        SourceGuid = itemGuid,
                        Name = name,
                        DefaultParent = info.GetInfo(ChaListDefine.KeyType.Parent) ?? string.Empty,
                        Info = info
                    });
                }
            }

            // Deterministic sort: base before mod, then category, then originalId/assetId
            matches.Sort((a, b) =>
            {
                int cmp = a.Category.CompareTo(b.Category);
                if (cmp != 0) return cmp;
                cmp = string.CompareOrdinal(a.Source, b.Source);
                if (cmp != 0) return cmp;
                cmp = a.OriginalId.CompareTo(b.OriginalId);
                if (cmp != 0) return cmp;
                return string.CompareOrdinal(a.AssetId, b.AssetId);
            });

            int total = matches.Count;
            int end = Math.Min(total, offset + limit);
            var outItems = new List<object>();
            for (int i = offset; i < end; i++)
            {
                ResolvedAsset r = matches[i];
                var o = MiniJson.NewObject();
                MiniJson.Add(o, "asset_id", r.AssetId);
                MiniJson.Add(o, "category", r.Category);
                MiniJson.Add(o, "category_name", CategoryName(r.Category));
                MiniJson.Add(o, "name", r.Name);
                MiniJson.Add(o, "source", r.Source);
                MiniJson.Add(o, "source_guid", r.SourceGuid);
                MiniJson.Add(o, "original_id", r.OriginalId);
                MiniJson.Add(o, "default_parent", r.DefaultParent);
                outItems.Add(o);
            }

            var resp = MiniJson.NewObject();
            MiniJson.Add(resp, "category", categorySpec ?? "all");
            MiniJson.Add(resp, "query", needle);
            MiniJson.Add(resp, "source", src);
            MiniJson.Add(resp, "total", total);
            MiniJson.Add(resp, "offset", offset);
            MiniJson.Add(resp, "limit", limit);
            MiniJson.Add(resp, "items", outItems);
            return resp;
        }

        public static List<KeyValuePair<string, object>> ExportAssetThumbnails(
            ChaControl chaCtrl,
            string capturesDir,
            List<string> assetIds)
        {
            if (assetIds == null || assetIds.Count == 0 || assetIds.Count > MaxPreviewCount)
            {
                throw new ArgumentException("asset_ids must contain 1.." + MaxPreviewCount + " items.");
            }

            Directory.CreateDirectory(capturesDir);
            var items = new List<object>(assetIds.Count);

            for (int i = 0; i < assetIds.Count; i++)
            {
                ResolvedAsset resolved;
                string err;
                if (!TryResolveAssetId(chaCtrl, assetIds[i], out resolved, out err))
                {
                    throw new ArgumentException(err);
                }

                string thumbId = null;
                string thumbAb = resolved.Info.GetInfo(ChaListDefine.KeyType.ThumbAB);
                string thumbTex = resolved.Info.GetInfo(ChaListDefine.KeyType.ThumbTex);
                if (!string.IsNullOrEmpty(thumbAb) && !string.IsNullOrEmpty(thumbTex) && thumbAb != "0" && thumbTex != "0")
                {
                    try
                    {
                        Texture2D loaded = CommonLib.LoadAsset<Texture2D>(thumbAb, thumbTex, false, string.Empty);
                        if (loaded != null)
                        {
                            byte[] png = EncodeThumbToPng(loaded, 128, 128);
                            if (png != null && png.Length > 0)
                            {
                                thumbId = Guid.NewGuid().ToString("N");
                                string finalPath = Path.Combine(capturesDir, thumbId + ".png");
                                string tmpPath = finalPath + ".tmp";
                                File.WriteAllBytes(tmpPath, png);
                                if (File.Exists(finalPath)) File.Replace(tmpPath, finalPath, null);
                                else File.Move(tmpPath, finalPath);
                            }
                        }
                    }
                    catch
                    {
                        thumbId = null;
                    }
                }

                var entry = MiniJson.NewObject();
                MiniJson.Add(entry, "index", i + 1);
                MiniJson.Add(entry, "asset_id", resolved.AssetId);
                MiniJson.Add(entry, "name", resolved.Name);
                MiniJson.Add(entry, "category", resolved.Category);
                MiniJson.Add(entry, "source", resolved.Source);
                MiniJson.Add(entry, "source_guid", resolved.SourceGuid);
                MiniJson.Add(entry, "original_id", resolved.OriginalId);
                MiniJson.Add(entry, "default_parent", resolved.DefaultParent);
                MiniJson.Add(entry, "thumb_id", thumbId);
                items.Add(entry);
            }

            var resp = MiniJson.NewObject();
            MiniJson.Add(resp, "count", items.Count);
            MiniJson.Add(resp, "items", items);
            return resp;
        }

        private static byte[] EncodeThumbToPng(Texture2D src, int w, int h)
        {
            RenderTexture prev = RenderTexture.active;
            RenderTexture rt = null;
            Texture2D tex = null;
            try
            {
                rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default);
                Graphics.Blit(src, rt);
                RenderTexture.active = rt;
                tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
                tex.ReadPixels(new Rect(0f, 0f, w, h), 0, 0);
                tex.Apply();
                return tex.EncodeToPNG();
            }
            finally
            {
                RenderTexture.active = prev;
                if (tex != null) UnityEngine.Object.Destroy(tex);
                if (rt != null) RenderTexture.ReleaseTemporary(rt);
            }
        }

        private static int[] ParseCategories(string spec)
        {
            if (string.IsNullOrEmpty(spec)) return CategoryAliases["all"];
            string s = spec.Trim();
            int[] alias;
            if (CategoryAliases.TryGetValue(s, out alias)) return alias;
            int num;
            if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out num) && ((num >= 100 && num <= 250) || (num >= 400 && num <= 415) || num == 430))
            {
                return new[] { num };
            }
            throw new ArgumentException(
                "Invalid category '" + spec + "'. Use a known accessory, hair, face, clothing or pattern category.");
        }

        public static string CategoryName(int cat)
        {
            if (Enum.IsDefined(typeof(ChaListDefine.CategoryNo), cat))
            {
                return ((ChaListDefine.CategoryNo)cat).ToString();
            }
            return "cat_" + cat.ToString(CultureInfo.InvariantCulture);
        }

        private static long PackCatId(int cat, int id)
        {
            return ((long)cat << 32) | (uint)id;
        }
    }
}
