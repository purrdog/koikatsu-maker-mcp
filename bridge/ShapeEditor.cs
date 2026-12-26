using System;
using System.Collections.Generic;
using System.Globalization;
using ChaCustom;
using UnityEngine;

namespace KoikatsuMakerBridge
{
    /// <summary>
    /// Transactional face/body shape editor for K2+:
    /// pre-validates the entire batch, snapshots live values, applies on the Unity main thread,
    /// syncs Maker UI, re-reads actual values, and rolls back on failure (or signals needs_resync).
    /// </summary>
    internal static class ShapeEditor
    {
        // Read runtime properties, not the config file: a disabled or incompatible
        // plugin must never widen the allowed input range.
        internal static bool GetLimits(out double min, out double max)
        {
            min = 0; max = 1;
            try
            {
                BepInEx.PluginInfo plugin;
                if (!BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue("com.bepis.bepinex.sliderunlocker", out plugin)
                    || plugin.Instance == null || !plugin.Instance.isActiveAndEnabled) return false;
                var type = plugin.Instance.GetType();
                const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Static |
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
                var lo = type.GetProperty("SliderMin", flags);
                var hi = type.GetProperty("SliderMax", flags);
                if (lo == null || hi == null) return false;
                double low = Convert.ToDouble(lo.GetValue(null, null), CultureInfo.InvariantCulture);
                double high = Convert.ToDouble(hi.GetValue(null, null), CultureInfo.InvariantCulture);
                if (!(low <= 0 && high >= 1) || double.IsInfinity(low) || double.IsInfinity(high)) return false;
                min = Math.Max(-1, Math.Round(low, 2));
                max = Math.Min(2, Math.Round(high, 2));
                return true;
            }
            catch { return false; }
        }

        internal struct ShapeEdit
        {
            public bool IsFace;
            public int Index;
            public float Requested;
            public float Before;
            public string Name;
        }

        public static List<object> ApplyBatch(
            ChaControl chaCtrl,
            CustomBase customBase,
            List<object> rawEdits, bool extended,
            out bool uiSynced,
            out bool needsResync,
            out List<ShapeEdit> appliedSnapshots)
        {
            uiSynced = false;
            needsResync = false;
            appliedSnapshots = null;
            double min = 0, max = 1;
            if (extended && !GetLimits(out min, out max))
                throw new ArgumentException("Slider Unlocker is not active or its limits cannot be read.");

            if (chaCtrl == null) throw new InvalidOperationException("Character control is null.");
            if (rawEdits == null || rawEdits.Count == 0)
            {
                throw new ArgumentException("edits must be a non-empty list.");
            }
            if (rawEdits.Count > 96)
            {
                throw new ArgumentException("edits batch exceeds maximum length (96).");
            }

            int faceCount = chaCtrl.fileFace != null && chaCtrl.fileFace.shapeValueFace != null
                ? chaCtrl.fileFace.shapeValueFace.Length
                : (ChaFileDefine.cf_headshapename != null ? ChaFileDefine.cf_headshapename.Length : 0);

            int bodyCount = chaCtrl.fileBody != null && chaCtrl.fileBody.shapeValueBody != null
                ? chaCtrl.fileBody.shapeValueBody.Length
                : (ChaFileDefine.cf_bodyshapename != null ? ChaFileDefine.cf_bodyshapename.Length : 0);

            // 1. Pre-validate entire batch before mutating anything.
            var parsed = new List<ShapeEdit>(rawEdits.Count);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            bool anyFace = false;
            bool anyBody = false;

            for (int i = 0; i < rawEdits.Count; i++)
            {
                var item = rawEdits[i] as Dictionary<string, object>;
                if (item == null)
                {
                    throw new ArgumentException("edits[" + i + "] must be an object.");
                }

                string target = MiniJson.GetString(item, "target", string.Empty);
                bool isFace;
                if (string.Equals(target, "face", StringComparison.OrdinalIgnoreCase))
                {
                    isFace = true;
                }
                else if (string.Equals(target, "body", StringComparison.OrdinalIgnoreCase))
                {
                    isFace = false;
                }
                else
                {
                    throw new ArgumentException("edits[" + i + "].target must be 'face' or 'body'.");
                }

                int index;
                if (!MiniJson.TryGetInt(item, "index", out index))
                {
                    throw new ArgumentException("edits[" + i + "].index must be an integer.");
                }
                int limit = isFace ? faceCount : bodyCount;
                if (index < 0 || index >= limit)
                {
                    throw new ArgumentException(
                        "edits[" + i + "].index " + index + " is out of range [0, " + (limit - 1) + "] for " + target + ".");
                }

                double val;
                if (!MiniJson.TryGetDouble(item, "value", out val) ||
                    double.IsNaN(val) || double.IsInfinity(val) ||
                    val < min || val > max)
                {
                    throw new ArgumentException(
                        "edits[" + i + "].value must be a finite number in [" +
                        min.ToString(CultureInfo.InvariantCulture) + ", " +
                        max.ToString(CultureInfo.InvariantCulture) + "].");
                }

                string dedupKey = (isFace ? "face:" : "body:") + index.ToString(CultureInfo.InvariantCulture);
                if (!seen.Add(dedupKey))
                {
                    throw new ArgumentException("Duplicate shape target in batch: " + dedupKey);
                }

                string name = ResolveShapeName(isFace, index);
                float before = ReadLiveValue(chaCtrl, isFace, index);

                parsed.Add(new ShapeEdit
                {
                    IsFace = isFace,
                    Index = index,
                    Requested = (float)val,
                    Before = before,
                    Name = name
                });

                if (isFace) anyFace = true;
                else anyBody = true;
            }

            // 2. Apply on Unity main thread with transactional rollback on failure.
            int appliedCount = 0;
            try
            {
                for (int i = 0; i < parsed.Count; i++)
                {
                    ShapeEdit e = parsed[i];
                    bool ok = e.IsFace
                        ? chaCtrl.SetShapeFaceValue(e.Index, e.Requested)
                        : chaCtrl.SetShapeBodyValue(e.Index, e.Requested);
                    if (!ok)
                    {
                        throw new InvalidOperationException(
                            "ChaControl rejected shape edit for " + (e.IsFace ? "face" : "body") + "[" + e.Index + "].");
                    }
                    appliedCount = i + 1;
                }

                if (anyFace) chaCtrl.UpdateShapeFace();
                if (anyBody) chaCtrl.UpdateShapeBody();
                if (extended)
                    foreach (ShapeEdit e in parsed)
                        if (!(Mathf.Abs(ReadLiveValue(chaCtrl, e.IsFace, e.Index) - e.Requested) <= 1e-4f))
                            throw new InvalidOperationException("Game clamped an extended slider. Rolling back the batch.");
            }
            catch (Exception)
            {
                // Roll back everything applied so far and verify rollback readback.
                bool rollbackOk = true;
                for (int i = appliedCount - 1; i >= 0; i--)
                {
                    ShapeEdit e = parsed[i];
                    try
                    {
                        bool restored = e.IsFace
                            ? chaCtrl.SetShapeFaceValue(e.Index, e.Before)
                            : chaCtrl.SetShapeBodyValue(e.Index, e.Before);
                        if (!restored) rollbackOk = false;
                    }
                    catch
                    {
                        rollbackOk = false;
                    }
                }
                try
                {
                    if (anyFace) chaCtrl.UpdateShapeFace();
                    if (anyBody) chaCtrl.UpdateShapeBody();
                    for (int i = 0; i < appliedCount; i++)
                    {
                        ShapeEdit e = parsed[i];
                        float nowVal = ReadLiveValue(chaCtrl, e.IsFace, e.Index);
                        if (Mathf.Abs(nowVal - e.Before) > 1e-4f)
                        {
                            rollbackOk = false;
                        }
                    }
                }
                catch
                {
                    rollbackOk = false;
                }

                if (!rollbackOk)
                {
                    needsResync = true;
                }
                throw;
            }

            // 3. Synchronize Maker UI so sliders reflect live edits immediately.
            uiSynced = SyncMakerUi(customBase, anyFace, anyBody);

            // 4. Re-read live values from ChaControl.
            var results = new List<object>(parsed.Count);
            for (int i = 0; i < parsed.Count; i++)
            {
                ShapeEdit e = parsed[i];
                float after = ReadLiveValue(chaCtrl, e.IsFace, e.Index);
                var row = MiniJson.NewObject();
                MiniJson.Add(row, "target", e.IsFace ? "face" : "body");
                MiniJson.Add(row, "index", e.Index);
                MiniJson.Add(row, "name", e.Name);
                MiniJson.Add(row, "before", e.Before);
                MiniJson.Add(row, "requested", e.Requested);
                MiniJson.Add(row, "after", after);
                MiniJson.Add(row, "clamped", Mathf.Abs(after - e.Requested) > 1e-4f);
                results.Add(row);
            }
            appliedSnapshots = parsed;
            return results;
        }

        public static bool RestoreSnapshots(
            ChaControl chaCtrl,
            CustomBase customBase,
            List<ShapeEdit> snapshots,
            out bool uiSynced)
        {
            uiSynced = false;
            bool anyFace = false;
            bool anyBody = false;
            bool ok = true;
            for (int i = snapshots.Count - 1; i >= 0; i--)
            {
                ShapeEdit e = snapshots[i];
                if (e.IsFace) anyFace = true;
                else anyBody = true;
                bool r = e.IsFace
                    ? chaCtrl.SetShapeFaceValue(e.Index, e.Before)
                    : chaCtrl.SetShapeBodyValue(e.Index, e.Before);
                if (!r) ok = false;
            }
            if (anyFace) chaCtrl.UpdateShapeFace();
            if (anyBody) chaCtrl.UpdateShapeBody();
            uiSynced = SyncMakerUi(customBase, anyFace, anyBody);
            for (int i = 0; i < snapshots.Count; i++)
            {
                ShapeEdit e = snapshots[i];
                float nowVal = ReadLiveValue(chaCtrl, e.IsFace, e.Index);
                if (Mathf.Abs(nowVal - e.Before) > 1e-4f) ok = false;
            }
            return ok;
        }

        private static float ReadLiveValue(ChaControl chaCtrl, bool isFace, int index)
        {
            return isFace ? chaCtrl.GetShapeFaceValue(index) : chaCtrl.GetShapeBodyValue(index);
        }

        private static string ResolveShapeName(bool isFace, int index)
        {
            string[] names = isFace ? ChaFileDefine.cf_headshapename : ChaFileDefine.cf_bodyshapename;
            if (names != null && index >= 0 && index < names.Length)
            {
                return names[index];
            }
            return (isFace ? "face." : "body.") + index.ToString(CultureInfo.InvariantCulture);
        }

        private static bool SyncMakerUi(CustomBase customBase, bool anyFace, bool anyBody)
        {
            if (customBase == null) return false;
            try
            {
                customBase.updateCustomUI = true;
                if (anyFace)
                {
                    customBase.updateCvsFaceAll = true;
                    customBase.updateCvsFaceShapeAll = true;
                }
                if (anyBody)
                {
                    customBase.updateCvsBodyAll = true;
                    customBase.updateCvsBodyShapeAll = true;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
