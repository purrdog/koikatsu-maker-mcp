using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using KKAPI.Chara;
using KKAPI.Maker;
using UnityEngine;

namespace KoikatsuMakerBridge
{
    // Optional Koikatsu plugin controllers only. Never expose a reflection endpoint to the client.
    internal static class KitbashAdapter
    {
        internal const string Create = "accessory_group_create", Move = "accessory_group_transform", Hair = "hair_accessory_set";
        private const string Parents = "Accessory_Parents.CharaEvent";
        private const string Customizer = "KK_Plugins.HairAccessoryCustomizer+HairAccessoryController";
        private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        private static MonoBehaviour Find(ChaControl c, string name)
        {
            var behaviours = CharacterApi.GetBehaviours(c);
            if (behaviours != null)
                foreach (var b in behaviours) if (b != null && b.GetType().FullName == name) return b;
            foreach (var b in c.GetComponents<MonoBehaviour>()) if (b != null && b.GetType().FullName == name) return b;
            return null;
        }

        private static object Read(object obj, string key)
        {
            var field = obj.GetType().GetField(key, Flags);
            if (field != null) return field.GetValue(obj);
            var prop = obj.GetType().GetProperty(key, Flags);
            if (prop == null) throw new MissingMemberException(obj.GetType().FullName, key);
            return prop.GetValue(obj, null);
        }

        private static object Call(object obj, string key, params object[] args)
        {
            var method = obj.GetType().GetMethod(key, Flags, null, Type.GetTypeArray(args), null);
            if (method == null) throw new MissingMethodException(obj.GetType().FullName, key);
            return method.Invoke(obj, args);
        }

        private static IList Groups(object ctrl) { return (IList)Read(ctrl, "Parent_Groups"); }
        private static int Parent(object group) { return (int)Read(group, "ParentSlot"); }
        private static List<int> Children(object group) { return (List<int>)Read(group, "ChildSlots"); }
        private static bool IsHair(object ctrl, int slot) { return (bool)Call(ctrl, "IsHairAccessory", slot); }

        internal static List<KeyValuePair<string, object>> Describe(ChaControl c)
        {
            var result = MiniJson.NewObject();
            var groups = new List<object>();
            var hairs = new List<object>();
            try
            {
                var ctrl = Find(c, Parents);
                if (ctrl != null)
                    foreach (object group in Groups(ctrl))
                    {
                        var row = MiniJson.NewObject();
                        MiniJson.Add(row, "parent_slot", Parent(group));
                        MiniJson.Add(row, "children", Children(group).ConvertAll<object>(x => x));
                        MiniJson.Add(row, "name", Read(group, "Name"));
                        groups.Add(row);
                    }
                MiniJson.Add(result, "parents_available", ctrl != null);
            }
            catch { MiniJson.Add(result, "parents_available", false); }
            try
            {
                var ctrl = Find(c, Customizer);
                if (ctrl != null)
                {
                    int count = AccessoryAdapter.GetSlotCount(c);
                    for (int slot = 0; slot < count; slot++)
                    {
                        var p = AccessoryAdapter.GetPart(c, slot);
                        if (p == null || p.type == 120 || !IsHair(ctrl, slot)) continue;
                        var row = MiniJson.NewObject();
                        MiniJson.Add(row, "slot", slot);
                        MiniJson.Add(row, "match_color", Call(ctrl, "GetColorMatch", slot));
                        MiniJson.Add(row, "gloss", Call(ctrl, "GetHairGloss", slot));
                        hairs.Add(row);
                    }
                }
                MiniJson.Add(result, "hair_customizer_available", ctrl != null);
            }
            catch { MiniJson.Add(result, "hair_customizer_available", false); }
            MiniJson.Add(result, "groups", groups);
            MiniJson.Add(result, "hair_accessories", hairs);
            return result;
        }

        // Only actual plugin data, not renderer positions or transient UI selection.
        internal static void Fingerprint(ChaControl c, StringBuilder sb)
        {
            try
            {
                var ctrl = Find(c, Parents);
                if (ctrl != null)
                    foreach (object g in Groups(ctrl))
                    {
                        sb.Append("|group:").Append(Parent(g));
                        foreach (int child in Children(g)) sb.Append(':').Append(child);
                    }
            }
            catch { sb.Append("|groups_unavailable"); }
            try
            {
                var ctrl = Find(c, Customizer);
                if (ctrl == null) return;
                var data = (IDictionary)Read(ctrl, "HairAccessories");
                var outfit = data[c.fileStatus.coordinateType] as IDictionary;
                if (outfit == null) return;
                foreach (DictionaryEntry item in outfit)
                    sb.Append("|hair_acc:").Append(item.Key).Append(':').Append(Read(item.Value, "ColorMatch")).Append(Read(item.Value, "HairGloss"));
            }
            catch { sb.Append("|hair_acc_unavailable"); }
        }

        internal sealed class Edit
        {
            internal string Kind;
            internal int Coordinate;
            internal readonly List<Member> Members = new List<Member>();
            internal object Group;
            internal readonly Dictionary<int, Vector3[]> Relative = new Dictionary<int, Vector3[]>();
            internal bool Match, Gloss, OldMatch, OldGloss, Initialized;
            internal Color[] Colors, AfterColors;
            internal Color Outline;
        }

        internal sealed class Member
        {
            internal int Slot, Type, Id;
            internal string Anchor;
            internal Vector3[] Before, After;
        }

        private static Member MemberAt(ChaControl c, int slot)
        {
            if (slot < 0 || slot >= AccessoryAdapter.GetSlotCount(c)) throw new ArgumentException("Slot outside accessory range.");
            var p = AccessoryAdapter.GetPart(c, slot);
            if (p == null || p.type == 120 || AccessoriesApi.GetAccessoryObject(c, slot) == null)
                throw new ArgumentException("Expected equipped slot: " + slot);
            return new Member { Slot = slot, Type = p.type, Id = p.id, Anchor = p.parentKey,
                Before = new[] { p.addMove[0,0], p.addMove[0,1], p.addMove[0,2] } };
        }

        private static object Controller(ChaControl c, string kind)
        {
            string type = kind == Hair ? Customizer : Parents;
            var ctrl = Find(c, type);
            if (ctrl == null) throw new ArgumentException("Controller unavailable: " + type);
            return ctrl;
        }

        internal static Edit Prepare(ChaControl c, string kind, Dictionary<string, object> req)
        {
            int root;
            if (!MiniJson.TryGetInt(req, kind == Hair ? "slot" : "parent_slot", out root)) throw new ArgumentException("Missing slot.");
            var ctrl = Controller(c, kind);
            var edit = new Edit { Kind = kind, Coordinate = c.fileStatus.coordinateType };
            var parent = MemberAt(c, root);
            edit.Members.Add(parent);
            if (kind == Hair)
            {
                if (!IsHair(ctrl, root)) throw new ArgumentException("Not a hair accessory. See character_state.kitbash.hair_accessories.");
                object match, gloss;
                if (!req.TryGetValue("match_color", out match) || !(match is bool) || !req.TryGetValue("gloss", out gloss) || !(gloss is bool))
                    throw new ArgumentException("Expected match_color and gloss booleans.");
                edit.Match = (bool)match; edit.Gloss = (bool)gloss;
                edit.OldMatch = (bool)Call(ctrl, "GetColorMatch", root);
                edit.OldGloss = (bool)Call(ctrl, "GetHairGloss", root);
                edit.Outline = (Color)Call(ctrl, "GetOutlineColor", root);
                edit.Colors = (Color[])AccessoryAdapter.GetPart(c, root).color.Clone();
                return edit;
            }
            IList groups = Groups(ctrl);
            var ids = new List<int>();
            if (kind == Create)
            {
                object raw;
                var items = req.TryGetValue("children", out raw) ? raw as List<object> : null;
                if (items == null || items.Count < 1 || items.Count > 19) throw new ArgumentException("Expected 1..19 children.");
                foreach (object item in items)
                {
                    if (!(item is long || item is int) || Convert.ToInt64(item) < 0 || Convert.ToInt64(item) > int.MaxValue)
                        throw new ArgumentException("Invalid child index.");
                    ids.Add(Convert.ToInt32(item));
                }
                var type = ctrl.GetType().Assembly.GetType("Accessory_Parents.Custom_Name", true);
                edit.Group = Activator.CreateInstance(type, new object[] { "MCP " + root, root, ids });
            }
            else
            {
                foreach (object g in groups) if (Parent(g) == root) { edit.Group = g; ids.AddRange(Children(g)); break; }
                if (ids.Count < 1 || ids.Count > 19) throw new ArgumentException("Expected a flat parent group with 1..19 children.");
            }
            var seen = new HashSet<int> { root };
            foreach (int id in ids)
            {
                if (!seen.Add(id)) throw new ArgumentException("Duplicate slot or self-parenting.");
                var child = MemberAt(c, id);
                if (child.Anchor != parent.Anchor) throw new ArgumentException("Group members must share a built-in attachment point.");
                edit.Members.Add(child);
            }
            if (!AccessoryAdapter.IsValidBuiltinParentKey(parent.Anchor)) throw new ArgumentException("Unsupported attachment point.");
            foreach (object g in groups)
            {
                if (kind == Move && ReferenceEquals(g, edit.Group)) continue;
                if (seen.Contains(Parent(g)) || Children(g).Exists(seen.Contains))
                    throw new ArgumentException("Overlapping or nested groups are not supported.");
            }
            if (kind == Create)
            {
                var rel = (Dictionary<int, Vector3[]>)Read(ctrl, "Relative_Data");
                foreach (int id in seen) if (rel.ContainsKey(id)) edit.Relative[id] = (Vector3[])rel[id].Clone();
            }
            else
            {
                Vector3 shift, angles;
                double factor;
                if (!AccessoryAdapter.TryReadVec3(req, "translation", -100, 100, out shift) ||
                    !AccessoryAdapter.TryReadVec3(req, "rotation", -360, 360, out angles) ||
                    !MiniJson.TryGetDouble(req, "scale", out factor) || !(factor >= .1 && factor <= 10))
                    throw new ArgumentException("Invalid group transform.");
                var pivot = parent.Before[0];
                var turn = Quaternion.Euler(angles);
                foreach (var m in edit.Members)
                {
                    var info = c.lstCtrl.GetListInfo((ChaListDefine.CategoryNo)m.Type, m.Id);
                    if (info == null || info.GetInfoInt(ChaListDefine.KeyType.HideHair) == 1) throw new ArgumentException("Non-movable accessory.");
                    var pos = pivot + shift + turn * ((m.Before[0] - pivot) * (float)factor);
                    var scale = m.Before[2] * (float)factor;
                    for (int i = 0; i < 3; i++)
                        if (!(Mathf.Abs(pos[i]) <= 100 && scale[i] >= .01f && scale[i] <= 10))
                            throw new ArgumentException("Group member would exceed transform bounds: " + m.Slot);
                    var rot = angles == Vector3.zero ? m.Before[1] : (turn * Quaternion.Euler(m.Before[1])).eulerAngles;
                    m.After = new[] { pos, rot, scale };
                }
            }
            return edit;
        }

        private static void Link(object ctrl, Edit edit, bool restore)
        {
            var groups = Groups(ctrl);
            var rel = (Dictionary<int, Vector3[]>)Read(ctrl, "Relative_Data");
            if (restore) groups.Remove(edit.Group); else groups.Add(edit.Group);
            Call(ctrl, "UpdateRelations");
            foreach (var m in edit.Members)
            {
                if (!restore) Call(ctrl, "Save_Relative_Data", m.Slot);
                else if (edit.Relative.ContainsKey(m.Slot)) rel[m.Slot] = edit.Relative[m.Slot];
                else rel.Remove(m.Slot);
            }
            Call(ctrl, "Update_Old_Parents");
            Call(ctrl, "Update_Drop_boxes");
        }

        private static void Write(ChaControl c, Edit edit, bool restore)
        {
            var ctrl = Controller(c, edit.Kind);
            if (edit.Kind == Create) { Link(ctrl, edit, restore); return; }
            var slots = new List<int>();
            foreach (var m in edit.Members)
            {
                var p = AccessoryAdapter.GetPart(c, m.Slot);
                slots.Add(m.Slot);
                if (edit.Kind == Move)
                {
                    for (int i = 0; i < 3; i++) p.addMove[0,i] = (restore ? m.Before : m.After)[i];
                    if (!c.UpdateAccessoryMoveFromInfo(m.Slot)) throw new InvalidOperationException("Group transform rejected: " + m.Slot);
                }
                else
                {
                    if (!restore) edit.Initialized = (bool)Call(ctrl, "InitHairAccessoryInfo", m.Slot);
                    Call(ctrl, "SetColorMatch", restore ? edit.OldMatch : edit.Match, m.Slot);
                    Call(ctrl, "SetHairGloss", restore ? edit.OldGloss : edit.Gloss, m.Slot);
                    if (restore)
                    {
                        Call(ctrl, "SetOutlineColor", edit.Outline, m.Slot);
                        Array.Copy(edit.Colors, p.color, edit.Colors.Length);
                        c.ChangeAccessoryColor(m.Slot);
                    }
                    Call(ctrl, "UpdateAccessory", m.Slot, !restore);
                    if (restore && edit.Initialized) Call(ctrl, "RemoveHairAccessoryInfo", m.Slot);
                    if (!restore) edit.AfterColors = (Color[])p.color.Clone();
                }
            }
            AccessoryAdapter.SyncAccessoryUi(c, MakerAPI.GetMakerBase(), slots);
        }

        internal static bool Matches(ChaControl c, Edit edit)
        {
            if (c.fileStatus.coordinateType != edit.Coordinate) return false;
            var ctrl = Controller(c, edit.Kind);
            int root = edit.Members[0].Slot;
            if (edit.Kind != Hair && (!Groups(ctrl).Contains(edit.Group) || Parent(edit.Group) != root || Children(edit.Group).Count != edit.Members.Count - 1)) return false;
            for (int i = 0; i < edit.Members.Count; i++)
            {
                var m = edit.Members[i];
                var p = AccessoryAdapter.GetPart(c, m.Slot);
                if (p == null || p.type != m.Type || p.id != m.Id || p.parentKey != m.Anchor) return false;
                if (i > 0 && Children(edit.Group)[i - 1] != m.Slot) return false;
                if (edit.Kind == Move)
                    for (int k = 0; k < 3; k++) if (p.addMove[0,k] != m.After[k]) return false;
                if (edit.Kind == Hair)
                {
                    if (!IsHair(ctrl, root) || (bool)Call(ctrl, "GetColorMatch", root) != edit.Match || (bool)Call(ctrl, "GetHairGloss", root) != edit.Gloss) return false;
                    for (int k = 0; k < p.color.Length; k++) if (p.color[k] != edit.AfterColors[k]) return false;
                }
            }
            return true;
        }

        internal static void Apply(ChaControl c, Edit edit, ref bool needsResync)
        {
            try
            {
                Write(c, edit, false);
                if (!Matches(c, edit)) throw new InvalidOperationException("Kitbash readback mismatch.");
            }
            catch
            {
                try { Restore(c, edit); } catch { needsResync = true; }
                throw;
            }
        }

        internal static void Restore(ChaControl c, Edit edit) { Write(c, edit, true); }
    }
}
