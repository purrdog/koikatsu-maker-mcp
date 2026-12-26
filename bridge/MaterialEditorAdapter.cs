using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using KKAPI.Chara;
using KKAPI.Maker;
using UnityEngine;

namespace KoikatsuMakerBridge
{
    /// <summary>
    /// Isolated reflection adapter for optional plugin KK_MaterialEditor
    /// (KK_Plugins.MaterialEditor.MaterialEditorCharaController).
    /// Zero compile-time references to KK_MaterialEditor.dll.
    /// Property batches handle color, float and texture. AccessoryShader.cs handles isolated swaps.
    /// Enforces exact (object_type, slot, renderer_name, material_name) targeting and blocks
    /// accidental edits to shared same-name materials unless allow_shared_material=true.
    /// </summary>
    internal static partial class MaterialEditorAdapter
    {
        private const string ControllerTypeName = "KK_Plugins.MaterialEditor.MaterialEditorCharaController";
        public const int MaxInputPngBytes = 4 * 1024 * 1024;
        private static readonly Regex InputIdPattern = new Regex("^[0-9a-fA-F]{16,64}$");
        private static readonly byte[] PngMagic = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

        private static readonly string[] InspectedColorProps = new[] { "_Color", "_Color2", "_Color3", "_Color4", "_ShadowColor", "_SpecColor", "_OutlineColor" };
        private static readonly string[] InspectedFloatProps = new[] { "_SpecularPower", "_Glossiness", "_RimV", "_RimPower", "_Metallic", "_Alpha" };

        internal struct MaterialEditSnapshot
        {
            public int CoordinateType;
            public string ObjectType;
            public int ObjectTypeInt;
            public int Slot;
            public string RendererName;
            public string MaterialName;
            public string PropertyName;
            public string Kind; // "color", "float", "texture"
            public bool HadExistingOverride;
            public Color PrevColor;
            public float PrevFloat;
            public byte[] PrevTexBytes;
            public Texture PrevLiveTexture;
            public int TextureOwnerId;
        }

        private sealed class ReflectionCache
        {
            public Type ControllerType;
            public Type ObjectTypeEnum;
            public MethodInfo SetColor;
            public MethodInfo GetColor;
            public MethodInfo RemoveColor;
            public MethodInfo SetFloat;
            public MethodInfo GetFloat;
            public MethodInfo RemoveFloat;
            public MethodInfo SetTexture;
            public MethodInfo GetTexture;
            public MethodInfo RemoveTexture;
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
            Type objEnum = ct.GetNestedType("ObjectType", BindingFlags.Public | BindingFlags.NonPublic);
            if (objEnum == null) throw new InvalidOperationException("MaterialEditor ObjectType enum not found.");

            _cache = new ReflectionCache
            {
                ControllerType = ct,
                ObjectTypeEnum = objEnum,
                SetColor = ct.GetMethod("SetMaterialColorProperty", new[] { typeof(int), objEnum, typeof(Material), typeof(string), typeof(Color), typeof(GameObject), typeof(bool) }),
                GetColor = ct.GetMethod("GetMaterialColorPropertyValue", new[] { typeof(int), objEnum, typeof(Material), typeof(string), typeof(GameObject) }),
                RemoveColor = ct.GetMethod("RemoveMaterialColorProperty", new[] { typeof(int), objEnum, typeof(Material), typeof(string), typeof(GameObject), typeof(bool) }),
                SetFloat = ct.GetMethod("SetMaterialFloatProperty", new[] { typeof(int), objEnum, typeof(Material), typeof(string), typeof(float), typeof(GameObject), typeof(bool) }),
                GetFloat = ct.GetMethod("GetMaterialFloatPropertyValue", new[] { typeof(int), objEnum, typeof(Material), typeof(string), typeof(GameObject) }),
                RemoveFloat = ct.GetMethod("RemoveMaterialFloatProperty", new[] { typeof(int), objEnum, typeof(Material), typeof(string), typeof(GameObject), typeof(bool) }),
                SetTexture = ct.GetMethod("SetMaterialTexture", new[] { typeof(int), objEnum, typeof(Material), typeof(string), typeof(byte[]), typeof(GameObject) }),
                GetTexture = ct.GetMethod("GetMaterialTexture", new[] { typeof(int), objEnum, typeof(Material), typeof(string), typeof(GameObject) }),
                RemoveTexture = ct.GetMethod("RemoveMaterialTexture", new[] { typeof(int), objEnum, typeof(Material), typeof(string), typeof(GameObject), typeof(bool) })
            };
            return _cache;
        }

        public static List<KeyValuePair<string, object>> ListMaterials(
            ChaControl chaCtrl,
            string objectType,
            int? slotFilter,
            string filter)
        {
            MonoBehaviour ctrl = FindController(chaCtrl);
            if (ctrl == null)
            {
                throw new InvalidOperationException("MaterialEditorCharaController is not available on this character.");
            }

            string ot = (objectType ?? "clothing").Trim().ToLowerInvariant();
            string needle = (filter ?? string.Empty).Trim();
            var targets = ResolveTargetGameObjects(chaCtrl, ot, slotFilter);

            var entries = new List<object>();
            for (int tIdx = 0; tIdx < targets.Count; tIdx++)
            {
                TargetObject tgt = targets[tIdx];
                if (tgt.Go == null) continue;

                Renderer[] renderers = tgt.Go.GetComponentsInChildren<Renderer>(true);
                // Map clean material name -> list of renderer names inside this exact (object_type, slot)
                var matRenderers = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                for (int r = 0; r < renderers.Length; r++)
                {
                    Renderer rend = renderers[r];
                    if (rend == null) continue;
                    Material[] mats = rend.sharedMaterials;
                    if (mats == null) continue;
                    for (int m = 0; m < mats.Length; m++)
                    {
                        if (mats[m] == null) continue;
                        string clean = CleanMaterialName(mats[m].name);
                        List<string> list;
                        if (!matRenderers.TryGetValue(clean, out list))
                        {
                            list = new List<string>();
                            matRenderers[clean] = list;
                        }
                        if (!list.Contains(rend.name)) list.Add(rend.name);
                    }
                }

                for (int r = 0; r < renderers.Length; r++)
                {
                    Renderer rend = renderers[r];
                    if (rend == null || !rend.gameObject.activeInHierarchy) continue;
                    Material[] mats = rend.sharedMaterials;
                    if (mats == null) continue;
                    for (int m = 0; m < mats.Length; m++)
                    {
                        Material mat = mats[m];
                        if (mat == null) continue;
                        string clean = CleanMaterialName(mat.name);
                        if (needle.Length > 0 &&
                            rend.name.IndexOf(needle, StringComparison.OrdinalIgnoreCase) < 0 &&
                            clean.IndexOf(needle, StringComparison.OrdinalIgnoreCase) < 0)
                        {
                            continue;
                        }

                        List<string> sharing = matRenderers[clean];
                        var sharedList = new List<object>(sharing.Count);
                        for (int s = 0; s < sharing.Count; s++) sharedList.Add(sharing[s]);

                        var colors = MiniJson.NewObject();
                        for (int p = 0; p < InspectedColorProps.Length; p++)
                        {
                            if (mat.HasProperty(InspectedColorProps[p]))
                            {
                                MiniJson.Add(colors, InspectedColorProps[p], ColorToHex(mat.GetColor(InspectedColorProps[p])));
                            }
                        }

                        var floats = MiniJson.NewObject();
                        for (int p = 0; p < InspectedFloatProps.Length; p++)
                        {
                            if (mat.HasProperty(InspectedFloatProps[p]))
                            {
                                MiniJson.Add(floats, InspectedFloatProps[p], mat.GetFloat(InspectedFloatProps[p]));
                            }
                        }

                        var row = MiniJson.NewObject();
                        MiniJson.Add(row, "object_type", tgt.ObjectTypeName);
                        MiniJson.Add(row, "slot", tgt.Slot);
                        MiniJson.Add(row, "renderer_name", rend.name);
                        MiniJson.Add(row, "material_index", m);
                        MiniJson.Add(row, "material_name", clean);
                        MiniJson.Add(row, "raw_material_name", mat.name);
                        MiniJson.Add(row, "shader", mat.shader != null ? mat.shader.name : string.Empty);
                        MiniJson.Add(row, "shared_renderer_count", sharing.Count);
                        MiniJson.Add(row, "shared_renderers", sharedList);
                        MiniJson.Add(row, "colors", colors);
                        MiniJson.Add(row, "floats", floats);
                        MiniJson.Add(row, "supports_main_tex", mat.HasProperty("_MainTex"));
                        MiniJson.Add(row, "has_main_tex", mat.HasProperty("_MainTex") && mat.GetTexture("_MainTex") != null);
                        entries.Add(row);
                    }
                }
            }

            var resp = MiniJson.NewObject();
            MiniJson.Add(resp, "coordinate_type", chaCtrl.fileStatus != null ? chaCtrl.fileStatus.coordinateType : 0);
            MiniJson.Add(resp, "object_type", ot);
            MiniJson.Add(resp, "count", entries.Count);
            MiniJson.Add(resp, "materials", entries);
            if (ot == "accessory" || ot == "all") MiniJson.Add(resp, "accessory_shaders", AvailableShaders(ctrl));
            return resp;
        }

        public static List<MaterialEditSnapshot> ApplyBatch(
            ChaControl chaCtrl,
            string inputsDir,
            List<object> rawEdits,
            out List<object> appliedSummaries,
            out bool needsResync)
        {
            needsResync = false;
            appliedSummaries = new List<object>();

            MonoBehaviour ctrl = FindController(chaCtrl);
            if (ctrl == null)
            {
                throw new InvalidOperationException("MaterialEditorCharaController is not available on this character.");
            }
            if (rawEdits == null || rawEdits.Count == 0 || rawEdits.Count > 24)
            {
                throw new ArgumentException("edits must contain 1..24 entries.");
            }

            ReflectionCache c = EnsureCache(ctrl);
            int curCoord = chaCtrl.fileStatus != null ? chaCtrl.fileStatus.coordinateType : 0;

            var plans = new List<MaterialPlan>(rawEdits.Count);
            for (int i = 0; i < rawEdits.Count; i++)
            {
                var item = rawEdits[i] as Dictionary<string, object>;
                if (item == null) throw new ArgumentException("edits[" + i + "] must be an object.");

                string ot = MiniJson.GetString(item, "object_type", string.Empty).Trim().ToLowerInvariant();
                int otInt = ParseObjectType(ot);

                int slot;
                if (!MiniJson.TryGetInt(item, "slot", out slot) || slot < 0)
                {
                    throw new ArgumentException("edits[" + i + "].slot must be a non-negative integer.");
                }

                string rendererName = MiniJson.GetString(item, "renderer_name", string.Empty).Trim();
                string materialName = MiniJson.GetString(item, "material_name", string.Empty).Trim();
                string propName = MiniJson.GetString(item, "property_name", string.Empty).Trim();
                string kind = MiniJson.GetString(item, "kind", string.Empty).Trim().ToLowerInvariant();

                if (string.IsNullOrEmpty(rendererName) || string.IsNullOrEmpty(materialName) || string.IsNullOrEmpty(propName))
                {
                    throw new ArgumentException("edits[" + i + "] requires renderer_name, material_name, and property_name.");
                }
                string unityPropName = propName.StartsWith("_", StringComparison.Ordinal) ? propName : ("_" + propName);
                string mePropName = propName.StartsWith("_", StringComparison.Ordinal) ? propName.Substring(1) : propName;
                if (kind == "shader")
                {
                    throw new ArgumentException("Use accessory_shader_set for isolated shader changes.");
                }
                if (kind != "color" && kind != "float" && kind != "texture")
                {
                    throw new ArgumentException("edits[" + i + "].kind must be 'color', 'float', or 'texture'.");
                }

                bool allowShared = false;
                object shObj;
                if (item.TryGetValue("allow_shared_material", out shObj) && shObj is bool) allowShared = (bool)shObj;

                bool reset = false;
                object rsObj;
                if (item.TryGetValue("reset", out rsObj) && rsObj is bool) reset = (bool)rsObj;

                GameObject go = ResolveSingleGameObject(chaCtrl, ot, slot);
                if (go == null)
                {
                    throw new ArgumentException("edits[" + i + "]: no GameObject found for " + ot + " slot " + slot + ".");
                }

                Material targetMat;
                List<string> sharingRenderers;
                if (!FindTargetMaterial(go, rendererName, materialName, out targetMat, out sharingRenderers))
                {
                    throw new ArgumentException(
                        "edits[" + i + "]: material '" + materialName + "' not found on renderer '" + rendererName + "' in " + ot + " slot " + slot + ".");
                }

                if (sharingRenderers.Count > 1 && !allowShared)
                {
                    throw new ArgumentException(
                        "edits[" + i + "]: material '" + materialName + "' is shared by multiple renderers (" +
                        string.Join(", ", sharingRenderers.ToArray()) +
                        "). Pass allow_shared_material=true only if you intend to change all of them.");
                }

                if (!targetMat.HasProperty(unityPropName))
                {
                    throw new ArgumentException("edits[" + i + "]: material '" + materialName + "' does not have property '" + unityPropName + "'.");
                }

                Color colorVal = Color.white;
                float floatVal = 0f;
                byte[] texBytes = null;

                if (!reset)
                {
                    if (kind == "color")
                    {
                        string hex = MiniJson.GetString(item, "color", null);
                        if (!TryParseHexColor(hex, out colorVal))
                        {
                            throw new ArgumentException("edits[" + i + "].color must be #RRGGBB or #RRGGBBAA.");
                        }
                    }
                    else if (kind == "float")
                    {
                        double d;
                        if (!MiniJson.TryGetDouble(item, "float_value", out d) || double.IsNaN(d) || double.IsInfinity(d) || d < -1000.0 || d > 1000.0)
                        {
                            throw new ArgumentException("edits[" + i + "].float_value must be a finite number in [-1000, 1000].");
                        }
                        floatVal = (float)d;
                    }
                    else if (kind == "texture")
                    {
                        string inputId = MiniJson.GetString(item, "input_id", null);
                        if (string.IsNullOrEmpty(inputId))
                        {
                            throw new ArgumentException("edits[" + i + "].input_id is required for kind='texture' (or set reset=true).");
                        }
                        texBytes = ReadAndDeleteStagedPng(inputsDir, inputId);
                    }
                }

                plans.Add(new MaterialPlan
                {
                    ObjectTypeName = ot,
                    ObjectTypeInt = otInt,
                    Slot = slot,
                    Go = go,
                    RendererName = rendererName,
                    Material = targetMat,
                    CleanMaterialName = CleanMaterialName(targetMat.name),
                    PropertyName = unityPropName,
                    MePropertyName = mePropName,
                    Kind = kind,
                    Reset = reset,
                    ColorVal = colorVal,
                    FloatVal = floatVal,
                    TexBytes = texBytes
                });
            }

            // Snapshot prior values
            var snapshots = new List<MaterialEditSnapshot>(plans.Count);
            for (int i = 0; i < plans.Count; i++)
            {
                snapshots.Add(CaptureSnapshot(ctrl, c, curCoord, plans[i]));
            }

            // Apply batch with rollback
            int applied = 0;
            try
            {
                for (int i = 0; i < plans.Count; i++)
                {
                    MaterialPlan pl = plans[i];
                    object otEnum = Enum.ToObject(c.ObjectTypeEnum, pl.ObjectTypeInt);
                    if (pl.Kind == "color")
                    {
                        if (pl.Reset)
                        {
                            c.RemoveColor.Invoke(ctrl, new object[] { pl.Slot, otEnum, pl.Material, pl.MePropertyName, pl.Go, true });
                        }
                        else
                        {
                            c.SetColor.Invoke(ctrl, new object[] { pl.Slot, otEnum, pl.Material, pl.MePropertyName, pl.ColorVal, pl.Go, true });
                        }
                    }
                    else if (pl.Kind == "float")
                    {
                        if (pl.Reset)
                        {
                            c.RemoveFloat.Invoke(ctrl, new object[] { pl.Slot, otEnum, pl.Material, pl.MePropertyName, pl.Go, true });
                        }
                        else
                        {
                            c.SetFloat.Invoke(ctrl, new object[] { pl.Slot, otEnum, pl.Material, pl.MePropertyName, pl.FloatVal, pl.Go, true });
                        }
                    }
                    else if (pl.Kind == "texture")
                    {
                        if (pl.Reset)
                        {
                            c.RemoveTexture.Invoke(ctrl, new object[] { pl.Slot, otEnum, pl.Material, pl.MePropertyName, pl.Go, false });
                        }
                        else
                        {
                            c.SetTexture.Invoke(ctrl, new object[] { pl.Slot, otEnum, pl.Material, pl.MePropertyName, pl.TexBytes, pl.Go });
                        }
                    }
                    applied = i + 1;
                }
            }
            catch (Exception)
            {
                try { RestoreSnapshots(chaCtrl, snapshots.GetRange(0, applied)); }
                catch { needsResync = true; }
                throw;
            }

            for (int i = 0; i < plans.Count; i++)
            {
                MaterialPlan pl = plans[i];
                var row = MiniJson.NewObject();
                MiniJson.Add(row, "object_type", pl.ObjectTypeName);
                MiniJson.Add(row, "slot", pl.Slot);
                MiniJson.Add(row, "renderer_name", pl.RendererName);
                MiniJson.Add(row, "material_name", pl.CleanMaterialName);
                MiniJson.Add(row, "property_name", pl.PropertyName);
                MiniJson.Add(row, "kind", pl.Kind);
                MiniJson.Add(row, "reset", pl.Reset);
                if (pl.Kind == "color")
                {
                    MiniJson.Add(row, "after_color", ColorToHex(pl.Material.GetColor(pl.PropertyName)));
                }
                else if (pl.Kind == "float")
                {
                    MiniJson.Add(row, "after_float", pl.Material.GetFloat(pl.PropertyName));
                }
                else if (pl.Kind == "texture")
                {
                    Texture t = pl.Material.GetTexture(pl.PropertyName);
                    MiniJson.Add(row, "after_texture_width", t != null ? t.width : 0);
                    MiniJson.Add(row, "after_texture_height", t != null ? t.height : 0);
                }
                appliedSummaries.Add(row);
            }

            return snapshots;
        }

        public static void RestoreSnapshots(ChaControl chaCtrl, List<MaterialEditSnapshot> snapshots)
        {
            MonoBehaviour ctrl = FindController(chaCtrl);
            if (ctrl == null) throw new InvalidOperationException("MaterialEditorCharaController unavailable.");
            int curCoord = chaCtrl.fileStatus != null ? chaCtrl.fileStatus.coordinateType : 0;
            ReflectionCache c = EnsureCache(ctrl);

            for (int i = snapshots.Count - 1; i >= 0; i--)
            {
                MaterialEditSnapshot s = snapshots[i];
                if ((s.ObjectType == "clothing" || s.ObjectType == "accessory") && curCoord != s.CoordinateType)
                {
                    throw new InvalidOperationException("Cannot revert clothing/accessory material on a different coordinate.");
                }
                GameObject go = ResolveSingleGameObject(chaCtrl, s.ObjectType, s.Slot);
                if (go == null) continue;
                Material mat;
                List<string> sharing;
                if (!FindTargetMaterial(go, s.RendererName, s.MaterialName, out mat, out sharing)) continue;

                object otEnum = Enum.ToObject(c.ObjectTypeEnum, s.ObjectTypeInt);
                string meProp = s.PropertyName.StartsWith("_", StringComparison.Ordinal) ? s.PropertyName.Substring(1) : s.PropertyName;
                if (s.Kind == "color")
                {
                    if (!s.HadExistingOverride) c.RemoveColor.Invoke(ctrl, new object[] { s.Slot, otEnum, mat, meProp, go, true });
                    else c.SetColor.Invoke(ctrl, new object[] { s.Slot, otEnum, mat, meProp, s.PrevColor, go, true });
                }
                else if (s.Kind == "float")
                {
                    if (!s.HadExistingOverride) c.RemoveFloat.Invoke(ctrl, new object[] { s.Slot, otEnum, mat, meProp, go, true });
                    else c.SetFloat.Invoke(ctrl, new object[] { s.Slot, otEnum, mat, meProp, s.PrevFloat, go, true });
                }
                else if (s.Kind == "texture")
                {
                    if (go.GetInstanceID() != s.TextureOwnerId || !mat.HasProperty(s.PropertyName))
                        throw new InvalidOperationException("Material target changed since the texture edit.");
                    if (!s.HadExistingOverride || s.PrevTexBytes == null)
                    {
                        c.RemoveTexture.Invoke(ctrl, new object[] { s.Slot, otEnum, mat, meProp, go, false });
                        // In Koikatsu the last flag is displayMessage, not setProperty.
                        mat.SetTexture(s.PropertyName, s.PrevLiveTexture);
                    }
                    else c.SetTexture.Invoke(ctrl, new object[] { s.Slot, otEnum, mat, meProp, s.PrevTexBytes, go });
                }
            }
        }

        private struct TargetObject
        {
            public string ObjectTypeName;
            public int Slot;
            public GameObject Go;
        }

        private struct MaterialPlan
        {
            public string ObjectTypeName;
            public int ObjectTypeInt;
            public int Slot;
            public GameObject Go;
            public string RendererName;
            public Material Material;
            public string CleanMaterialName;
            public string PropertyName;
            public string MePropertyName;
            public string Kind;
            public bool Reset;
            public Color ColorVal;
            public float FloatVal;
            public byte[] TexBytes;
        }

        private static MaterialEditSnapshot CaptureSnapshot(MonoBehaviour ctrl, ReflectionCache c, int coord, MaterialPlan pl)
        {
            object otEnum = Enum.ToObject(c.ObjectTypeEnum, pl.ObjectTypeInt);
            var snap = new MaterialEditSnapshot
            {
                CoordinateType = coord,
                ObjectType = pl.ObjectTypeName,
                ObjectTypeInt = pl.ObjectTypeInt,
                Slot = pl.Slot,
                RendererName = pl.RendererName,
                MaterialName = pl.CleanMaterialName,
                PropertyName = pl.PropertyName,
                Kind = pl.Kind
            };

            if (pl.Kind == "color")
            {
                object existing = c.GetColor.Invoke(ctrl, new object[] { pl.Slot, otEnum, pl.Material, pl.MePropertyName, pl.Go });
                if (existing != null)
                {
                    snap.HadExistingOverride = true;
                    snap.PrevColor = (Color)existing;
                }
            }
            else if (pl.Kind == "float")
            {
                object existing = c.GetFloat.Invoke(ctrl, new object[] { pl.Slot, otEnum, pl.Material, pl.MePropertyName, pl.Go });
                if (existing != null)
                {
                    snap.HadExistingOverride = true;
                    snap.PrevFloat = (float)existing;
                }
            }
            else if (pl.Kind == "texture")
            {
                snap.PrevLiveTexture = pl.Material.GetTexture(pl.PropertyName);
                snap.TextureOwnerId = pl.Go.GetInstanceID();
                Texture existingTex = c.GetTexture.Invoke(ctrl, new object[] { pl.Slot, otEnum, pl.Material, pl.MePropertyName, pl.Go }) as Texture;
                if (existingTex != null)
                {
                    snap.HadExistingOverride = true;
                    snap.PrevTexBytes = BlitTextureToPng(existingTex);
                }
            }

            return snap;
        }

        private static List<TargetObject> ResolveTargetGameObjects(ChaControl chaCtrl, string objectType, int? slotFilter)
        {
            var list = new List<TargetObject>();
            if (objectType == "clothing" || objectType == "all")
            {
                if (chaCtrl.objClothes != null)
                {
                    for (int i = 0; i < chaCtrl.objClothes.Length; i++)
                    {
                        if (slotFilter.HasValue && slotFilter.Value != i) continue;
                        if (chaCtrl.objClothes[i] != null)
                        {
                            list.Add(new TargetObject { ObjectTypeName = "clothing", Slot = i, Go = chaCtrl.objClothes[i] });
                        }
                    }
                }
            }
            if (objectType == "accessory" || objectType == "all")
            {
                int total = AccessoryAdapter.GetSlotCount(chaCtrl);
                for (int i = 0; i < total; i++)
                {
                    if (slotFilter.HasValue && slotFilter.Value != i) continue;
                    GameObject go = null;
                    try { go = AccessoriesApi.GetAccessoryObject(chaCtrl, i); } catch { }
                    if (go == null && chaCtrl.objAccessory != null && i < chaCtrl.objAccessory.Length) go = chaCtrl.objAccessory[i];
                    if (go != null) list.Add(new TargetObject { ObjectTypeName = "accessory", Slot = i, Go = go });
                }
            }
            if (objectType == "hair" || objectType == "all")
            {
                if (chaCtrl.objHair != null)
                {
                    for (int i = 0; i < chaCtrl.objHair.Length; i++)
                    {
                        if (slotFilter.HasValue && slotFilter.Value != i) continue;
                        if (chaCtrl.objHair[i] != null) list.Add(new TargetObject { ObjectTypeName = "hair", Slot = i, Go = chaCtrl.objHair[i] });
                    }
                }
            }
            if (objectType == "character")
            {
                if (chaCtrl.objBody != null) list.Add(new TargetObject { ObjectTypeName = "character", Slot = 0, Go = chaCtrl.objBody });
                if (chaCtrl.objHead != null) list.Add(new TargetObject { ObjectTypeName = "character", Slot = 0, Go = chaCtrl.objHead });
            }
            return list;
        }

        private static GameObject ResolveSingleGameObject(ChaControl chaCtrl, string objectType, int slot)
        {
            if (objectType == "clothing")
            {
                return chaCtrl.objClothes != null && slot >= 0 && slot < chaCtrl.objClothes.Length ? chaCtrl.objClothes[slot] : null;
            }
            if (objectType == "accessory")
            {
                GameObject go = null;
                try { go = AccessoriesApi.GetAccessoryObject(chaCtrl, slot); } catch { }
                if (go == null && chaCtrl.objAccessory != null && slot >= 0 && slot < chaCtrl.objAccessory.Length) go = chaCtrl.objAccessory[slot];
                return go;
            }
            if (objectType == "hair")
            {
                return chaCtrl.objHair != null && slot >= 0 && slot < chaCtrl.objHair.Length ? chaCtrl.objHair[slot] : null;
            }
            if (objectType == "character")
            {
                return chaCtrl.objBody != null ? chaCtrl.objBody : chaCtrl.objHead;
            }
            return null;
        }

        private static bool FindTargetMaterial(
            GameObject go,
            string rendererName,
            string materialName,
            out Material targetMat,
            out List<string> sharingRenderers)
        {
            targetMat = null;
            sharingRenderers = new List<string>();
            string targetClean = CleanMaterialName(materialName);

            Renderer[] renderers = go.GetComponentsInChildren<Renderer>(true);
            for (int r = 0; r < renderers.Length; r++)
            {
                Renderer rend = renderers[r];
                if (rend == null) continue;
                Material[] mats = rend.sharedMaterials;
                if (mats == null) continue;
                for (int m = 0; m < mats.Length; m++)
                {
                    if (mats[m] == null) continue;
                    string clean = CleanMaterialName(mats[m].name);
                    if (string.Equals(clean, targetClean, StringComparison.Ordinal) ||
                        string.Equals(mats[m].name, materialName, StringComparison.Ordinal))
                    {
                        if (!sharingRenderers.Contains(rend.name)) sharingRenderers.Add(rend.name);
                        if (targetMat == null && string.Equals(rend.name, rendererName, StringComparison.Ordinal))
                        {
                            targetMat = mats[m];
                        }
                    }
                }
            }
            return targetMat != null;
        }

        private static int ParseObjectType(string ot)
        {
            switch (ot)
            {
                case "clothing": return 1;
                case "accessory": return 2;
                case "hair": return 3;
                case "character": return 4;
                default:
                    throw new ArgumentException("object_type must be 'clothing', 'accessory', 'hair', or 'character'.");
            }
        }

        private static string CleanMaterialName(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return string.Empty;
            string s = raw;
            s = s.Replace(" (Instance)", string.Empty);
            return s.Trim();
        }

        private static byte[] ReadAndDeleteStagedPng(string inputsDir, string inputId)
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
            if (!File.Exists(filePath)) throw new ArgumentException("Staged texture PNG not found.");
            try
            {
                var fi = new FileInfo(filePath);
                if (fi.Length <= 0 || fi.Length > MaxInputPngBytes) throw new ArgumentException("Texture PNG exceeds size limit.");
                byte[] bytes = File.ReadAllBytes(filePath);
                if (bytes.Length < PngMagic.Length) throw new ArgumentException("Invalid PNG.");
                for (int i = 0; i < PngMagic.Length; i++) if (bytes[i] != PngMagic[i]) throw new ArgumentException("Invalid PNG header.");
                return bytes;
            }
            finally
            {
                try { File.Delete(filePath); } catch { }
            }
        }

        private static byte[] BlitTextureToPng(Texture src)
        {
            RenderTexture prev = RenderTexture.active;
            RenderTexture rt = null;
            Texture2D copy = null;
            try
            {
                rt = RenderTexture.GetTemporary(src.width, src.height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default);
                Graphics.Blit(src, rt);
                RenderTexture.active = rt;
                copy = new Texture2D(src.width, src.height, TextureFormat.RGBA32, false);
                copy.ReadPixels(new Rect(0f, 0f, src.width, src.height), 0, 0);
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

        private static bool TryParseHexColor(string hex, out Color color)
        {
            color = Color.white;
            if (string.IsNullOrEmpty(hex) || hex[0] != '#') return false;
            if (hex.Length != 7 && hex.Length != 9) return false;
            int r, g, b, a = 255;
            if (!int.TryParse(hex.Substring(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out r)) return false;
            if (!int.TryParse(hex.Substring(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out g)) return false;
            if (!int.TryParse(hex.Substring(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b)) return false;
            if (hex.Length == 9 && !int.TryParse(hex.Substring(7, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out a)) return false;
            color = new Color(r / 255f, g / 255f, b / 255f, a / 255f);
            return true;
        }

        private static string ColorToHex(Color c)
        {
            int r = Mathf.Clamp(Mathf.RoundToInt(c.r * 255f), 0, 255);
            int g = Mathf.Clamp(Mathf.RoundToInt(c.g * 255f), 0, 255);
            int b = Mathf.Clamp(Mathf.RoundToInt(c.b * 255f), 0, 255);
            int a = Mathf.Clamp(Mathf.RoundToInt(c.a * 255f), 0, 255);
            return string.Format(CultureInfo.InvariantCulture, "#{0:X2}{1:X2}{2:X2}{3:X2}", r, g, b, a);
        }
    }
}
