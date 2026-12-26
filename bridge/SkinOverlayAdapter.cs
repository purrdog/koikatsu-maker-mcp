using System;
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
    /// Isolated reflection adapter for optional plugin KSOX (KoiSkinOverlayX.KoiSkinOverlayController).
    /// Zero compile-time references to KK_OverlayMods.dll.
    /// Accepts PNG inputs strictly via validated session-internal input_id files with size limits.
    /// </summary>
    internal static class SkinOverlayAdapter
    {
        private const string ControllerTypeName = "KoiSkinOverlayX.KoiSkinOverlayController";
        public const int MaxInputPngBytes = 4 * 1024 * 1024;

        private static readonly Regex InputIdPattern = new Regex("^[0-9a-fA-F]{16,64}$");
        private static readonly byte[] PngMagic = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

        // Map snake_case API names -> KoiSkinOverlayX.TexType enum integer values
        private static readonly Dictionary<string, int> AllowedTexTypes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            { "eye_over", 6 },
            { "eye_over_l", 8 },
            { "eye_over_r", 10 },
            { "eye_under", 5 },
            { "eye_under_l", 7 },
            { "eye_under_r", 9 },
            { "face_over", 2 },
            { "face_under", 4 },
            { "eyebrow_under", 20 },
            { "eyeline_under", 30 }
        };

        internal struct OverlaySlotSnapshot
        {
            public int TexTypeValue;
            public string TexTypeName;
            public byte[] PreviousPngBytes; // null if no overlay existed before
        }

        private sealed class ReflectionCache
        {
            public Type ControllerType;
            public Type TexTypeEnum;
            public PropertyInfo OverlayStorageProp;
            public MethodInfo SetOverlayTex;
            public MethodInfo UpdateTexture;
            public MethodInfo StorageGetTexture;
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
            Type texEnum = asm.GetType("KoiSkinOverlayX.TexType");
            PropertyInfo storageProp = ct.GetProperty("OverlayStorage");
            if (texEnum == null || storageProp == null)
            {
                throw new InvalidOperationException("KoiSkinOverlayX types could not be resolved.");
            }
            Type storageType = storageProp.PropertyType;

            var c = new ReflectionCache
            {
                ControllerType = ct,
                TexTypeEnum = texEnum,
                OverlayStorageProp = storageProp,
                SetOverlayTex = ct.GetMethod("SetOverlayTex", new[] { typeof(byte[]), texEnum }),
                UpdateTexture = ct.GetMethod("UpdateTexture", new[] { texEnum }),
                StorageGetTexture = storageType.GetMethod("GetTexture", new[] { texEnum })
            };
            if (c.SetOverlayTex == null || c.StorageGetTexture == null)
            {
                throw new InvalidOperationException("KoiSkinOverlayX required methods were not found.");
            }
            _cache = c;
            return c;
        }

        public static void AppendFingerprint(ChaControl chaCtrl, StringBuilder sb)
        {
            MonoBehaviour ctrl = FindController(chaCtrl);
            if (ctrl == null) return;
            try
            {
                ReflectionCache c = EnsureCache(ctrl);
                object storage = c.OverlayStorageProp.GetValue(ctrl, null);
                if (storage == null) return;

                int[] slots = new[] { 2, 4, 7, 8, 9, 10, 20, 30 };
                for (int i = 0; i < slots.Length; i++)
                {
                    object enumVal = Enum.ToObject(c.TexTypeEnum, slots[i]);
                    Texture2D tex = c.StorageGetTexture.Invoke(storage, new[] { enumVal }) as Texture2D;
                    if (tex != null)
                    {
                        sb.Append(slots[i]).Append('=').Append(tex.GetInstanceID()).Append(':')
                          .Append(tex.width).Append('x').Append(tex.height).Append(';');
                    }
                }
            }
            catch
            {
            }
        }

        public static List<KeyValuePair<string, object>> ReadOverlaySummary(ChaControl chaCtrl)
        {
            var result = MiniJson.NewObject();
            MonoBehaviour ctrl = FindController(chaCtrl);
            MiniJson.Add(result, "available", ctrl != null);
            if (ctrl == null) return result;

            ReflectionCache c = EnsureCache(ctrl);
            object storage = c.OverlayStorageProp.GetValue(ctrl, null);
            var active = MiniJson.NewObject();
            if (storage != null)
            {
                string[] checkKeys = new[] { "eye_over_l", "eye_over_r", "eye_under_l", "eye_under_r", "face_over", "face_under", "eyebrow_under", "eyeline_under" };
                for (int i = 0; i < checkKeys.Length; i++)
                {
                    int enumInt = AllowedTexTypes[checkKeys[i]];
                    object enumVal = Enum.ToObject(c.TexTypeEnum, enumInt);
                    Texture2D tex = c.StorageGetTexture.Invoke(storage, new[] { enumVal }) as Texture2D;
                    if (tex != null)
                    {
                        var info = MiniJson.NewObject();
                        MiniJson.Add(info, "present", true);
                        MiniJson.Add(info, "width", tex.width);
                        MiniJson.Add(info, "height", tex.height);
                        MiniJson.Add(active, checkKeys[i], info);
                    }
                }
            }
            MiniJson.Add(result, "active_slots", active);

            // Also report base iris texture dimensions for accurate UV reference
            if (chaCtrl.rendEye != null && chaCtrl.rendEye.Length > 0 && chaCtrl.rendEye[0] != null)
            {
                Material mat = chaCtrl.rendEye[0].sharedMaterial;
                Texture mainTex = mat != null ? mat.mainTexture : null;
                if (mainTex != null)
                {
                    var eyeInfo = MiniJson.NewObject();
                    MiniJson.Add(eyeInfo, "base_width", mainTex.width);
                    MiniJson.Add(eyeInfo, "base_height", mainTex.height);
                    MiniJson.Add(result, "iris_base", eyeInfo);
                }
            }
            return result;
        }

        public static List<OverlaySlotSnapshot> SetOverlayFromSessionInput(
            ChaControl chaCtrl,
            string inputsDir,
            string texTypeName,
            string inputId,
            out List<KeyValuePair<string, object>> resultPayload,
            out bool needsResync)
        {
            needsResync = false;
            MonoBehaviour ctrl = FindController(chaCtrl);
            if (ctrl == null)
            {
                throw new InvalidOperationException("KoiSkinOverlayController (KSOX) is not available on this character.");
            }

            int texTypeVal;
            if (string.IsNullOrEmpty(texTypeName) || !AllowedTexTypes.TryGetValue(texTypeName.Trim(), out texTypeVal))
            {
                throw new ArgumentException(
                    "tex_type must be one of: eye_over, eye_over_l, eye_over_r, eye_under, eye_under_l, eye_under_r, face_over, face_under, eyebrow_under, eyeline_under.");
            }
            string canonicalName = texTypeName.Trim().ToLowerInvariant();

            byte[] pngBytes = null;
            if (!string.IsNullOrEmpty(inputId))
            {
                string cleanId = inputId.Trim();
                if (!InputIdPattern.IsMatch(cleanId))
                {
                    throw new ArgumentException("Invalid input_id format.");
                }
                string fullDir = Path.GetFullPath(inputsDir);
                string filePath = Path.GetFullPath(Path.Combine(fullDir, cleanId + ".png"));
                string prefix = fullDir.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                    ? fullDir
                    : fullDir + Path.DirectorySeparatorChar;
                if (!filePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    throw new ArgumentException("input_id escaped session inputs directory.");
                }
                if (!File.Exists(filePath))
                {
                    throw new ArgumentException("Session input PNG not found for input_id.");
                }
                try
                {
                    var fi = new FileInfo(filePath);
                    if (fi.Length <= 0 || fi.Length > MaxInputPngBytes)
                    {
                        throw new ArgumentException("Input PNG exceeds maximum allowed size.");
                    }
                    pngBytes = File.ReadAllBytes(filePath);
                    if (!HasValidPng(pngBytes))
                    {
                        throw new ArgumentException("Input file does not have a valid PNG header.");
                    }
                }
                finally
                {
                    try { File.Delete(filePath); } catch { }
                }
            }

            ReflectionCache c = EnsureCache(ctrl);
            object storage = c.OverlayStorageProp.GetValue(ctrl, null);
            if (storage == null)
            {
                throw new InvalidOperationException("KSOX OverlayStorage is null.");
            }

            // Expand composite EyeOver / EyeUnder into L + R snapshots for exact rollback/revert
            int[] affectedSlots = ExpandAffectedSlots(texTypeVal);
            var snapshots = new List<OverlaySlotSnapshot>(affectedSlots.Length);
            for (int i = 0; i < affectedSlots.Length; i++)
            {
                int slotVal = affectedSlots[i];
                object enumObj = Enum.ToObject(c.TexTypeEnum, slotVal);
                Texture2D existingTex = c.StorageGetTexture.Invoke(storage, new[] { enumObj }) as Texture2D;
                byte[] prevBytes = existingTex != null ? ReadTextureAsPng(existingTex) : null;
                snapshots.Add(new OverlaySlotSnapshot
                {
                    TexTypeValue = slotVal,
                    TexTypeName = SlotIntToName(slotVal),
                    PreviousPngBytes = prevBytes
                });
            }

            // Apply via SetOverlayTex(byte[], TexType)
            try
            {
                object targetEnum = Enum.ToObject(c.TexTypeEnum, texTypeVal);
                c.SetOverlayTex.Invoke(ctrl, new object[] { pngBytes, targetEnum });
                if (c.UpdateTexture != null)
                {
                    c.UpdateTexture.Invoke(ctrl, new[] { targetEnum });
                }
            }
            catch (Exception)
            {
                try
                {
                    RestoreSnapshots(chaCtrl, snapshots);
                }
                catch
                {
                    needsResync = true;
                }
                throw;
            }

            // Verify resulting slot textures
            var appliedSlots = new List<object>();
            for (int i = 0; i < affectedSlots.Length; i++)
            {
                int slotVal = affectedSlots[i];
                object enumObj = Enum.ToObject(c.TexTypeEnum, slotVal);
                Texture2D nowTex = c.StorageGetTexture.Invoke(storage, new[] { enumObj }) as Texture2D;
                var slotInfo = MiniJson.NewObject();
                MiniJson.Add(slotInfo, "slot", SlotIntToName(slotVal));
                MiniJson.Add(slotInfo, "had_previous", snapshots[i].PreviousPngBytes != null);
                MiniJson.Add(slotInfo, "present", nowTex != null);
                MiniJson.Add(slotInfo, "width", nowTex != null ? nowTex.width : 0);
                MiniJson.Add(slotInfo, "height", nowTex != null ? nowTex.height : 0);
                appliedSlots.Add(slotInfo);
            }

            resultPayload = MiniJson.NewObject();
            MiniJson.Add(resultPayload, "tex_type", canonicalName);
            MiniJson.Add(resultPayload, "cleared", pngBytes == null);
            MiniJson.Add(resultPayload, "input_bytes", pngBytes != null ? pngBytes.Length : 0);
            MiniJson.Add(resultPayload, "input_sha256", pngBytes != null ? ComputeSha256Hex(pngBytes) : null);
            MiniJson.Add(resultPayload, "affected_slots", appliedSlots);
            return snapshots;
        }

        public static void RestoreSnapshots(ChaControl chaCtrl, List<OverlaySlotSnapshot> snapshots)
        {
            MonoBehaviour ctrl = FindController(chaCtrl);
            if (ctrl == null)
            {
                throw new InvalidOperationException("KoiSkinOverlayController (KSOX) is not available on this character.");
            }
            ReflectionCache c = EnsureCache(ctrl);

            for (int i = 0; i < snapshots.Count; i++)
            {
                OverlaySlotSnapshot snap = snapshots[i];
                object enumObj = Enum.ToObject(c.TexTypeEnum, snap.TexTypeValue);
                c.SetOverlayTex.Invoke(ctrl, new object[] { snap.PreviousPngBytes, enumObj });
                if (c.UpdateTexture != null)
                {
                    c.UpdateTexture.Invoke(ctrl, new[] { enumObj });
                }
            }
        }

        private static int[] ExpandAffectedSlots(int texTypeVal)
        {
            if (texTypeVal == 6) return new[] { 8, 10 }; // EyeOver -> EyeOverL, EyeOverR
            if (texTypeVal == 5) return new[] { 7, 9 };  // EyeUnder -> EyeUnderL, EyeUnderR
            return new[] { texTypeVal };
        }

        private static string SlotIntToName(int val)
        {
            foreach (KeyValuePair<string, int> kv in AllowedTexTypes)
            {
                if (kv.Value == val) return kv.Key;
            }
            return "tex_" + val.ToString(CultureInfo.InvariantCulture);
        }

        private static byte[] ReadTextureAsPng(Texture2D src)
        {
            if (src == null) return null;
            RenderTexture saved = RenderTexture.active;
            RenderTexture rt = null;
            Texture2D copy = null;
            try
            {
                rt = RenderTexture.GetTemporary(src.width, src.height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default);
                Graphics.Blit(src, rt);
                RenderTexture.active = rt;
                copy = new Texture2D(src.width, src.height, TextureFormat.ARGB32, false);
                copy.ReadPixels(new Rect(0f, 0f, src.width, src.height), 0, 0);
                copy.Apply();
                return copy.EncodeToPNG();
            }
            finally
            {
                RenderTexture.active = saved;
                if (copy != null) UnityEngine.Object.Destroy(copy);
                if (rt != null) RenderTexture.ReleaseTemporary(rt);
            }
        }

        private static bool HasValidPng(byte[] data)
        {
            if (data == null || data.Length < PngMagic.Length) return false;
            for (int i = 0; i < PngMagic.Length; i++)
            {
                if (data[i] != PngMagic[i]) return false;
            }
            return true;
        }

        private static string ComputeSha256Hex(byte[] bytes)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(bytes);
                var sb = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++)
                {
                    sb.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
                }
                return sb.ToString();
            }
        }
    }
}
