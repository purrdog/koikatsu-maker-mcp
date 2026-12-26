using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using KKAPI.Maker;
using UnityEngine;

namespace KoikatsuMakerBridge
{
    internal static class ClothesAdapter
    {
        private static readonly string[] Names = { "top", "bot", "bra", "shorts", "gloves", "panst", "socks", "shoes_inner", "shoes_outer" };
        private static readonly string[] SubNames = { "a", "b", "c" };
        private static int Category(int slot) { return 105 + Math.Min(slot, 7); }
        private static int SubCategory(ListInfoBase top) { return top == null ? 0 : top.Kind == 1 ? 200 : top.Kind == 2 ? 210 : 0; }

        internal sealed class Look
        {
            internal int Id;
            internal int[] Sub;
            internal readonly Color[] Colors = new Color[4], PatternColors = new Color[4];
            internal readonly int[] Patterns = new int[4];
            internal readonly Vector2[] Tiling = new Vector2[4];

            internal Look(ChaFileClothes clothes, int slot)
            {
                var part = clothes.parts[slot];
                Id = part.id;
                Sub = slot == 0 ? (int[])clothes.subPartsId.Clone() : new int[3];
                for (int i = 0; i < 4; ++i)
                {
                    var channel = part.colorInfo[i];
                    Colors[i] = channel.baseColor;
                    PatternColors[i] = channel.patternColor;
                    Patterns[i] = channel.pattern;
                    Tiling[i] = channel.tiling;
                }
            }

            internal bool SameParts(Look other)
            {
                return Id == other.Id && Sub[0] == other.Sub[0] && Sub[1] == other.Sub[1] && Sub[2] == other.Sub[2];
            }

            internal bool Matches(ChaFileClothes clothes, int slot)
            {
                var current = new Look(clothes, slot);
                if (!SameParts(current)) return false;
                for (int i = 0; i < 4; ++i)
                    if (!Colors[i].Equals(current.Colors[i]) || !PatternColors[i].Equals(current.PatternColors[i]) ||
                        Patterns[i] != current.Patterns[i] || !Tiling[i].Equals(current.Tiling[i])) return false;
                return true;
            }
        }

        internal sealed class Change
        {
            internal int Coordinate, Slot;
            internal Look Before, After;
        }

        private static string Permanent(int category, int local)
        {
            string source, guid;
            int original;
            return AssetCatalogAdapter.BuildPermanentAssetId(category, local, out source, out guid, out original);
        }

        private static AssetCatalogAdapter.ResolvedAsset Resolve(ChaControl c, int category, object value)
        {
            string id = value as string, error;
            AssetCatalogAdapter.ResolvedAsset asset;
            if (!AssetCatalogAdapter.TryResolveAssetId(c, id, out asset, out error)) throw new ArgumentException(error);
            if (asset.Category != category || Permanent(category, asset.LocalId) != id)
                throw new ArgumentException("Expected permanent asset ID in category " + category);
            return asset;
        }

        // Native mask flags indicate which palette entries a mesh may consume.
        private static List<object> UsedChannels(ChaClothesComponent mesh, bool thirdSubpart)
        {
            var result = new List<object>();
            if (mesh == null) return result;
            if (mesh.useColorN01 || mesh.useColorA01) result.Add(thirdSubpart ? 4 : 1);
            if (mesh.useColorN02 || mesh.useColorA02) result.Add(2);
            if (mesh.useColorN03 || mesh.useColorA03) result.Add(3);
            return result;
        }

        internal static List<object> Describe(ChaControl c)
        {
            var result = new List<object>();
            var clothes = c.nowCoordinate.clothes;
            for (int slot = 0; slot < Math.Min(Names.Length, clothes.parts.Length); slot++)
            {
                var part = clothes.parts[slot];
                var item = MiniJson.NewObject();
                MiniJson.Add(item, "part", Names[slot]);
                MiniJson.Add(item, "asset_id", Permanent(Category(slot), part.id));
                MiniJson.Add(item, "mesh_channels", UsedChannels(c.GetCustomClothesComponent(slot), false));
                if (slot == 0)
                {
                    int group = SubCategory(c.lstCtrl.GetListInfo(ChaListDefine.CategoryNo.co_top, part.id));
                    if (group != 0)
                    {
                        var sub = MiniJson.NewObject();
                        for (int i = 0; i < 3; i++) MiniJson.Add(sub, SubNames[i], Permanent(group + i, clothes.subPartsId[i]));
                        MiniJson.Add(item, "sub_parts", sub);
                        var masks = MiniJson.NewObject();
                        for (int i = 0; i < 3; i++)
                            MiniJson.Add(masks, SubNames[i], UsedChannels(c.GetCustomClothesSubComponent(i), i == 2));
                        MiniJson.Add(item, "sub_mesh_channels", masks);
                    }
                }
                var channels = MiniJson.NewObject();
                for (int i = 0; i < part.colorInfo.Length; ++i)
                {
                    var info = part.colorInfo[i];
                    var ch = MiniJson.NewObject();
                    MiniJson.Add(ch, "color", "#" + ColorUtility.ToHtmlStringRGB(info.baseColor));
                    MiniJson.Add(ch, "pattern", Permanent(430, info.pattern));
                    MiniJson.Add(ch, "pattern_color", "#" + ColorUtility.ToHtmlStringRGB(info.patternColor));
                    MiniJson.Add(ch, "tile_x", info.tiling.x);
                    MiniJson.Add(ch, "tile_y", info.tiling.y);
                    MiniJson.Add(channels, (i + 1).ToString(CultureInfo.InvariantCulture), ch);
                }
                MiniJson.Add(item, "channels", channels);
                result.Add(item);
            }
            return result;
        }

        internal static void Fingerprint(ChaFileClothes clothes, StringBuilder sb)
        {
            foreach (int id in clothes.subPartsId) sb.Append(':').Append(id);
            foreach (var p in clothes.parts)
                foreach (var ch in p.colorInfo)
                    sb.Append('|').Append(ColorUtility.ToHtmlStringRGBA(ch.baseColor)).Append(ColorUtility.ToHtmlStringRGBA(ch.patternColor))
                        .Append(':').Append(ch.pattern).Append(':').Append(ch.tiling.x.ToString("R", CultureInfo.InvariantCulture))
                        .Append(':').Append(ch.tiling.y.ToString("R", CultureInfo.InvariantCulture));
        }

        private static Dictionary<string, object> Map(object raw)
        {
            var map = raw as Dictionary<string, object>;
            if (map == null || map.Count == 0) throw new ArgumentException("Expected nonempty clothing object.");
            return map;
        }

        private static Color Tint(object input, Color previous)
        {
            string hex = input as string;
            Color color;
            if (hex == null || hex.Length != 7 || hex[0] != '#' || !ColorUtility.TryParseHtmlString(hex, out color))
                throw new ArgumentException("Expected #RRGGBB.");
            color.a = previous.a;
            return color;
        }

        private static void Channel(ChaControl c, Look next, string key, Dictionary<string, object> values)
        {
            if (key.Length != 1 || key[0] < '1' || key[0] > '4') throw new ArgumentException("Use channels 1..4.");
            int i = key[0] - '1';
            foreach (var pair in values)
            {
                switch (pair.Key)
                {
                    case "color": next.Colors[i] = Tint(pair.Value, next.Colors[i]); break;
                    case "pattern_color": next.PatternColors[i] = Tint(pair.Value, next.PatternColors[i]); break;
                    case "pattern": next.Patterns[i] = Resolve(c, 430, pair.Value).LocalId; break;
                    case "tile_x": case "tile_y":
                        double n;
                        if (!MiniJson.TryGetDouble(values, pair.Key, out n) || !(n >= .1 && n <= 10)) throw new ArgumentException("Tiling range: 0.1..10.");
                        if (pair.Key == "tile_x") next.Tiling[i].x = (float)n; else next.Tiling[i].y = (float)n;
                        break;
                    default: throw new ArgumentException("Unknown channel property: " + pair.Key);
                }
            }
        }

        internal static List<Change> Prepare(ChaControl c, List<object> edits)
        {
            if (edits == null || edits.Count == 0 || edits.Count > Names.Length) throw new ArgumentException("Expected 1..9 clothing edits.");
            var changes = new List<Change>();
            var seen = new bool[Names.Length];
            var clothes = c.nowCoordinate.clothes;
            foreach (var raw in edits)
            {
                var item = Map(raw);
                int slot = Array.IndexOf(Names, MiniJson.GetString(item, "part", null));
                if (slot < 0 || slot >= clothes.parts.Length || seen[slot] || item.Count < 2) throw new ArgumentException("Invalid, duplicate or empty clothing edit.");
                seen[slot] = true;
                foreach (string key in item.Keys)
                    if (key != "part" && key != "asset_id" && key != "channels" && key != "sub_parts") throw new ArgumentException("Unknown clothing field: " + key);
                var next = new Look(clothes, slot);
                var change = new Change { Slot = slot, Coordinate = c.fileStatus.coordinateType, Before = new Look(clothes, slot), After = next };
                object value;
                if (item.TryGetValue("asset_id", out value)) next.Id = Resolve(c, Category(slot), value).LocalId;
                int group = slot == 0 ? SubCategory(c.lstCtrl.GetListInfo(ChaListDefine.CategoryNo.co_top, next.Id)) : 0;
                if (slot == 0 && group != SubCategory(c.lstCtrl.GetListInfo(ChaListDefine.CategoryNo.co_top, change.Before.Id)))
                {
                    next.Sub = new int[3];
                    if (group != 0 && (!item.TryGetValue("sub_parts", out value) || Map(value).Count != 3))
                        throw new ArgumentException("Switching top family requires all three sub_parts: a, b, c.");
                }
                if (item.TryGetValue("sub_parts", out value))
                {
                    if (group == 0) throw new ArgumentException("Subparts require a sailor or jacket top.");
                    foreach (var sub in Map(value))
                    {
                        int i = Array.IndexOf(SubNames, sub.Key);
                        if (i < 0) throw new ArgumentException("Use sub_parts a, b, c.");
                        next.Sub[i] = Resolve(c, group + i, sub.Value).LocalId;
                    }
                }
                if (item.TryGetValue("channels", out value))
                    foreach (var pair in Map(value)) Channel(c, next, pair.Key, Map(pair.Value));
                changes.Add(change);
            }
            changes.Sort((a,b) => a.Slot.CompareTo(b.Slot));
            return changes;
        }

        private static void Write(ChaControl c, Change change, bool restore)
        {
            int slot = change.Slot;
            var look = restore ? change.Before : change.After;
            bool replace = !change.Before.SameParts(change.After);
            if (replace)
            {
                bool defaults = c.loadWithDefaultColorAndPtn;
                try
                {
                    c.loadWithDefaultColorAndPtn = false;
                    c.ChangeClothes(slot, look.Id, look.Sub[0], look.Sub[1], look.Sub[2], true);
                }
                finally { c.loadWithDefaultColorAndPtn = defaults; }
                if (c.infoClothes[slot] == null || c.infoClothes[slot].Id != look.Id)
                    throw new InvalidOperationException("Clothing asset did not load: " + Names[slot]);
                if (slot == 0 && SubCategory(c.infoClothes[0]) != 0)
                    for (int i = 0; i < 3; i++)
                        if (c.infoParts[i] == null || c.infoParts[i].Id != look.Sub[i])
                            throw new InvalidOperationException("Top subpart did not load: " + SubNames[i]);
            }
            var clothes = c.nowCoordinate.clothes;
            var part = clothes.parts[slot];
            bool refresh = false, patterns = false;
            for (int i = 0; i < 4; i++)
            {
                var ch = part.colorInfo[i];
                refresh |= !ch.baseColor.Equals(look.Colors[i]) || !ch.patternColor.Equals(look.PatternColors[i]) || !ch.tiling.Equals(look.Tiling[i]);
                patterns |= ch.pattern != look.Patterns[i];
                ch.baseColor = look.Colors[i]; ch.patternColor = look.PatternColors[i];
                ch.tiling = look.Tiling[i]; ch.pattern = look.Patterns[i];
            }
            if (refresh || patterns)
            {
                bool updated = c.ChangeCustomClothes(true, slot, true, patterns, patterns, patterns, false);
                if (slot == 0 && SubCategory(c.infoClothes[0]) != 0)
                    for (int i = 0; i < 3; i++) updated |= c.ChangeCustomClothes(false, i, true, patterns, patterns, patterns, patterns);
                if (!updated && !restore) throw new InvalidOperationException("No editable texture on " + Names[slot]);
            }
            if (!look.Matches(clothes, slot)) throw new InvalidOperationException("Clothing readback mismatch for " + Names[slot]);
            var ui = MakerAPI.GetMakerBase();
            if (ui == null) return;
            switch (slot)
            {
                case 0: ui.updateCvsCosTop = true; break;
                case 1: ui.updateCvsCosBot = true; break;
                case 2: ui.updateCvsCosBra = true; break;
                case 3: ui.updateCvsCosShorts = true; break;
                case 4: ui.updateCvsCosGloves = true; break;
                case 5: ui.updateCvsCosPanst = true; break;
                case 6: ui.updateCvsCosSocks = true; break;
                case 7: ui.updateCvsCosInnerShoes = true; break;
                case 8: ui.updateCvsCosOuterShoes = true; break;
            }
        }

        internal static bool Matches(ChaControl c, List<Change> changes)
        {
            foreach (var ch in changes)
                if (ch.Coordinate != c.fileStatus.coordinateType || !ch.After.Matches(c.nowCoordinate.clothes, ch.Slot)) return false;
            return true;
        }

        internal static void Apply(ChaControl c, List<Change> changes, ref bool needsResync)
        {
            int touched = 0;
            try
            {
                foreach (var change in changes) { touched++; Write(c, change, false); }
                c.UpdateClothesStateAll();
                if (!Matches(c, changes)) throw new InvalidOperationException("Coordinate changed during edit.");
            }
            catch
            {
                if (c.fileStatus.coordinateType != changes[0].Coordinate) needsResync = true;
                else
                {
                    for (int i = 0; i < touched; i++)
                    {
                        try { Write(c, changes[i], true); }
                        catch { needsResync = true; }
                    }
                    try { c.UpdateClothesStateAll(); } catch { needsResync = true; }
                }
                throw;
            }
        }

        internal static void Restore(ChaControl c, List<Change> changes)
        {
            foreach (var change in changes) Write(c, change, true);
            c.UpdateClothesStateAll();
        }
    }
}
