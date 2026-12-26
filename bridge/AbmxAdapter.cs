using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using KKAPI.Chara;
using UnityEngine;

namespace KoikatsuMakerBridge
{
    /// <summary>
    /// Isolated reflection adapter for optional plugin KKABMX (KKABMX.Core.BoneController).
    /// Has ZERO compile-time references to KKABMX.dll so KoikatsuMakerBridge loads cleanly even
    /// if KKABMX is not installed.
    /// </summary>
    internal static class AbmxAdapter
    {
        private const string ControllerTypeName = "KKABMX.Core.BoneController";
        private const int BoneLocationBodyTop = 1;

        internal struct ModifierSnapshot
        {
            public string BoneName;
            public bool ExistedBefore;
            public bool WasCoordinateSpecific;
            public Vector3 Scale;
            public float Length;
            public Vector3 Position;
            public Vector3 Rotation;
        }

        internal struct BoneEditSpec
        {
            public string BoneName;
            public bool Reset;
            public bool HasScale;
            public Vector3 Scale;
            public bool HasLength;
            public float Length;
            public bool HasPosition;
            public Vector3 Position;
            public bool HasRotation;
            public Vector3 Rotation;
        }

        private sealed class ReflectionCache
        {
            public Type ControllerType;
            public Type BoneLocationType;
            public object BodyTopLocation;
            public MethodInfo GetAllPossibleBoneNames;
            public MethodInfo GetAllModifiersByLoc;
            public MethodInfo GetModifierByLoc;
            public MethodInfo GetOrAddModifier;
            public MethodInfo RemoveModifier;
            public PropertyInfo NeedsFullRefresh;
            public PropertyInfo NeedsBaselineUpdate;

            public PropertyInfo ModBoneName;
            public PropertyInfo ModBoneTransform;
            public MethodInfo ModGetModifier;
            public MethodInfo ModIsEmpty;
            public MethodInfo ModIsCoordinateSpecific;
            public MethodInfo ModCanApplyLength;
            public MethodInfo ModReset;
            public MethodInfo ModApply;

            public FieldInfo DataScale;
            public FieldInfo DataLength;
            public FieldInfo DataPosition;
            public FieldInfo DataRotation;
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
            Type locType = asm.GetType("KKABMX.Core.BoneLocation");
            Type modType = asm.GetType("KKABMX.Core.BoneModifier");
            Type dataType = asm.GetType("KKABMX.Core.BoneModifierData");
            if (locType == null || modType == null || dataType == null)
            {
                throw new InvalidOperationException("KKABMX assembly types could not be resolved.");
            }

            var c = new ReflectionCache
            {
                ControllerType = ct,
                BoneLocationType = locType,
                BodyTopLocation = Enum.ToObject(locType, BoneLocationBodyTop),
                GetAllPossibleBoneNames = ct.GetMethod("GetAllPossibleBoneNames", Type.EmptyTypes),
                GetAllModifiersByLoc = ct.GetMethod("GetAllModifiers", new[] { locType }),
                GetModifierByLoc = ct.GetMethod("GetModifier", new[] { typeof(string), locType }),
                GetOrAddModifier = ct.GetMethod("GetOrAddModifier", new[] { typeof(string), locType }),
                RemoveModifier = ct.GetMethod("RemoveModifier", new[] { modType }),
                NeedsFullRefresh = ct.GetProperty("NeedsFullRefresh"),
                NeedsBaselineUpdate = ct.GetProperty("NeedsBaselineUpdate"),

                ModBoneName = modType.GetProperty("BoneName"),
                ModBoneTransform = modType.GetProperty("BoneTransform"),
                ModGetModifier = modType.GetMethod("GetModifier", new[] { typeof(ChaFileDefine.CoordinateType) }),
                ModIsEmpty = modType.GetMethod("IsEmpty", Type.EmptyTypes),
                ModIsCoordinateSpecific = modType.GetMethod("IsCoordinateSpecific", Type.EmptyTypes),
                ModCanApplyLength = modType.GetMethod("CanApplyLength", Type.EmptyTypes),
                ModReset = modType.GetMethod("Reset", Type.EmptyTypes),
                ModApply = modType.GetMethod("Apply"),

                DataScale = dataType.GetField("ScaleModifier"),
                DataLength = dataType.GetField("LengthModifier"),
                DataPosition = dataType.GetField("PositionModifier"),
                DataRotation = dataType.GetField("RotationModifier")
            };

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
                ChaFileDefine.CoordinateType coord = GetCoordType(chaCtrl);
                IEnumerable mods = c.GetAllModifiersByLoc.Invoke(ctrl, new[] { c.BodyTopLocation }) as IEnumerable;
                if (mods == null) return;

                var entries = new List<string>();
                foreach (object mod in mods)
                {
                    if (mod == null) continue;
                    string name = c.ModBoneName.GetValue(mod, null) as string ?? string.Empty;
                    object data = c.ModGetModifier.Invoke(mod, new object[] { coord });
                    if (data == null) continue;
                    Vector3 sc = (Vector3)c.DataScale.GetValue(data);
                    float ln = (float)c.DataLength.GetValue(data);
                    Vector3 pos = (Vector3)c.DataPosition.GetValue(data);
                    Vector3 rot = (Vector3)c.DataRotation.GetValue(data);
                    entries.Add(string.Format(
                        CultureInfo.InvariantCulture,
                        "{0}:{1:R},{2:R},{3:R}|{4:R}|{5:R},{6:R},{7:R}|{8:R},{9:R},{10:R}",
                        name, sc.x, sc.y, sc.z, ln, pos.x, pos.y, pos.z, rot.x, rot.y, rot.z));
                }
                entries.Sort(StringComparer.Ordinal);
                for (int i = 0; i < entries.Count; i++)
                {
                    sb.Append(entries[i]).Append(';');
                }
            }
            catch
            {
            }
        }

        public static List<KeyValuePair<string, object>> ListBones(
            ChaControl chaCtrl,
            string filter,
            string scope,
            bool modifiedOnly,
            int offset,
            int limit)
        {
            MonoBehaviour ctrl = FindController(chaCtrl);
            if (ctrl == null)
            {
                throw new InvalidOperationException("KKABMX BoneController is not available on this character.");
            }

            ReflectionCache c = EnsureCache(ctrl);
            ChaFileDefine.CoordinateType coord = GetCoordType(chaCtrl);

            // Build active modifier map by bone name
            var modMap = new Dictionary<string, object>(StringComparer.Ordinal);
            IEnumerable mods = c.GetAllModifiersByLoc.Invoke(ctrl, new[] { c.BodyTopLocation }) as IEnumerable;
            if (mods != null)
            {
                foreach (object m in mods)
                {
                    if (m == null) continue;
                    string bn = c.ModBoneName.GetValue(m, null) as string;
                    if (!string.IsNullOrEmpty(bn) && !modMap.ContainsKey(bn))
                    {
                        modMap[bn] = m;
                    }
                }
            }

            // Build transform map from character bone hierarchy so we always show live axes & positions
            var tfMap = BuildTransformMap(chaCtrl, scope);

            // Collect candidate bone names
            var allNames = new HashSet<string>(StringComparer.Ordinal);
            if (modifiedOnly)
            {
                foreach (string k in modMap.Keys)
                {
                    if (scope == "all" || tfMap.ContainsKey(k)) allNames.Add(k);
                }
            }
            else if (scope == "head" || scope == "face")
            {
                foreach (string k in tfMap.Keys) allNames.Add(k);
            }
            else
            {
                IEnumerable possible = c.GetAllPossibleBoneNames != null
                    ? c.GetAllPossibleBoneNames.Invoke(ctrl, null) as IEnumerable
                    : null;
                if (possible != null)
                {
                    foreach (object o in possible)
                    {
                        string bn = o as string;
                        if (!string.IsNullOrEmpty(bn)) allNames.Add(bn);
                    }
                }
                foreach (string k in tfMap.Keys) allNames.Add(k);
                foreach (string k in modMap.Keys) allNames.Add(k);
            }

            var filtered = new List<string>();
            string needle = filter ?? string.Empty;
            foreach (string bn in allNames)
            {
                if (needle.Length > 0 && bn.IndexOf(needle, StringComparison.OrdinalIgnoreCase) < 0) continue;
                filtered.Add(bn);
            }
            filtered.Sort(StringComparer.Ordinal);

            int total = filtered.Count;
            var items = new List<object>();
            int end = Math.Min(total, offset + limit);
            for (int i = offset; i < end; i++)
            {
                string bn = filtered[i];
                object mod;
                modMap.TryGetValue(bn, out mod);
                Transform tf;
                tfMap.TryGetValue(bn, out tf);
                if (tf == null && mod != null)
                {
                    tf = c.ModBoneTransform.GetValue(mod, null) as Transform;
                }
                items.Add(DescribeBone(c, bn, tf, mod, coord));
            }

            var resp = MiniJson.NewObject();
            MiniJson.Add(resp, "scope", scope);
            MiniJson.Add(resp, "filter", needle);
            MiniJson.Add(resp, "modified_only", modifiedOnly);
            MiniJson.Add(resp, "coordinate_type", (int)coord);
            MiniJson.Add(resp, "total", total);
            MiniJson.Add(resp, "offset", offset);
            MiniJson.Add(resp, "limit", limit);
            MiniJson.Add(resp, "active_modifier_count", modMap.Count);
            MiniJson.Add(resp, "bones", items);
            return resp;
        }

        public static List<BoneEditSpec> ParseAndValidateEdits(List<object> rawEdits)
        {
            if (rawEdits == null || rawEdits.Count == 0)
            {
                throw new ArgumentException("edits must be a non-empty list.");
            }
            if (rawEdits.Count > 32)
            {
                throw new ArgumentException("bone_edit batch exceeds maximum length (32).");
            }

            var specs = new List<BoneEditSpec>(rawEdits.Count);
            var seen = new HashSet<string>(StringComparer.Ordinal);

            for (int i = 0; i < rawEdits.Count; i++)
            {
                var item = rawEdits[i] as Dictionary<string, object>;
                if (item == null) throw new ArgumentException("edits[" + i + "] must be an object.");

                string boneName = MiniJson.GetString(item, "bone_name", string.Empty).Trim();
                if (string.IsNullOrEmpty(boneName) || boneName.Length > 128)
                {
                    throw new ArgumentException("edits[" + i + "].bone_name must be a non-empty string.");
                }
                if (!seen.Add(boneName))
                {
                    throw new ArgumentException("Duplicate bone_name in batch: " + boneName);
                }

                bool reset = false;
                object resetObj;
                if (item.TryGetValue("reset", out resetObj) && resetObj is bool)
                {
                    reset = (bool)resetObj;
                }

                var spec = new BoneEditSpec { BoneName = boneName, Reset = reset };

                if (!reset)
                {
                    Vector3 v;
                    if (TryReadVec3(item, "scale", 0.2f, 3.0f, out v))
                    {
                        spec.HasScale = true;
                        spec.Scale = v;
                    }
                    if (TryReadVec3(item, "position", -0.5f, 0.5f, out v))
                    {
                        spec.HasPosition = true;
                        spec.Position = v;
                    }
                    if (TryReadVec3(item, "rotation", -180.0f, 180.0f, out v))
                    {
                        spec.HasRotation = true;
                        spec.Rotation = v;
                    }
                    double len;
                    if (item.ContainsKey("length") && item["length"] != null)
                    {
                        if (!MiniJson.TryGetDouble(item, "length", out len) ||
                            double.IsNaN(len) || double.IsInfinity(len) ||
                            len < 0.2 || len > 3.0)
                        {
                            throw new ArgumentException("edits[" + i + "].length must be finite in [0.2, 3.0].");
                        }
                        spec.HasLength = true;
                        spec.Length = (float)len;
                    }

                    if (!spec.HasScale && !spec.HasLength && !spec.HasPosition && !spec.HasRotation)
                    {
                        throw new ArgumentException(
                            "edits[" + i + "] must specify at least one of scale, length, position, rotation, or reset=true.");
                    }
                }

                specs.Add(spec);
            }

            return specs;
        }

        public static List<ModifierSnapshot> ApplyEdits(
            ChaControl chaCtrl,
            List<BoneEditSpec> specs,
            out bool needsResync)
        {
            needsResync = false;
            MonoBehaviour ctrl = FindController(chaCtrl);
            if (ctrl == null)
            {
                throw new InvalidOperationException("KKABMX BoneController is not available on this character.");
            }

            ReflectionCache c = EnsureCache(ctrl);
            ChaFileDefine.CoordinateType coord = GetCoordType(chaCtrl);
            var tfMap = BuildTransformMap(chaCtrl, "all");

            // Validate every target bone actually exists on the character before mutating anything.
            var snapshots = new List<ModifierSnapshot>(specs.Count);
            for (int i = 0; i < specs.Count; i++)
            {
                string bn = specs[i].BoneName;
                object existing = c.GetModifierByLoc.Invoke(ctrl, new[] { (object)bn, c.BodyTopLocation });
                Transform tf;
                tfMap.TryGetValue(bn, out tf);
                if (tf == null && existing != null)
                {
                    tf = c.ModBoneTransform.GetValue(existing, null) as Transform;
                }
                if (tf == null && existing == null)
                {
                    throw new ArgumentException("Bone '" + bn + "' was not found on this character. Call bone_list first.");
                }

                var snap = new ModifierSnapshot
                {
                    BoneName = bn,
                    ExistedBefore = existing != null,
                    WasCoordinateSpecific = existing != null && (bool)c.ModIsCoordinateSpecific.Invoke(existing, null),
                    Scale = Vector3.one,
                    Length = 1f,
                    Position = Vector3.zero,
                    Rotation = Vector3.zero
                };
                if (existing != null)
                {
                    object data = c.ModGetModifier.Invoke(existing, new object[] { coord });
                    if (data != null)
                    {
                        snap.Scale = (Vector3)c.DataScale.GetValue(data);
                        snap.Length = (float)c.DataLength.GetValue(data);
                        snap.Position = (Vector3)c.DataPosition.GetValue(data);
                        snap.Rotation = (Vector3)c.DataRotation.GetValue(data);
                    }
                }
                snapshots.Add(snap);
            }

            int applied = 0;
            try
            {
                for (int i = 0; i < specs.Count; i++)
                {
                    BoneEditSpec s = specs[i];
                    if (s.Reset)
                    {
                        object existing = c.GetModifierByLoc.Invoke(ctrl, new[] { (object)s.BoneName, c.BodyTopLocation });
                        if (existing != null)
                        {
                            c.RemoveModifier.Invoke(ctrl, new[] { existing });
                        }
                    }
                    else
                    {
                        object mod = c.GetOrAddModifier.Invoke(ctrl, new[] { (object)s.BoneName, c.BodyTopLocation });
                        if (mod == null)
                        {
                            throw new InvalidOperationException("KKABMX failed to create modifier for bone '" + s.BoneName + "'.");
                        }
                        object data = c.ModGetModifier.Invoke(mod, new object[] { coord });
                        if (data == null)
                        {
                            throw new InvalidOperationException("KKABMX modifier data is null for bone '" + s.BoneName + "'.");
                        }

                        if (s.HasScale) c.DataScale.SetValue(data, s.Scale);
                        if (s.HasLength) c.DataLength.SetValue(data, s.Length);
                        if (s.HasPosition) c.DataPosition.SetValue(data, s.Position);
                        if (s.HasRotation) c.DataRotation.SetValue(data, s.Rotation);
                    }
                    applied = i + 1;
                }

                TriggerRefresh(chaCtrl, ctrl, c);
            }
            catch (Exception)
            {
                try
                {
                    RestoreSnapshots(chaCtrl, snapshots.GetRange(0, applied));
                }
                catch
                {
                    needsResync = true;
                }
                throw;
            }

            return snapshots;
        }

        public static void RestoreSnapshots(ChaControl chaCtrl, List<ModifierSnapshot> snapshots)
        {
            MonoBehaviour ctrl = FindController(chaCtrl);
            if (ctrl == null)
            {
                throw new InvalidOperationException("KKABMX BoneController is not available on this character.");
            }
            ReflectionCache c = EnsureCache(ctrl);
            ChaFileDefine.CoordinateType coord = GetCoordType(chaCtrl);

            for (int i = snapshots.Count - 1; i >= 0; i--)
            {
                ModifierSnapshot snap = snapshots[i];
                object existing = c.GetModifierByLoc.Invoke(ctrl, new[] { (object)snap.BoneName, c.BodyTopLocation });
                if (!snap.ExistedBefore)
                {
                    if (existing != null)
                    {
                        c.RemoveModifier.Invoke(ctrl, new[] { existing });
                    }
                }
                else
                {
                    object mod = existing ?? c.GetOrAddModifier.Invoke(ctrl, new[] { (object)snap.BoneName, c.BodyTopLocation });
                    object data = c.ModGetModifier.Invoke(mod, new object[] { coord });
                    c.DataScale.SetValue(data, snap.Scale);
                    c.DataLength.SetValue(data, snap.Length);
                    c.DataPosition.SetValue(data, snap.Position);
                    c.DataRotation.SetValue(data, snap.Rotation);
                }
            }

            TriggerRefresh(chaCtrl, ctrl, c);
        }

        public static List<object> ReadPostApplySummary(ChaControl chaCtrl, List<ModifierSnapshot> snapshots)
        {
            MonoBehaviour ctrl = FindController(chaCtrl);
            ReflectionCache c = EnsureCache(ctrl);
            ChaFileDefine.CoordinateType coord = GetCoordType(chaCtrl);
            var tfMap = BuildTransformMap(chaCtrl, "all");

            var list = new List<object>(snapshots.Count);
            for (int i = 0; i < snapshots.Count; i++)
            {
                ModifierSnapshot snap = snapshots[i];
                object mod = c.GetModifierByLoc.Invoke(ctrl, new[] { (object)snap.BoneName, c.BodyTopLocation });
                Transform tf;
                tfMap.TryGetValue(snap.BoneName, out tf);
                if (tf == null && mod != null)
                {
                    tf = c.ModBoneTransform.GetValue(mod, null) as Transform;
                }

                var row = DescribeBone(c, snap.BoneName, tf, mod, coord);
                var beforeObj = MiniJson.NewObject();
                MiniJson.Add(beforeObj, "existed", snap.ExistedBefore);
                MiniJson.Add(beforeObj, "scale", Vec3(snap.Scale));
                MiniJson.Add(beforeObj, "length", snap.Length);
                MiniJson.Add(beforeObj, "position", Vec3(snap.Position));
                MiniJson.Add(beforeObj, "rotation", Vec3(snap.Rotation));
                MiniJson.Add(row, "before_modifier", beforeObj);
                list.Add(row);
            }
            return list;
        }

        private static void TriggerRefresh(ChaControl chaCtrl, MonoBehaviour ctrl, ReflectionCache c)
        {
            if (c.NeedsFullRefresh != null && c.NeedsFullRefresh.CanWrite)
            {
                c.NeedsFullRefresh.SetValue(ctrl, true, null);
            }
            chaCtrl.updateShapeFace = true;
            chaCtrl.updateShapeBody = true;
        }

        private static List<KeyValuePair<string, object>> DescribeBone(
            ReflectionCache c,
            string boneName,
            Transform tf,
            object mod,
            ChaFileDefine.CoordinateType coord)
        {
            var o = MiniJson.NewObject();
            MiniJson.Add(o, "bone_name", boneName);
            MiniJson.Add(o, "parent_name", tf != null && tf.parent != null ? tf.parent.name : null);
            MiniJson.Add(o, "has_transform", tf != null);
            if (tf != null)
            {
                MiniJson.Add(o, "world_position", Vec3(tf.position));
                MiniJson.Add(o, "local_position", Vec3(tf.localPosition));
                MiniJson.Add(o, "local_euler", Vec3(tf.localEulerAngles));
                MiniJson.Add(o, "local_scale", Vec3(tf.localScale));
                var axes = MiniJson.NewObject();
                MiniJson.Add(axes, "right", Vec3(tf.right));
                MiniJson.Add(axes, "up", Vec3(tf.up));
                MiniJson.Add(axes, "forward", Vec3(tf.forward));
                MiniJson.Add(o, "world_axes", axes);
            }

            bool hasMod = mod != null;
            MiniJson.Add(o, "has_modifier", hasMod);
            if (hasMod)
            {
                MiniJson.Add(o, "coordinate_specific", (bool)c.ModIsCoordinateSpecific.Invoke(mod, null));
                MiniJson.Add(o, "can_apply_length", (bool)c.ModCanApplyLength.Invoke(mod, null));
                object data = c.ModGetModifier.Invoke(mod, new object[] { coord });
                if (data != null)
                {
                    var mObj = MiniJson.NewObject();
                    MiniJson.Add(mObj, "scale", Vec3((Vector3)c.DataScale.GetValue(data)));
                    MiniJson.Add(mObj, "length", (float)c.DataLength.GetValue(data));
                    MiniJson.Add(mObj, "position", Vec3((Vector3)c.DataPosition.GetValue(data)));
                    MiniJson.Add(mObj, "rotation", Vec3((Vector3)c.DataRotation.GetValue(data)));
                    MiniJson.Add(o, "modifier", mObj);
                }
                else
                {
                    MiniJson.Add(o, "modifier", null);
                }
            }
            else
            {
                var defObj = MiniJson.NewObject();
                MiniJson.Add(defObj, "scale", Vec3(Vector3.one));
                MiniJson.Add(defObj, "length", 1f);
                MiniJson.Add(defObj, "position", Vec3(Vector3.zero));
                MiniJson.Add(defObj, "rotation", Vec3(Vector3.zero));
                MiniJson.Add(o, "modifier", defObj);
            }
            return o;
        }

        private static Dictionary<string, Transform> BuildTransformMap(ChaControl chaCtrl, string scope)
        {
            var map = new Dictionary<string, Transform>(StringComparer.Ordinal);
            GameObject root = null;
            if (scope == "head" || scope == "face")
            {
                root = chaCtrl.objHeadBone != null ? chaCtrl.objHeadBone : chaCtrl.objHead;
            }
            if (root == null)
            {
                root = chaCtrl.objBodyBone != null ? chaCtrl.objBodyBone : chaCtrl.objTop;
            }
            if (root == null) return map;

            Transform[] transforms = root.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < transforms.Length; i++)
            {
                Transform t = transforms[i];
                if (t == null || string.IsNullOrEmpty(t.name)) continue;
                if (scope == "face" &&
                    t.name.IndexOf("Face", StringComparison.OrdinalIgnoreCase) < 0 &&
                    t.name.IndexOf("Chin", StringComparison.OrdinalIgnoreCase) < 0 &&
                    t.name.IndexOf("Cheek", StringComparison.OrdinalIgnoreCase) < 0 &&
                    t.name.IndexOf("Eye", StringComparison.OrdinalIgnoreCase) < 0 &&
                    t.name.IndexOf("Mouth", StringComparison.OrdinalIgnoreCase) < 0 &&
                    t.name.IndexOf("Nose", StringComparison.OrdinalIgnoreCase) < 0 &&
                    t.name.IndexOf("Ear", StringComparison.OrdinalIgnoreCase) < 0 &&
                    t.name.IndexOf("Head", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }
                if (!map.ContainsKey(t.name))
                {
                    map[t.name] = t;
                }
            }
            return map;
        }

        private static bool TryReadVec3(
            Dictionary<string, object> item,
            string key,
            float minVal,
            float maxVal,
            out Vector3 result)
        {
            result = Vector3.zero;
            object raw;
            if (!item.TryGetValue(key, out raw) || raw == null) return false;
            var arr = raw as List<object>;
            if (arr == null || arr.Count != 3)
            {
                throw new ArgumentException(key + " must be a 3-element number array [x, y, z].");
            }
            float[] vals = new float[3];
            for (int i = 0; i < 3; i++)
            {
                double d;
                if (!TryAsDouble(arr[i], out d) || double.IsNaN(d) || double.IsInfinity(d) || d < minVal || d > maxVal)
                {
                    throw new ArgumentException(
                        key + "[" + i + "] must be finite in [" +
                        minVal.ToString(CultureInfo.InvariantCulture) + ", " +
                        maxVal.ToString(CultureInfo.InvariantCulture) + "].");
                }
                vals[i] = (float)d;
            }
            result = new Vector3(vals[0], vals[1], vals[2]);
            return true;
        }

        private static bool TryAsDouble(object val, out double d)
        {
            d = 0.0;
            if (val is double) { d = (double)val; return true; }
            if (val is long) { d = (long)val; return true; }
            if (val is int) { d = (int)val; return true; }
            if (val is float) { d = (float)val; return true; }
            return false;
        }

        private static ChaFileDefine.CoordinateType GetCoordType(ChaControl chaCtrl)
        {
            if (chaCtrl != null && chaCtrl.fileStatus != null)
            {
                return (ChaFileDefine.CoordinateType)chaCtrl.fileStatus.coordinateType;
            }
            return (ChaFileDefine.CoordinateType)0;
        }

        private static List<object> Vec3(Vector3 v)
        {
            return new List<object> { v.x, v.y, v.z };
        }
    }
}
