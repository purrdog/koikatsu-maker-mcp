using System;
using System.Collections.Generic;
using System.Text;
using KKAPI.Maker;
using UnityEngine;

namespace KoikatsuMakerBridge
{
    internal static class HairAdapter
    {
        private static readonly string[] Names = { "back", "front", "side", "ext" };

        internal sealed class Change
        {
            internal int Slot, Before, After;
            internal Color[] Old, Next;
            internal bool Replace;
            internal float OldLength, Length;
        }

        private static Color[] Colors(ChaFileHair.PartsInfo p)
        {
            return new[] { p.baseColor, p.startColor, p.endColor };
        }

        private static string AssetId(int slot, int id)
        {
            string source, guid;
            int original;
            return AssetCatalogAdapter.BuildPermanentAssetId(101 + slot, id, out source, out guid, out original);
        }

        internal static List<object> Describe(ChaControl c)
        {
            var result = new List<object>();
            for (int i = 0; i < Names.Length && i < c.fileHair.parts.Length; i++)
            {
                var p = c.fileHair.parts[i];
                if (p == null) continue;
                var part = MiniJson.NewObject();
                MiniJson.Add(part, "part", Names[i]);
                MiniJson.Add(part, "length", p.length);
                MiniJson.Add(part, "asset_id", AssetId(i, p.id));
                MiniJson.Add(part, "base_color", "#" + ColorUtility.ToHtmlStringRGB(p.baseColor));
                MiniJson.Add(part, "start_color", "#" + ColorUtility.ToHtmlStringRGB(p.startColor));
                MiniJson.Add(part, "end_color", "#" + ColorUtility.ToHtmlStringRGB(p.endColor));
                result.Add(part);
            }
            return result;
        }

        internal static void AppendColors(StringBuilder sb, ChaFileHair.PartsInfo p)
        {
            if (p == null) return;
            sb.Append(p.length.ToString("R", System.Globalization.CultureInfo.InvariantCulture)).Append(':');
            foreach (var color in Colors(p)) sb.Append(ColorUtility.ToHtmlStringRGBA(color));
        }

        internal static List<Change> Prepare(ChaControl c, List<object> edits)
        {
            if (edits == null || edits.Count < 1 || edits.Count > 4) throw new ArgumentException("Expected 1..4 hair edits.");
            var seen = new bool[4];
            var changes = new List<Change>();
            foreach (object raw in edits)
            {
                var item = raw as Dictionary<string, object>;
                int slot = item == null ? -1 : Array.IndexOf(Names, MiniJson.GetString(item, "part", null));
                if (slot < 0 || seen[slot]) throw new ArgumentException("Invalid or duplicate hair part.");
                seen[slot] = true;
                var p = c.fileHair.parts[slot];
                var change = new Change { Slot = slot, Before = p.id, After = p.id, OldLength = p.length, Length = p.length, Old = Colors(p), Next = Colors(p) };
                if (item.Count < 2) throw new ArgumentException("Empty hair edit.");
                foreach (var pair in item)
                {
                    if (pair.Key == "part") continue;
                    if (pair.Key == "length")
                    {
                        double length;
                        if (!MiniJson.TryGetDouble(item, "length", out length) || !(length >= 0 && length <= 1))
                            throw new ArgumentException("length must be in [0,1].");
                        change.Length = (float)length;
                        continue;
                    }
                    if (pair.Key == "asset_id")
                    {
                        AssetCatalogAdapter.ResolvedAsset asset;
                        string error;
                        string id = pair.Value as string;
                        if (!AssetCatalogAdapter.TryResolveAssetId(c, id, out asset, out error)) throw new ArgumentException(error);
                        if (asset.Category != 101 + slot || AssetId(slot, asset.LocalId) != id)
                            throw new ArgumentException("Use the permanent asset_id for hair_" + Names[slot]);
                        change.After = asset.LocalId;
                        change.Replace = change.Before != change.After;
                        continue;
                    }
                    int index = pair.Key == "base_color" ? 0 : pair.Key == "start_color" ? 1 : pair.Key == "end_color" ? 2 : -1;
                    string value = pair.Value as string;
                    Color color;
                    if (index < 0 || value == null || value.Length != 7 || value[0] != '#' || !ColorUtility.TryParseHtmlString(value, out color))
                        throw new ArgumentException("Expected base_color/start_color/end_color in #RRGGBB.");
                    color.a = change.Old[index].a;
                    change.Next[index] = color;
                }
                changes.Add(change);
            }
            return changes;
        }

        private static void Write(ChaControl c, Change change, bool restore)
        {
            int slot = change.Slot;
            int id = restore ? change.Before : change.After;
            // Koikatsu ChangeHair uses the synchronous (asyncFlags=false) FBX path.
            if (change.Replace) c.ChangeHair(slot, id, true);
            var part = c.fileHair.parts[slot];
            if (part.id != id || (change.Replace && id != 0 && (c.objHair[slot] == null || c.infoHair[slot] == null || c.infoHair[slot].Id != id)))
                throw new InvalidOperationException("Hair asset did not load: " + Names[slot]);
            var colors = restore ? change.Old : change.Next;
            part.baseColor = colors[0];
            part.startColor = colors[1];
            part.endColor = colors[2];
            part.length = restore ? change.OldLength : change.Length;
            c.ChangeSettingHairLength(slot);
            c.ChangeSettingHairColor(slot, true, true, true);
            // The game may normalize alpha when applying a color.
            if (!restore) change.Next = Colors(part);
            var ui = MakerAPI.GetMakerBase();
            if (ui == null) return;
            if (slot == 0) ui.updateCvsHairBack = true;
            if (slot == 1) ui.updateCvsHairFront = true;
            if (slot == 2) ui.updateCvsHairSide = true;
            if (slot == 3) ui.updateCvsHairExtension = true;
            ui.updateCvsHairEtc = true;
        }

        internal static void Apply(ChaControl c, List<Change> changes, ref bool needsResync)
        {
            int index = 0;
            try { for (; index < changes.Count; index++) Write(c, changes[index], false); }
            catch
            {
                for (; index >= 0; index--)
                {
                    try { Write(c, changes[index], true); }
                    catch { needsResync = true; }
                }
                throw;
            }
        }

        internal static bool Matches(ChaControl c, List<Change> changes)
        {
            foreach (var change in changes)
            {
                var p = c.fileHair.parts[change.Slot];
                if (p.id != change.After || p.length != change.Length || p.baseColor != change.Next[0] || p.startColor != change.Next[1] || p.endColor != change.Next[2]) return false;
            }
            return true;
        }

        internal static void Restore(ChaControl c, List<Change> changes)
        {
            foreach (var change in changes) Write(c, change, true);
        }
    }
}
