using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using KKAPI.Maker;
using UnityEngine;

namespace KoikatsuMakerBridge
{
    // A positive kind is a catalog category, 0 is a color, -1 a normalized slider.
    internal static class FaceDetailAdapter
    {
        internal sealed class Field
        {
            internal readonly string Key;
            internal readonly int Kind;
            internal readonly Func<ChaControl, object> Read;
            internal readonly Action<ChaControl, object> Write;
            internal Field(string key, int kind, Func<ChaControl, object> read, Action<ChaControl, object> write)
            {
                Key = key; Kind = kind; Read = read; Write = write;
            }
        }

        private static readonly Field[] Fields = {
            new Field("eyebrow", 406, c => c.fileFace.eyebrowId, (c,v) => c.fileFace.eyebrowId = (int)v),
            new Field("eyebrow_color", 0, c => c.fileFace.eyebrowColor, (c,v) => c.fileFace.eyebrowColor = (Color)v),
            new Field("eyeline_up", 412, c => c.fileFace.eyelineUpId, (c,v) => c.fileFace.eyelineUpId = (int)v),
            new Field("eyeline_down", 413, c => c.fileFace.eyelineDownId, (c,v) => c.fileFace.eyelineDownId = (int)v),
            new Field("eyeline_color", 0, c => c.fileFace.eyelineColor, (c,v) => c.fileFace.eyelineColor = (Color)v),
            new Field("highlight_up", 410, c => c.fileFace.hlUpId, (c,v) => c.fileFace.hlUpId = (int)v),
            new Field("highlight_down", 411, c => c.fileFace.hlDownId, (c,v) => c.fileFace.hlDownId = (int)v),
            new Field("highlight_up_color", 0, c => c.fileFace.hlUpColor, (c,v) => c.fileFace.hlUpColor = (Color)v),
            new Field("highlight_down_color", 0, c => c.fileFace.hlDownColor, (c,v) => c.fileFace.hlDownColor = (Color)v),
            new Field("highlight_up_y", -1, c => c.fileFace.hlUpY, (c,v) => c.fileFace.hlUpY = (float)v),
            new Field("highlight_down_y", -1, c => c.fileFace.hlDownY, (c,v) => c.fileFace.hlDownY = (float)v),
            new Field("pupil_width", -1, c => c.fileFace.pupilWidth, (c,v) => c.fileFace.pupilWidth = (float)v),
            new Field("pupil_height", -1, c => c.fileFace.pupilHeight, (c,v) => c.fileFace.pupilHeight = (float)v),
            new Field("pupil_x", -1, c => c.fileFace.pupilX, (c,v) => c.fileFace.pupilX = (float)v),
            new Field("pupil_y", -1, c => c.fileFace.pupilY, (c,v) => c.fileFace.pupilY = (float)v),
            new Field("eyeshadow", 401, c => c.fileFace.baseMakeup.eyeshadowId, (c,v) => c.fileFace.baseMakeup.eyeshadowId = (int)v),
            new Field("eyeshadow_color", 0, c => c.fileFace.baseMakeup.eyeshadowColor, (c,v) => c.fileFace.baseMakeup.eyeshadowColor = (Color)v),
            new Field("cheek", 402, c => c.fileFace.baseMakeup.cheekId, (c,v) => c.fileFace.baseMakeup.cheekId = (int)v),
            new Field("cheek_color", 0, c => c.fileFace.baseMakeup.cheekColor, (c,v) => c.fileFace.baseMakeup.cheekColor = (Color)v),
            new Field("lip", 403, c => c.fileFace.baseMakeup.lipId, (c,v) => c.fileFace.baseMakeup.lipId = (int)v),
            new Field("lip_color", 0, c => c.fileFace.baseMakeup.lipColor, (c,v) => c.fileFace.baseMakeup.lipColor = (Color)v),
            new Field("skin_color", 0, c => c.fileBody.skinMainColor, (c,v) => c.fileBody.skinMainColor = (Color)v),
            new Field("skin_shadow", 0, c => c.fileBody.skinSubColor, (c,v) => c.fileBody.skinSubColor = (Color)v),
            new Field("skin_gloss", -1, c => c.fileBody.skinGlossPower, (c,v) => c.fileBody.skinGlossPower = (float)v),
            new Field("iris_left", 408, c => c.fileFace.pupil[0].id, (c,v) => c.fileFace.pupil[0].id = (int)v),
            new Field("iris_left_color", 0, c => c.fileFace.pupil[0].baseColor, (c,v) => c.fileFace.pupil[0].baseColor = (Color)v),
            new Field("iris_left_sub_color", 0, c => c.fileFace.pupil[0].subColor, (c,v) => c.fileFace.pupil[0].subColor = (Color)v),
            new Field("iris_right", 408, c => c.fileFace.pupil[1].id, (c,v) => c.fileFace.pupil[1].id = (int)v),
            new Field("iris_right_color", 0, c => c.fileFace.pupil[1].baseColor, (c,v) => c.fileFace.pupil[1].baseColor = (Color)v),
            new Field("iris_right_sub_color", 0, c => c.fileFace.pupil[1].subColor, (c,v) => c.fileFace.pupil[1].subColor = (Color)v),
        };

        internal sealed class Change
        {
            internal Field Target;
            internal object Before, After;
        }

        private static string Id(int category, int local)
        {
            string source, guid;
            int original;
            return AssetCatalogAdapter.BuildPermanentAssetId(category, local, out source, out guid, out original);
        }

        private static bool Override(ChaControl c) { return c.nowCoordinate != null && c.nowCoordinate.enableMakeup; }

        internal static List<KeyValuePair<string, object>> Describe(ChaControl c)
        {
            var result = MiniJson.NewObject();
            MiniJson.Add(result, "coordinate_makeup_override", Override(c));
            MiniJson.Add(result, "iris_linked", c.fileFace.isPupilSameSetting);
            foreach (var field in Fields)
            {
                object v = field.Read(c);
                if (field.Kind > 0) v = Id(field.Kind, (int)v);
                else if (field.Kind == 0) v = "#" + ColorUtility.ToHtmlStringRGBA((Color)v);
                MiniJson.Add(result, field.Key, v);
            }
            return result;
        }

        internal static void Fingerprint(ChaControl c, StringBuilder sb)
        {
            sb.Append("|face_details:").Append(Override(c)).Append(c.fileFace.isPupilSameSetting);
            foreach (var f in Fields)
            {
                object v = f.Read(c);
                if (f.Kind == 0) sb.Append(ColorUtility.ToHtmlStringRGBA((Color)v));
                else if (f.Kind < 0) sb.Append(((float)v).ToString("R", CultureInfo.InvariantCulture));
                else sb.Append((int)v);
                sb.Append(',');
            }
        }

        private static bool Makeup(string key)
        {
            return key.StartsWith("eyeshadow") || key.StartsWith("cheek") || key.StartsWith("lip");
        }

        internal static List<Change> Prepare(ChaControl c, Dictionary<string, object> edits)
        {
            if (edits == null || edits.Count == 0) throw new ArgumentException("Expected face detail fields.");
            var changes = new List<Change>();
            foreach (var field in Fields)
            {
                object input;
                if (!edits.TryGetValue(field.Key, out input)) continue;
                if (Makeup(field.Key) && Override(c)) throw new ArgumentException("Coordinate makeup overrides base makeup.");
                if (field.Key.StartsWith("iris_") && c.fileFace.isPupilSameSetting)
                {
                    object other;
                    string pair = field.Key.StartsWith("iris_left") ? field.Key.Replace("left", "right") : field.Key.Replace("right", "left");
                    if (!edits.TryGetValue(pair, out other) || !object.Equals(input, other))
                        throw new ArgumentException("Linked eyes require identical left and right edits.");
                }
                var change = new Change { Target = field, Before = field.Read(c) };
                if (field.Kind > 0)
                {
                    AssetCatalogAdapter.ResolvedAsset asset;
                    string error;
                    string id = input as string;
                    if (!AssetCatalogAdapter.TryResolveAssetId(c, id, out asset, out error)) throw new ArgumentException(error);
                    if (asset.Category != field.Kind || Id(field.Kind, asset.LocalId) != id)
                        throw new ArgumentException("Incorrect asset category or non-canonical ID: " + field.Key);
                    change.After = asset.LocalId;
                }
                else if (field.Kind == 0)
                {
                    Color color;
                    string hex = input as string;
                    if (hex == null || (hex.Length != 7 && hex.Length != 9) || hex[0] != '#' || !ColorUtility.TryParseHtmlString(hex, out color))
                        throw new ArgumentException("Use #RRGGBB or #RRGGBBAA.");
                    if (hex.Length == 7) color.a = ((Color)change.Before).a;
                    change.After = color;
                }
                else
                {
                    double n;
                    if (!MiniJson.TryGetDouble(edits, field.Key, out n) || !(n >= 0 && n <= 1))
                        throw new ArgumentException(field.Key + " must be between 0 and 1.");
                    change.After = (float)n;
                }
                changes.Add(change);
            }
            if (changes.Count != edits.Count) throw new ArgumentException("Unknown face detail field.");
            return changes;
        }

        private static void Write(ChaControl c, List<Change> changes, bool restore)
        {
            foreach (var change in changes) change.Target.Write(c, restore ? change.Before : change.After);
            bool iris = false, cheek = false, skin = false;
            foreach (var change in changes)
            {
                string key = change.Target.Key;
                bool ok = true;
                switch (key)
                {
                    case "eyebrow": ok = c.ChangeSettingEyebrow(); break;
                    case "eyebrow_color": ok = c.ChangeSettingEyebrowColor(); break;
                    case "eyeline_up": ok = c.ChangeSettingEyelineUp(); break;
                    case "eyeline_down": ok = c.ChangeSettingEyelineDown(); break;
                    case "eyeline_color": ok = c.ChangeSettingEyelineColor(); break;
                    case "highlight_up": ok = c.ChangeSettingEyeHiUp(); break;
                    case "highlight_down": ok = c.ChangeSettingEyeHiDown(); break;
                    case "highlight_up_color": ok = c.ChangeSettingEyeHiUpColor(); break;
                    case "highlight_down_color": ok = c.ChangeSettingEyeHiDownColor(); break;
                    case "highlight_up_y": ok = c.ChangeSettingEyeHLUpPosY(); break;
                    case "highlight_down_y": ok = c.ChangeSettingEyeHLDownPosY(); break;
                    case "pupil_width": ok = c.ChangeSettingEyeScaleWidth(); break;
                    case "pupil_height": ok = c.ChangeSettingEyeScaleHeight(); break;
                    case "pupil_x": ok = c.ChangeSettingEyePosX(); break;
                    case "pupil_y": ok = c.ChangeSettingEyePosY(); break;
                    case "eyeshadow": ok = c.ChangeSettingEyeShadow(); break;
                    case "eyeshadow_color": ok = c.ChangeSettingEyeShadowColor(); break;
                    case "lip": ok = c.ChangeSettingLip(); break;
                    case "lip_color": ok = c.ChangeSettingLipColor(); break;
                    case "skin_gloss": ok = c.ChangeSettingSkinGlossPower(); break;
                    case "cheek": case "cheek_color": cheek = true; break;
                    case "skin_color": case "skin_shadow": skin = true; break;
                    default: iris |= key.StartsWith("iris_"); break;
                }
                if (!ok) throw new InvalidOperationException("Maker rejected " + key);
            }
            if (iris && !c.ChangeSettingEye(true, true, true)) throw new InvalidOperationException("Iris update failed.");
            if (skin)
            {
                c.AddUpdateCMBodyColorFlags(true, true, false, false, false, false);
                if (!c.CreateBodyTexture()) throw new InvalidOperationException("Skin update failed.");
            }
            if (skin || cheek)
            {
                if (cheek) c.AddUpdateCMFaceTexFlags(false, false, false, false, true, false, false);
                c.AddUpdateCMFaceColorFlags(skin, skin, false, false, cheek, false, false);
                if (!c.CreateFaceTexture()) throw new InvalidOperationException("Face texture update failed.");
            }
            var ui = MakerAPI.GetMakerBase();
            if (ui != null)
            {
                ui.updateCvsFaceAll = true;
                ui.updateCvsBaseMakeup = true;
                if (skin) ui.updateCvsBodyAll = true;
            }
        }

        internal static bool Matches(ChaControl c, List<Change> changes)
        {
            foreach (var change in changes)
                if ((Override(c) && Makeup(change.Target.Key)) || !object.Equals(change.After, change.Target.Read(c))) return false;
            return true;
        }

        internal static void Apply(ChaControl c, List<Change> changes, ref bool needsResync)
        {
            try
            {
                Write(c, changes, false);
                if (!Matches(c, changes)) throw new InvalidOperationException("Face detail readback mismatch.");
            }
            catch
            {
                try { Restore(c, changes); }
                catch { needsResync = true; }
                throw;
            }
        }

        internal static void Restore(ChaControl c, List<Change> changes)
        {
            Write(c, changes, true);
            foreach (var change in changes)
                if (!object.Equals(change.Before, change.Target.Read(c))) throw new InvalidOperationException("Face restore mismatch.");
        }
    }
}
