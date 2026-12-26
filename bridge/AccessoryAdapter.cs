using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using BepInEx;
using BepInEx.Bootstrap;
using ChaCustom;
using KKAPI.Maker;
using UnityEngine;

namespace KoikatsuMakerBridge
{
    /// <summary>
    /// Transactional accessory kitbashing adapter (add, duplicate with mirror, transform with
    /// non-uniform XYZ scale & built-in parent bone re-attachment, remove, and revert).
    /// MoreAccessories slot expansion (>20 slots) is isolated via reflection with ZERO
    /// compile-time references to MoreAccessories.dll.
    /// </summary>
    internal static class AccessoryAdapter
    {
        private const string MoreAccessoriesGuid = "com.joan6694.illusionplugins.moreaccessories";
        private const int MaxBatchSize = 20;
        private const int MaxSlotsToAddPerRequest = 20;

        internal struct SlotSnapshot
        {
            public int Slot;
            public int Type;
            public int Id;
            public string ParentKey;
            public Vector3[,] AddMove;
            public Color[] Colors;
            public int HideCategory;
            public bool NoShake;
        }

        private sealed class MoreAccCache
        {
            public Type AccessoriesType;
            public Type MoreAccPluginType;
            public MethodInfo AddSlotMethod;
            public PropertyInfo AddInProgressProp;
            public MethodInfo ManuallyUpdateUiMethod;
            public MethodInfo ArraySyncMethod;
        }

        private static MoreAccCache _moreAcc;
        private static bool _moreAccProbed;

        private static readonly HashSet<string> BuiltinParentKeys = BuildBuiltinParentKeySet();

        private static HashSet<string> BuildBuiltinParentKeySet()
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            string[] names = Enum.GetNames(typeof(ChaAccessoryDefine.AccessoryParentKey));
            for (int i = 0; i < names.Length; i++)
            {
                if (!string.Equals(names[i], "none", StringComparison.OrdinalIgnoreCase))
                {
                    set.Add(names[i]);
                }
            }
            return set;
        }

        private static MoreAccCache GetMoreAccessories()
        {
            if (_moreAccProbed) return _moreAcc;
            _moreAccProbed = true;
            try
            {
                PluginInfo info;
                if (Chainloader.PluginInfos == null || !Chainloader.PluginInfos.TryGetValue(MoreAccessoriesGuid, out info) || info == null || info.Instance == null)
                {
                    return null;
                }
                Assembly asm = info.Instance.GetType().Assembly;
                Type accType = asm.GetType("MoreAccessoriesKOI.Accessories");
                Type pluginType = asm.GetType("MoreAccessoriesKOI.MoreAccessories");
                if (accType == null || pluginType == null) return null;

                _moreAcc = new MoreAccCache
                {
                    AccessoriesType = accType,
                    MoreAccPluginType = pluginType,
                    AddSlotMethod = accType.GetMethod("AddSlot", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(int) }, null),
                    AddInProgressProp = accType.GetProperty("AddInProgress", BindingFlags.Public | BindingFlags.Static),
                    ManuallyUpdateUiMethod = pluginType.GetMethod("ManuallyUpdateUI", BindingFlags.Public | BindingFlags.Static),
                    ArraySyncMethod = pluginType.GetMethod("ArraySync", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(ChaControl) }, null)
                };
            }
            catch
            {
                _moreAcc = null;
            }
            return _moreAcc;
        }

        public static bool IsMoreAccessoriesAddInProgress()
        {
            MoreAccCache m = GetMoreAccessories();
            if (m == null || m.AddInProgressProp == null) return false;
            try
            {
                return (bool)m.AddInProgressProp.GetValue(null, null);
            }
            catch
            {
                return false;
            }
        }

        public static bool CanAddMoreSlots()
        {
            MoreAccCache m = GetMoreAccessories();
            return m != null && m.AddSlotMethod != null;
        }

        public static int GetSlotCount(ChaControl chaCtrl)
        {
            try
            {
                int n = AccessoriesApi.GetMakerAccessoryCount();
                if (n > 0) return n;
            }
            catch
            {
            }
            if (chaCtrl != null && chaCtrl.nowCoordinate != null && chaCtrl.nowCoordinate.accessory != null && chaCtrl.nowCoordinate.accessory.parts != null)
            {
                return chaCtrl.nowCoordinate.accessory.parts.Length;
            }
            return 0;
        }

        public static ChaFileAccessory.PartsInfo GetPart(ChaControl chaCtrl, int slot)
        {
            if (slot < 0) return null;
            try
            {
#pragma warning disable 612
                ChaFileAccessory.PartsInfo p = AccessoriesApi.GetPartsInfo(slot);
#pragma warning restore 612
                if (p != null) return p;
            }
            catch
            {
            }
            if (chaCtrl != null && chaCtrl.nowCoordinate != null && chaCtrl.nowCoordinate.accessory != null && chaCtrl.nowCoordinate.accessory.parts != null)
            {
                var parts = chaCtrl.nowCoordinate.accessory.parts;
                if (slot < parts.Length) return parts[slot];
            }
            return null;
        }

        public static bool IsValidBuiltinParentKey(string parentKey)
        {
            return !string.IsNullOrEmpty(parentKey) && BuiltinParentKeys.Contains(parentKey);
        }

        public static string MirrorParentKey(string parentKey)
        {
            if (string.IsNullOrEmpty(parentKey)) return parentKey;
            if (string.Equals(parentKey, "a_n_hair_pin", StringComparison.Ordinal)) return "a_n_hair_pin_R";
            if (string.Equals(parentKey, "a_n_hair_pin_R", StringComparison.Ordinal)) return "a_n_hair_pin";
            if (parentKey.EndsWith("_L", StringComparison.Ordinal))
            {
                string cand = parentKey.Substring(0, parentKey.Length - 2) + "_R";
                if (BuiltinParentKeys.Contains(cand)) return cand;
            }
            else if (parentKey.EndsWith("_R", StringComparison.Ordinal))
            {
                string cand = parentKey.Substring(0, parentKey.Length - 2) + "_L";
                if (BuiltinParentKeys.Contains(cand)) return cand;
            }
            return parentKey;
        }

        public static List<object> DescribeAllEquipped(ChaControl chaCtrl)
        {
            var list = new List<object>();
            int total = GetSlotCount(chaCtrl);
            for (int i = 0; i < total; i++)
            {
                ChaFileAccessory.PartsInfo p = GetPart(chaCtrl, i);
                if (p != null && p.type != 120)
                {
                    list.Add(DescribeSlot(chaCtrl, i, p));
                }
            }
            return list;
        }

        public static List<KeyValuePair<string, object>> DescribeSlot(ChaControl chaCtrl, int slot, ChaFileAccessory.PartsInfo p)
        {
            var o = MiniJson.NewObject();
            MiniJson.Add(o, "slot", slot);
            if (p == null || p.type == 120)
            {
                MiniJson.Add(o, "occupied", false);
                MiniJson.Add(o, "type", 120);
                return o;
            }

            string source;
            string guid;
            int origId;
            string assetId = AssetCatalogAdapter.BuildPermanentAssetId(p.type, p.id, out source, out guid, out origId);
            string name = string.Empty;
            if (chaCtrl != null && chaCtrl.lstCtrl != null)
            {
                ListInfoBase info = chaCtrl.lstCtrl.GetListInfo((ChaListDefine.CategoryNo)p.type, p.id);
                if (info != null) name = info.Name ?? string.Empty;
            }

            MiniJson.Add(o, "occupied", true);
            MiniJson.Add(o, "type", p.type);
            MiniJson.Add(o, "category_name", AssetCatalogAdapter.CategoryName(p.type));
            MiniJson.Add(o, "asset_id", assetId);
            MiniJson.Add(o, "source", source);
            MiniJson.Add(o, "source_guid", guid);
            MiniJson.Add(o, "original_id", origId);
            MiniJson.Add(o, "name", name);
            MiniJson.Add(o, "parent_key", p.parentKey ?? string.Empty);
            MiniJson.Add(o, "parent_type", IsValidBuiltinParentKey(p.parentKey) ? "builtin" : "other");
            MiniJson.Add(o, "no_shake", p.noShake);

            if (p.addMove != null && p.addMove.GetLength(0) >= 2 && p.addMove.GetLength(1) >= 3)
            {
                MiniJson.Add(o, "pos", Vec3(p.addMove[0, 0]));
                MiniJson.Add(o, "rot", Vec3(p.addMove[0, 1]));
                MiniJson.Add(o, "scl", Vec3(p.addMove[0, 2]));
                MiniJson.Add(o, "pos2", Vec3(p.addMove[1, 0]));
                MiniJson.Add(o, "rot2", Vec3(p.addMove[1, 1]));
                MiniJson.Add(o, "scl2", Vec3(p.addMove[1, 2]));
            }

            var cols = new List<object>();
            if (p.color != null)
            {
                for (int i = 0; i < p.color.Length; i++)
                {
                    cols.Add(ColorToHex(p.color[i]));
                }
            }
            MiniJson.Add(o, "colors", cols);

            GameObject accObj = null;
            try { accObj = AccessoriesApi.GetAccessoryObject(chaCtrl, slot); } catch { }
            if (accObj == null && chaCtrl != null && chaCtrl.objAccessory != null && slot < chaCtrl.objAccessory.Length)
            {
                accObj = chaCtrl.objAccessory[slot];
            }
            if (accObj != null)
            {
                Transform tf = accObj.transform;
                MiniJson.Add(o, "world_position", Vec3(tf.position));
                MiniJson.Add(o, "parent_transform", tf.parent != null ? tf.parent.name : null);
                bool underHead = chaCtrl != null && chaCtrl.objHeadBone != null && tf.IsChildOf(chaCtrl.objHeadBone.transform);
                MiniJson.Add(o, "attached_to_head_hierarchy", underHead);
            }
            else
            {
                MiniJson.Add(o, "world_position", null);
                MiniJson.Add(o, "parent_transform", null);
                MiniJson.Add(o, "attached_to_head_hierarchy", false);
            }

            return o;
        }

        public static int PrepareAdditionalSlotsIfNeeded(
            ChaControl chaCtrl,
            int requiredSlotCount,
            bool allowAddSlot)
        {
            int currentCount = GetSlotCount(chaCtrl);
            if (requiredSlotCount <= currentCount) return 0;

            if (!allowAddSlot)
            {
                throw new ArgumentException(
                    "Need slot count " + requiredSlotCount + " but only " + currentCount +
                    " slots exist. Pass allow_add_slot=true to expand slots via MoreAccessories.");
            }

            MoreAccCache m = GetMoreAccessories();
            if (m == null || m.AddSlotMethod == null)
            {
                throw new InvalidOperationException("MoreAccessories.AddSlot is not available to expand beyond " + currentCount + " slots.");
            }
            if (IsMoreAccessoriesAddInProgress())
            {
                throw new InvalidOperationException("MoreAccessories slot addition is already in progress.");
            }

            int toAdd = requiredSlotCount - currentCount;
            if (toAdd > MaxSlotsToAddPerRequest)
            {
                throw new ArgumentException("Requested adding " + toAdd + " slots (max " + MaxSlotsToAddPerRequest + " per call).");
            }

            m.AddSlotMethod.Invoke(null, new object[] { toAdd });
            return toAdd;
        }

        public static List<SlotSnapshot> ExecuteAddBatch(
            ChaControl chaCtrl,
            CustomBase customBase,
            List<object> rawItems,
            bool allowAddSlot,
            out List<int> affectedSlots,
            out int addedSlotCount,
            out bool needsResync)
        {
            needsResync = false;
            affectedSlots = new List<int>();
            addedSlotCount = 0;

            if (rawItems == null || rawItems.Count == 0 || rawItems.Count > MaxBatchSize)
            {
                throw new ArgumentException("items must contain 1.." + MaxBatchSize + " entries.");
            }

            // Phase 1: pre-validate every item and plan slot assignments
            int existingCount = GetSlotCount(chaCtrl);
            var usedSlots = new HashSet<int>();
            var emptySlots = new Queue<int>();
            for (int i = 0; i < existingCount; i++)
            {
                ChaFileAccessory.PartsInfo p = GetPart(chaCtrl, i);
                if (p == null || p.type == 120) emptySlots.Enqueue(i);
            }

            int maxPlannedSlot = existingCount - 1;
            var planned = new List<AddPlan>(rawItems.Count);

            for (int i = 0; i < rawItems.Count; i++)
            {
                var item = rawItems[i] as Dictionary<string, object>;
                if (item == null) throw new ArgumentException("items[" + i + "] must be an object.");

                string assetId = MiniJson.GetString(item, "asset_id", string.Empty);
                AssetCatalogAdapter.ResolvedAsset asset;
                string err;
                if (!AssetCatalogAdapter.TryResolveAssetId(chaCtrl, assetId, out asset, out err))
                {
                    throw new ArgumentException("items[" + i + "]: " + err);
                }
                if (asset.Category < 121 || asset.Category > 130)
                {
                    throw new ArgumentException("items[" + i + "]: asset category " + asset.Category + " is not an accessory (121..130).");
                }

                string parentKey = MiniJson.GetString(item, "parent_key", null);
                if (string.IsNullOrEmpty(parentKey))
                {
                    parentKey = !string.IsNullOrEmpty(asset.DefaultParent) ? asset.DefaultParent : "a_n_headtop";
                }
                if (!IsValidBuiltinParentKey(parentKey))
                {
                    throw new ArgumentException(
                        "items[" + i + "]: parent_key '" + parentKey + "' is not a supported built-in AccessoryParentKey.");
                }

                int slot;
                if (item.ContainsKey("slot") && item["slot"] != null)
                {
                    if (!MiniJson.TryGetInt(item, "slot", out slot) || slot < 0 || slot > 200)
                    {
                        throw new ArgumentException("items[" + i + "].slot must be a valid slot index.");
                    }
                    if (!usedSlots.Add(slot))
                    {
                        throw new ArgumentException("Duplicate target slot in batch: " + slot);
                    }
                    if (slot < existingCount)
                    {
                        ChaFileAccessory.PartsInfo cur = GetPart(chaCtrl, slot);
                        if (cur != null && cur.type != 120)
                        {
                            throw new ArgumentException("Target slot " + slot + " is already occupied. Remove it first or choose an empty slot.");
                        }
                    }
                }
                else
                {
                    slot = -1;
                    while (emptySlots.Count > 0)
                    {
                        int cand = emptySlots.Dequeue();
                        if (usedSlots.Add(cand)) { slot = cand; break; }
                    }
                    if (slot < 0)
                    {
                        slot = Math.Max(existingCount, maxPlannedSlot + 1);
                        usedSlots.Add(slot);
                    }
                }

                if (slot > maxPlannedSlot) maxPlannedSlot = slot;

                TransformPatch patch = ParseTransformPatch(item, "items[" + i + "]");
                planned.Add(new AddPlan
                {
                    Slot = slot,
                    Asset = asset,
                    ParentKey = parentKey,
                    Patch = patch
                });
            }

            // Expand slots via MoreAccessories if needed
            addedSlotCount = PrepareAdditionalSlotsIfNeeded(chaCtrl, maxPlannedSlot + 1, allowAddSlot);

            // Snapshot prior states
            var snapshots = new List<SlotSnapshot>(planned.Count);
            for (int i = 0; i < planned.Count; i++)
            {
                snapshots.Add(CaptureSlotSnapshot(chaCtrl, planned[i].Slot));
            }

            // Phase 2: apply batch with rollback on failure
            int applied = 0;
            try
            {
                for (int i = 0; i < planned.Count; i++)
                {
                    AddPlan pl = planned[i];
                    chaCtrl.ChangeAccessory(pl.Slot, pl.Asset.Category, pl.Asset.LocalId, pl.ParentKey, true);
                    ApplyTransformPatch(chaCtrl, pl.Slot, pl.Patch);
                    affectedSlots.Add(pl.Slot);
                    applied = i + 1;
                }
                SyncAccessoryUi(chaCtrl, customBase, affectedSlots);
            }
            catch (Exception)
            {
                try
                {
                    RestoreSnapshots(chaCtrl, customBase, snapshots.GetRange(0, applied));
                }
                catch
                {
                    needsResync = true;
                }
                throw;
            }

            return snapshots;
        }

        public static List<SlotSnapshot> ExecuteDuplicateBatch(
            ChaControl chaCtrl,
            CustomBase customBase,
            List<object> rawItems,
            bool allowAddSlot,
            out List<int> affectedSlots,
            out int addedSlotCount,
            out bool needsResync)
        {
            needsResync = false;
            affectedSlots = new List<int>();
            addedSlotCount = 0;

            if (rawItems == null || rawItems.Count == 0 || rawItems.Count > MaxBatchSize)
            {
                throw new ArgumentException("items must contain 1.." + MaxBatchSize + " entries.");
            }

            int existingCount = GetSlotCount(chaCtrl);
            var usedTargets = new HashSet<int>();
            var emptySlots = new Queue<int>();
            for (int i = 0; i < existingCount; i++)
            {
                ChaFileAccessory.PartsInfo p = GetPart(chaCtrl, i);
                if (p == null || p.type == 120) emptySlots.Enqueue(i);
            }

            int maxPlannedSlot = existingCount - 1;
            var planned = new List<DupPlan>(rawItems.Count);

            for (int i = 0; i < rawItems.Count; i++)
            {
                var item = rawItems[i] as Dictionary<string, object>;
                if (item == null) throw new ArgumentException("items[" + i + "] must be an object.");

                int srcSlot;
                if (!MiniJson.TryGetInt(item, "source_slot", out srcSlot) || srcSlot < 0 || srcSlot >= existingCount)
                {
                    throw new ArgumentException("items[" + i + "].source_slot is invalid.");
                }
                ChaFileAccessory.PartsInfo srcPart = GetPart(chaCtrl, srcSlot);
                if (srcPart == null || srcPart.type == 120)
                {
                    throw new ArgumentException("items[" + i + "].source_slot " + srcSlot + " is empty.");
                }

                bool mirror = false;
                object mObj;
                if (item.TryGetValue("mirror", out mObj) && mObj is bool) mirror = (bool)mObj;

                string overrideParent = MiniJson.GetString(item, "parent_key", null);
                string finalParent;
                if (!string.IsNullOrEmpty(overrideParent))
                {
                    if (!IsValidBuiltinParentKey(overrideParent))
                    {
                        throw new ArgumentException("items[" + i + "].parent_key is not a built-in AccessoryParentKey.");
                    }
                    finalParent = overrideParent;
                }
                else
                {
                    finalParent = mirror ? MirrorParentKey(srcPart.parentKey) : srcPart.parentKey;
                }

                int dstSlot;
                if (item.ContainsKey("target_slot") && item["target_slot"] != null)
                {
                    if (!MiniJson.TryGetInt(item, "target_slot", out dstSlot) || dstSlot < 0 || dstSlot > 200)
                    {
                        throw new ArgumentException("items[" + i + "].target_slot is invalid.");
                    }
                    if (!usedTargets.Add(dstSlot))
                    {
                        throw new ArgumentException("Duplicate target_slot in batch: " + dstSlot);
                    }
                    if (dstSlot < existingCount)
                    {
                        ChaFileAccessory.PartsInfo existingDst = GetPart(chaCtrl, dstSlot);
                        if (existingDst != null && existingDst.type != 120)
                        {
                            throw new ArgumentException("target_slot " + dstSlot + " is already occupied.");
                        }
                    }
                }
                else
                {
                    dstSlot = -1;
                    while (emptySlots.Count > 0)
                    {
                        int cand = emptySlots.Dequeue();
                        if (usedTargets.Add(cand)) { dstSlot = cand; break; }
                    }
                    if (dstSlot < 0)
                    {
                        dstSlot = Math.Max(existingCount, maxPlannedSlot + 1);
                        usedTargets.Add(dstSlot);
                    }
                }
                if (dstSlot > maxPlannedSlot) maxPlannedSlot = dstSlot;

                Vector3 posOff = Vector3.zero;
                bool hasPosOff = TryReadVec3(item, "pos_offset", -100f, 100f, out posOff);
                Vector3 rotOff = Vector3.zero;
                bool hasRotOff = TryReadVec3(item, "rot_offset", -360f, 360f, out rotOff);
                TransformPatch patch = ParseTransformPatch(item, "items[" + i + "]");

                planned.Add(new DupPlan
                {
                    SourceSnapshot = CaptureSlotSnapshot(chaCtrl, srcSlot),
                    TargetSlot = dstSlot,
                    Mirror = mirror,
                    ParentKey = finalParent,
                    HasPosOffset = hasPosOff,
                    PosOffset = posOff,
                    HasRotOffset = hasRotOff,
                    RotOffset = rotOff,
                    Patch = patch
                });
            }

            addedSlotCount = PrepareAdditionalSlotsIfNeeded(chaCtrl, maxPlannedSlot + 1, allowAddSlot);

            var snapshots = new List<SlotSnapshot>(planned.Count);
            for (int i = 0; i < planned.Count; i++)
            {
                snapshots.Add(CaptureSlotSnapshot(chaCtrl, planned[i].TargetSlot));
            }

            int applied = 0;
            try
            {
                for (int i = 0; i < planned.Count; i++)
                {
                    DupPlan pl = planned[i];
                    SlotSnapshot src = pl.SourceSnapshot;
                    chaCtrl.ChangeAccessory(pl.TargetSlot, src.Type, src.Id, pl.ParentKey, true);

                    ChaFileAccessory.PartsInfo dst = GetPart(chaCtrl, pl.TargetSlot);
                    if (dst != null)
                    {
                        for (int c = 0; c < 2; c++)
                        {
                            Vector3 pos = src.AddMove[c, 0];
                            Vector3 rot = src.AddMove[c, 1];
                            Vector3 scl = src.AddMove[c, 2];
                            if (pl.Mirror)
                            {
                                pos = new Vector3(-pos.x, pos.y, pos.z);
                                rot = new Vector3(rot.x, NormalizeDeg(-rot.y), NormalizeDeg(-rot.z));
                            }
                            if (c == 0)
                            {
                                if (pl.HasPosOffset) pos = ClampVec3(pos + pl.PosOffset, -100f, 100f);
                                if (pl.HasRotOffset) rot = new Vector3(NormalizeDeg(rot.x + pl.RotOffset.x), NormalizeDeg(rot.y + pl.RotOffset.y), NormalizeDeg(rot.z + pl.RotOffset.z));
                            }
                            dst.addMove[c, 0] = pos;
                            dst.addMove[c, 1] = rot;
                            dst.addMove[c, 2] = scl;
                        }
                        if (src.Colors != null && dst.color != null)
                        {
                            int n = Math.Min(src.Colors.Length, dst.color.Length);
                            for (int ci = 0; ci < n; ci++) dst.color[ci] = src.Colors[ci];
                        }
                        dst.hideCategory = src.HideCategory;
                        dst.noShake = src.NoShake;
                        chaCtrl.UpdateAccessoryMoveFromInfo(pl.TargetSlot);
                        chaCtrl.ChangeAccessoryColor(pl.TargetSlot);
                        chaCtrl.ChangeShakeAccessory(pl.TargetSlot);
                    }

                    ApplyTransformPatch(chaCtrl, pl.TargetSlot, pl.Patch);
                    affectedSlots.Add(pl.TargetSlot);
                    applied = i + 1;
                }
                SyncAccessoryUi(chaCtrl, customBase, affectedSlots);
            }
            catch (Exception)
            {
                try
                {
                    RestoreSnapshots(chaCtrl, customBase, snapshots.GetRange(0, applied));
                }
                catch
                {
                    needsResync = true;
                }
                throw;
            }

            return snapshots;
        }

        public static List<SlotSnapshot> ExecuteTransformBatch(
            ChaControl chaCtrl,
            CustomBase customBase,
            List<object> rawItems,
            out List<int> affectedSlots,
            out bool needsResync)
        {
            needsResync = false;
            affectedSlots = new List<int>();

            if (rawItems == null || rawItems.Count == 0 || rawItems.Count > MaxBatchSize)
            {
                throw new ArgumentException("items must contain 1.." + MaxBatchSize + " entries.");
            }

            int totalSlots = GetSlotCount(chaCtrl);
            var seen = new HashSet<int>();
            var planned = new List<TransformPlan>(rawItems.Count);

            for (int i = 0; i < rawItems.Count; i++)
            {
                var item = rawItems[i] as Dictionary<string, object>;
                if (item == null) throw new ArgumentException("items[" + i + "] must be an object.");

                int slot;
                if (!MiniJson.TryGetInt(item, "slot", out slot) || slot < 0 || slot >= totalSlots)
                {
                    throw new ArgumentException("items[" + i + "].slot is out of range.");
                }
                if (!seen.Add(slot))
                {
                    throw new ArgumentException("Duplicate slot in transform batch: " + slot);
                }
                ChaFileAccessory.PartsInfo p = GetPart(chaCtrl, slot);
                if (p == null || p.type == 120)
                {
                    throw new ArgumentException("Slot " + slot + " is empty.");
                }

                string newParent = MiniJson.GetString(item, "parent_key", null);
                if (!string.IsNullOrEmpty(newParent) && !IsValidBuiltinParentKey(newParent))
                {
                    throw new ArgumentException("items[" + i + "].parent_key '" + newParent + "' is not a built-in AccessoryParentKey.");
                }

                TransformPatch patch = ParseTransformPatch(item, "items[" + i + "]");
                if (string.IsNullOrEmpty(newParent) && !patch.HasAny())
                {
                    throw new ArgumentException("items[" + i + "] must specify parent_key, pos, rot, scl, colors, or no_shake.");
                }

                planned.Add(new TransformPlan { Slot = slot, ParentKey = newParent, Patch = patch });
            }

            var snapshots = new List<SlotSnapshot>(planned.Count);
            for (int i = 0; i < planned.Count; i++) snapshots.Add(CaptureSlotSnapshot(chaCtrl, planned[i].Slot));

            int applied = 0;
            try
            {
                for (int i = 0; i < planned.Count; i++)
                {
                    TransformPlan pl = planned[i];
                    if (!string.IsNullOrEmpty(pl.ParentKey))
                    {
                        bool ok = chaCtrl.ChangeAccessoryParent(pl.Slot, pl.ParentKey);
                        if (!ok)
                        {
                            throw new InvalidOperationException("ChangeAccessoryParent failed for slot " + pl.Slot + " -> " + pl.ParentKey);
                        }
                    }
                    ApplyTransformPatch(chaCtrl, pl.Slot, pl.Patch);
                    affectedSlots.Add(pl.Slot);
                    applied = i + 1;
                }
                SyncAccessoryUi(chaCtrl, customBase, affectedSlots);
            }
            catch (Exception)
            {
                try
                {
                    RestoreSnapshots(chaCtrl, customBase, snapshots.GetRange(0, applied));
                }
                catch
                {
                    needsResync = true;
                }
                throw;
            }

            return snapshots;
        }

        public static List<SlotSnapshot> ExecuteRemoveBatch(
            ChaControl chaCtrl,
            CustomBase customBase,
            List<object> rawSlots,
            out List<int> affectedSlots,
            out bool needsResync)
        {
            needsResync = false;
            affectedSlots = new List<int>();

            if (rawSlots == null || rawSlots.Count == 0 || rawSlots.Count > MaxBatchSize)
            {
                throw new ArgumentException("slots must contain 1.." + MaxBatchSize + " slot indices.");
            }

            int totalSlots = GetSlotCount(chaCtrl);
            var seen = new HashSet<int>();
            var slots = new List<int>(rawSlots.Count);

            for (int i = 0; i < rawSlots.Count; i++)
            {
                double d;
                if (!TryAsDouble(rawSlots[i], out d) || Math.Abs(d - Math.Round(d)) > 1e-9)
                {
                    throw new ArgumentException("slots[" + i + "] must be an integer.");
                }
                int slot = (int)Math.Round(d);
                if (slot < 0 || slot >= totalSlots)
                {
                    throw new ArgumentException("Slot " + slot + " is out of range.");
                }
                if (!seen.Add(slot))
                {
                    throw new ArgumentException("Duplicate slot in remove batch: " + slot);
                }
                ChaFileAccessory.PartsInfo p = GetPart(chaCtrl, slot);
                if (p == null || p.type == 120)
                {
                    throw new ArgumentException("Slot " + slot + " is already empty.");
                }
                slots.Add(slot);
            }

            var snapshots = new List<SlotSnapshot>(slots.Count);
            for (int i = 0; i < slots.Count; i++) snapshots.Add(CaptureSlotSnapshot(chaCtrl, slots[i]));

            int applied = 0;
            try
            {
                for (int i = 0; i < slots.Count; i++)
                {
                    chaCtrl.ChangeAccessory(slots[i], 120, 0, string.Empty, true);
                    affectedSlots.Add(slots[i]);
                    applied = i + 1;
                }
                SyncAccessoryUi(chaCtrl, customBase, affectedSlots);
            }
            catch (Exception)
            {
                try
                {
                    RestoreSnapshots(chaCtrl, customBase, snapshots.GetRange(0, applied));
                }
                catch
                {
                    needsResync = true;
                }
                throw;
            }

            return snapshots;
        }

        public static void RestoreSnapshots(
            ChaControl chaCtrl,
            CustomBase customBase,
            List<SlotSnapshot> snapshots)
        {
            var touched = new List<int>(snapshots.Count);
            for (int i = snapshots.Count - 1; i >= 0; i--)
            {
                SlotSnapshot s = snapshots[i];
                if (s.Type == 120)
                {
                    chaCtrl.ChangeAccessory(s.Slot, 120, 0, string.Empty, true);
                }
                else
                {
                    chaCtrl.ChangeAccessory(s.Slot, s.Type, s.Id, s.ParentKey ?? string.Empty, true);
                    ChaFileAccessory.PartsInfo p = GetPart(chaCtrl, s.Slot);
                    if (p != null)
                    {
                        if (s.AddMove != null && p.addMove != null)
                        {
                            for (int c = 0; c < 2; c++)
                                for (int k = 0; k < 3; k++)
                                    p.addMove[c, k] = s.AddMove[c, k];
                        }
                        if (s.Colors != null && p.color != null)
                        {
                            int n = Math.Min(s.Colors.Length, p.color.Length);
                            for (int ci = 0; ci < n; ci++) p.color[ci] = s.Colors[ci];
                        }
                        p.hideCategory = s.HideCategory;
                        p.noShake = s.NoShake;
                        chaCtrl.UpdateAccessoryMoveFromInfo(s.Slot);
                        chaCtrl.ChangeAccessoryColor(s.Slot);
                        chaCtrl.ChangeShakeAccessory(s.Slot);
                    }
                }
                touched.Add(s.Slot);
            }
            SyncAccessoryUi(chaCtrl, customBase, touched);
        }

        private static SlotSnapshot CaptureSlotSnapshot(ChaControl chaCtrl, int slot)
        {
            ChaFileAccessory.PartsInfo p = GetPart(chaCtrl, slot);
            var addMove = new Vector3[2, 3];
            addMove[0, 2] = Vector3.one;
            addMove[1, 2] = Vector3.one;
            var colors = new Color[] { Color.white, Color.white, Color.white, Color.white };

            if (p == null || p.type == 120)
            {
                return new SlotSnapshot
                {
                    Slot = slot,
                    Type = 120,
                    Id = 0,
                    ParentKey = string.Empty,
                    AddMove = addMove,
                    Colors = colors,
                    HideCategory = 0,
                    NoShake = false
                };
            }

            if (p.addMove != null && p.addMove.GetLength(0) >= 2 && p.addMove.GetLength(1) >= 3)
            {
                for (int c = 0; c < 2; c++)
                    for (int k = 0; k < 3; k++)
                        addMove[c, k] = p.addMove[c, k];
            }
            if (p.color != null)
            {
                colors = new Color[p.color.Length];
                Array.Copy(p.color, colors, p.color.Length);
            }

            return new SlotSnapshot
            {
                Slot = slot,
                Type = p.type,
                Id = p.id,
                ParentKey = p.parentKey ?? string.Empty,
                AddMove = addMove,
                Colors = colors,
                HideCategory = p.hideCategory,
                NoShake = p.noShake
            };
        }

        private struct TransformPatch
        {
            public int CorrectNo;
            public bool HasPos;
            public Vector3 Pos;
            public bool HasRot;
            public Vector3 Rot;
            public bool HasScl;
            public Vector3 Scl;
            public bool HasColors;
            public Color[] Colors;
            public bool HasNoShake;
            public bool NoShake;

            public bool HasAny()
            {
                return HasPos || HasRot || HasScl || HasColors || HasNoShake;
            }
        }

        private struct AddPlan
        {
            public int Slot;
            public AssetCatalogAdapter.ResolvedAsset Asset;
            public string ParentKey;
            public TransformPatch Patch;
        }

        private struct DupPlan
        {
            public SlotSnapshot SourceSnapshot;
            public int TargetSlot;
            public bool Mirror;
            public string ParentKey;
            public bool HasPosOffset;
            public Vector3 PosOffset;
            public bool HasRotOffset;
            public Vector3 RotOffset;
            public TransformPatch Patch;
        }

        private struct TransformPlan
        {
            public int Slot;
            public string ParentKey;
            public TransformPatch Patch;
        }

        private static TransformPatch ParseTransformPatch(Dictionary<string, object> item, string ctx)
        {
            var patch = new TransformPatch { CorrectNo = 0 };

            if (item.ContainsKey("correct_no") && item["correct_no"] != null)
            {
                int cn;
                if (!MiniJson.TryGetInt(item, "correct_no", out cn) || (cn != 0 && cn != 1))
                {
                    throw new ArgumentException(ctx + ".correct_no must be 0 or 1.");
                }
                patch.CorrectNo = cn;
            }

            Vector3 v;
            if (TryReadVec3(item, "pos", -100f, 100f, out v))
            {
                patch.HasPos = true;
                patch.Pos = v;
            }
            if (TryReadVec3(item, "rot", -360f, 360f, out v))
            {
                patch.HasRot = true;
                patch.Rot = new Vector3(NormalizeDeg(v.x), NormalizeDeg(v.y), NormalizeDeg(v.z));
            }
            if (TryReadVec3(item, "scl", 0.01f, 10.0f, out v))
            {
                patch.HasScl = true;
                patch.Scl = v;
            }

            object colsObj;
            if (item.TryGetValue("colors", out colsObj) && colsObj != null)
            {
                var arr = colsObj as List<object>;
                if (arr == null || arr.Count == 0 || arr.Count > 4)
                {
                    throw new ArgumentException(ctx + ".colors must be an array of 1..4 #RRGGBB or #RRGGBBAA strings.");
                }
                var parsed = new Color[arr.Count];
                for (int i = 0; i < arr.Count; i++)
                {
                    string hex = arr[i] as string;
                    Color col;
                    if (!TryParseHexColor(hex, out col))
                    {
                        throw new ArgumentException(ctx + ".colors[" + i + "] invalid hex color.");
                    }
                    parsed[i] = col;
                }
                patch.HasColors = true;
                patch.Colors = parsed;
            }

            object nsObj;
            if (item.TryGetValue("no_shake", out nsObj) && nsObj is bool)
            {
                patch.HasNoShake = true;
                patch.NoShake = (bool)nsObj;
            }

            return patch;
        }

        private static void ApplyTransformPatch(ChaControl chaCtrl, int slot, TransformPatch patch)
        {
            if (!patch.HasAny()) return;
            ChaFileAccessory.PartsInfo p = GetPart(chaCtrl, slot);
            if (p == null) return;

            int cn = patch.CorrectNo;
            if (patch.HasPos)
            {
                p.addMove[cn, 0] = patch.Pos;
            }
            if (patch.HasRot)
            {
                p.addMove[cn, 1] = patch.Rot;
            }
            if (patch.HasScl)
            {
                p.addMove[cn, 2] = patch.Scl;
            }
            if (patch.HasPos || patch.HasRot || patch.HasScl)
            {
                chaCtrl.UpdateAccessoryMoveFromInfo(slot);
            }

            if (patch.HasColors && p.color != null)
            {
                int n = Math.Min(patch.Colors.Length, p.color.Length);
                for (int i = 0; i < n; i++) p.color[i] = patch.Colors[i];
                chaCtrl.ChangeAccessoryColor(slot);
            }

            if (patch.HasNoShake)
            {
                p.noShake = patch.NoShake;
                chaCtrl.ChangeShakeAccessory(slot);
            }
        }

        internal static void SyncAccessoryUi(ChaControl chaCtrl, CustomBase customBase, List<int> slots)
        {
            try
            {
                if (customBase != null)
                {
                    customBase.updateCustomUI = true;
                    if (customBase.actUpdateCvsAccessory != null)
                    {
                        for (int i = 0; i < slots.Count; i++)
                        {
                            int s = slots[i];
                            if (s >= 0 && s < customBase.actUpdateCvsAccessory.Length && customBase.actUpdateCvsAccessory[s] != null)
                            {
                                customBase.actUpdateCvsAccessory[s]();
                            }
                        }
                    }
                }
            }
            catch
            {
            }

            try
            {
                MoreAccCache m = GetMoreAccessories();
                if (m != null && m.ManuallyUpdateUiMethod != null)
                {
                    m.ManuallyUpdateUiMethod.Invoke(null, null);
                }
            }
            catch
            {
            }
        }

        internal static bool TryReadVec3(Dictionary<string, object> item, string key, float lo, float hi, out Vector3 result)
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
                if (!TryAsDouble(arr[i], out d) || double.IsNaN(d) || double.IsInfinity(d) || d < lo || d > hi)
                {
                    throw new ArgumentException(key + "[" + i + "] out of range [" + lo + ", " + hi + "].");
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

        private static Vector3 ClampVec3(Vector3 v, float lo, float hi)
        {
            return new Vector3(Mathf.Clamp(v.x, lo, hi), Mathf.Clamp(v.y, lo, hi), Mathf.Clamp(v.z, lo, hi));
        }

        private static float NormalizeDeg(float deg)
        {
            float r = deg % 360f;
            if (r < 0f) r += 360f;
            return r;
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

        private static List<object> Vec3(Vector3 v)
        {
            return new List<object> { v.x, v.y, v.z };
        }
    }
}
