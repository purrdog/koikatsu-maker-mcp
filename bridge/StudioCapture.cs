using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using KKAPI.Maker;
using UnityEngine;

namespace KoikatsuMakerBridge
{
    internal sealed class StudioOptions
    {
        public string View = "face";
        public int AccessorySlot = -1;
        public float Yaw = 0f;
        public float Pitch = 0f;
        public int Size = PreviewRenderer.DefaultSize;
        public float HeadYaw = 0f;

        public bool Studio = false;
        public string Background = "maker";
        public bool UseSolidBackground = false;
        public Color SolidBackgroundColor = new Color(0.5f, 0.5f, 0.5f, 1f);

        public string Expression = "keep";
        public string Gaze = "keep";

        public bool HasLightAngle = false;
        public float LightYaw = 25f;
        public float LightPitch = 20f;
        public bool HasLightColor = false;
        public Color LightColor = Color.white;
        public bool HasLightIntensity = false;
        public float LightIntensity = 1f;

        public bool HasLightOverride
        {
            get { return HasLightAngle || HasLightColor || HasLightIntensity; }
        }

        public static StudioOptions Parse(Dictionary<string, object> req)
        {
            var opts = new StudioOptions();

            string view = MiniJson.GetString(req, "view", "face").Trim().ToLowerInvariant();
            if (view == "face" || view == "body" || view == "eyes" || view == "hair" ||
                view == "upper_body" || view == "skirt")
            {
                opts.View = view;
            }
            else if (view.StartsWith("accessory:", StringComparison.Ordinal))
            {
                string slotStr = view.Substring("accessory:".Length);
                int slot;
                if (!int.TryParse(slotStr, NumberStyles.None, CultureInfo.InvariantCulture, out slot) || slot < 0 || slot > 999)
                {
                    throw new ArgumentException("accessory:<slot> requires a non-negative integer slot.");
                }
                opts.View = "accessory:" + slot.ToString(CultureInfo.InvariantCulture);
                opts.AccessorySlot = slot;
            }
            else
            {
                throw new ArgumentException("view must be 'face', 'body', 'eyes', 'hair', 'upper_body', 'skirt', or 'accessory:<slot>'.");
            }

            opts.Yaw = ReadOptionalFloat(req, "yaw", 0f, -180f, 180f);
            opts.Pitch = ReadOptionalFloat(req, "pitch", 0f, -45f, 45f);
            opts.HeadYaw = ReadOptionalFloat(req, "head_yaw", 0f, -45f, 45f);

            if (req.ContainsKey("size") && req["size"] != null)
            {
                int sz;
                if (!MiniJson.TryGetInt(req, "size", out sz) || sz < PreviewRenderer.MinSize || sz > PreviewRenderer.MaxSize)
                {
                    throw new ArgumentException("size must be an integer in [" + PreviewRenderer.MinSize + ", " + PreviewRenderer.MaxSize + "].");
                }
                opts.Size = sz;
            }

            object studioObj;
            if (req.TryGetValue("studio", out studioObj) && studioObj != null)
            {
                if (!(studioObj is bool)) throw new ArgumentException("studio must be a boolean.");
                opts.Studio = (bool)studioObj;
            }

            // Apply studio=true defaults first; explicit options override them.
            string bg = MiniJson.GetString(req, "background", null);
            if (string.IsNullOrEmpty(bg)) bg = opts.Studio ? "neutral_gray" : "maker";
            ParseBackground(bg.Trim(), opts);

            string expr = MiniJson.GetString(req, "expression", null);
            if (string.IsNullOrEmpty(expr)) expr = opts.Studio ? "neutral" : "keep";
            expr = expr.Trim().ToLowerInvariant();
            if (expr != "keep" && expr != "neutral" && expr != "smile" && expr != "happy_closed" && expr != "open_mouth")
            {
                throw new ArgumentException("expression must be 'keep', 'neutral', 'smile', 'happy_closed', or 'open_mouth'.");
            }
            opts.Expression = expr;

            string gaze = MiniJson.GetString(req, "gaze", null);
            if (string.IsNullOrEmpty(gaze)) gaze = opts.Studio ? "front" : "keep";
            gaze = gaze.Trim().ToLowerInvariant();
            if (gaze != "keep" && gaze != "front" && gaze != "camera")
            {
                throw new ArgumentException("gaze must be 'keep', 'front', or 'camera'.");
            }
            opts.Gaze = gaze;

            bool hasYaw = req.ContainsKey("light_yaw") && req["light_yaw"] != null;
            bool hasPitch = req.ContainsKey("light_pitch") && req["light_pitch"] != null;
            if (hasYaw || hasPitch || opts.Studio)
            {
                opts.HasLightAngle = true;
                opts.LightYaw = hasYaw ? ReadOptionalFloat(req, "light_yaw", 25f, -180f, 180f) : 25f;
                opts.LightPitch = hasPitch ? ReadOptionalFloat(req, "light_pitch", 20f, -60f, 85f) : 20f;
            }

            string lColor = MiniJson.GetString(req, "light_color", null);
            if (!string.IsNullOrEmpty(lColor))
            {
                Color parsed;
                if (!TryParseRgbHex(lColor.Trim(), out parsed))
                {
                    throw new ArgumentException("light_color must be #RRGGBB.");
                }
                opts.HasLightColor = true;
                opts.LightColor = parsed;
            }
            else if (opts.Studio)
            {
                opts.HasLightColor = true;
                opts.LightColor = Color.white;
            }

            if (req.ContainsKey("light_intensity") && req["light_intensity"] != null)
            {
                opts.HasLightIntensity = true;
                opts.LightIntensity = ReadOptionalFloat(req, "light_intensity", 1f, 0.1f, 3.0f);
            }

            return opts;
        }

        private static float ReadOptionalFloat(Dictionary<string, object> req, string key, float defaultVal, float min, float max)
        {
            if (!req.ContainsKey(key) || req[key] == null) return defaultVal;
            double v;
            if (!MiniJson.TryGetDouble(req, key, out v) || double.IsNaN(v) || double.IsInfinity(v) || v < min || v > max)
            {
                throw new ArgumentException(key + " must be a finite number in [" +
                    min.ToString(CultureInfo.InvariantCulture) + ", " + max.ToString(CultureInfo.InvariantCulture) + "].");
            }
            return (float)v;
        }

        private static void ParseBackground(string raw, StudioOptions opts)
        {
            string low = raw.ToLowerInvariant();
            if (low == "maker")
            {
                opts.Background = "maker";
                opts.UseSolidBackground = false;
                return;
            }
            if (low == "neutral_gray" || low == "studio")
            {
                opts.Background = "neutral_gray";
                opts.UseSolidBackground = true;
                opts.SolidBackgroundColor = new Color(0.50f, 0.50f, 0.50f, 1f);
                return;
            }
            if (low == "dark_gray")
            {
                opts.Background = "dark_gray";
                opts.UseSolidBackground = true;
                opts.SolidBackgroundColor = new Color(72f / 255f, 74f / 255f, 82f / 255f, 1f);
                return;
            }
            if (low == "light_gray")
            {
                opts.Background = "light_gray";
                opts.UseSolidBackground = true;
                opts.SolidBackgroundColor = new Color(212f / 255f, 214f / 255f, 220f / 255f, 1f);
                return;
            }
            Color c;
            if (TryParseRgbHex(raw, out c))
            {
                opts.Background = raw.ToUpperInvariant();
                opts.UseSolidBackground = true;
                opts.SolidBackgroundColor = c;
                return;
            }
            throw new ArgumentException("background must be 'maker', 'neutral_gray', 'dark_gray', 'light_gray', or '#RRGGBB'.");
        }

        internal static bool TryParseRgbHex(string hex, out Color color)
        {
            color = Color.white;
            if (string.IsNullOrEmpty(hex) || hex.Length != 7 || hex[0] != '#') return false;
            int r, g, b;
            if (!int.TryParse(hex.Substring(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out r)) return false;
            if (!int.TryParse(hex.Substring(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out g)) return false;
            if (!int.TryParse(hex.Substring(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b)) return false;
            color = new Color(r / 255f, g / 255f, b / 255f, 1f);
            return true;
        }
    }

    internal static class StudioCapture
    {
        private const int VertexBudget = 500000;

        private static readonly MethodInfo EyeMatUpdateMethod =
            typeof(EyeLookMaterialControll).GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly FieldInfo YureAddVecField =
            typeof(EyeLookMaterialControll).GetField("YureAddVec", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly FieldInfo YureAddScaleField =
            typeof(EyeLookMaterialControll).GetField("YureAddScale", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        internal static bool TryComputeExtendedView(
            ChaControl chaCtrl,
            StudioOptions opts,
            Bounds faceBounds,
            Bounds bodyBounds,
            out Bounds framingBounds,
            out float fov,
            out float pad,
            out Vector3 minHalf)
        {
            framingBounds = faceBounds;
            fov = 24f;
            pad = 1.25f;
            minHalf = new Vector3(0.11f, 0.12f, 0.08f);

            if (opts.View == "face" || opts.View == "body") return false;

            if (opts.View == "eyes")
            {
                var rends = new List<Renderer>();
                if (chaCtrl.rendEye != null) rends.AddRange(chaCtrl.rendEye);
                if (chaCtrl.rendEyelineUp != null) rends.Add(chaCtrl.rendEyelineUp);
                if (chaCtrl.rendEyebrow != null) rends.Add(chaCtrl.rendEyebrow);
                Bounds b;
                if (TryComputeTightRenderersBounds(rends, out b))
                {
                    framingBounds = b;
                }
                else
                {
                    Vector3 eyeCenter = faceBounds.center + new Vector3(0f, faceBounds.extents.y * 0.06f, faceBounds.extents.z * 0.25f);
                    framingBounds = new Bounds(eyeCenter, new Vector3(0.13f, 0.08f, 0.08f));
                }
                fov = 20f;
                pad = 1.15f;
                minHalf = new Vector3(0.055f, 0.032f, 0.025f);
                return true;
            }

            if (opts.View == "hair")
            {
                var rends = new List<Renderer>();
                if (chaCtrl.rendFace != null) rends.Add(chaCtrl.rendFace);
                for (int i = 0; i < 4; i++)
                {
                    ChaCustomHairComponent hc = null;
                    try { hc = chaCtrl.GetCustomHairComponent(i); } catch { }
                    if (hc != null && hc.rendHair != null) rends.AddRange(hc.rendHair);
                    if (chaCtrl.objHair != null && i < chaCtrl.objHair.Length && chaCtrl.objHair[i] != null)
                    {
                        rends.AddRange(chaCtrl.objHair[i].GetComponentsInChildren<Renderer>(false));
                    }
                }
                Bounds b;
                framingBounds = TryComputeTightRenderersBounds(rends, out b) ? b : faceBounds;
                fov = 25f;
                pad = 1.18f;
                minHalf = new Vector3(0.15f, 0.16f, 0.14f);
                return true;
            }

            if (opts.View == "upper_body")
            {
                var rends = new List<Renderer>();
                if (chaCtrl.rendFace != null) rends.Add(chaCtrl.rendFace);
                if (chaCtrl.objClothes != null && chaCtrl.objClothes.Length > 0 && chaCtrl.objClothes[0] != null)
                {
                    rends.AddRange(chaCtrl.objClothes[0].GetComponentsInChildren<Renderer>(false));
                }
                Bounds b;
                if (TryComputeTightRenderersBounds(rends, out b))
                {
                    // Expand slightly upward to include hair top over face.
                    b.Encapsulate(faceBounds.max);
                    framingBounds = b;
                }
                else
                {
                    float minY = bodyBounds.min.y + bodyBounds.size.y * 0.50f;
                    float maxY = bodyBounds.max.y;
                    framingBounds = new Bounds(
                        new Vector3(bodyBounds.center.x, (minY + maxY) * 0.5f, bodyBounds.center.z),
                        new Vector3(0.46f, Mathf.Max(0.45f, maxY - minY), 0.36f));
                }
                fov = 26f;
                pad = 1.16f;
                minHalf = new Vector3(0.18f, 0.22f, 0.14f);
                return true;
            }

            if (opts.View == "skirt")
            {
                var rends = new List<Renderer>();
                if (chaCtrl.objClothes != null && chaCtrl.objClothes.Length > 1 && chaCtrl.objClothes[1] != null)
                {
                    rends.AddRange(chaCtrl.objClothes[1].GetComponentsInChildren<Renderer>(false));
                }
                Bounds b;
                if (TryComputeTightRenderersBounds(rends, out b))
                {
                    framingBounds = b;
                }
                else
                {
                    float minY = bodyBounds.min.y + bodyBounds.size.y * 0.24f;
                    float maxY = bodyBounds.min.y + bodyBounds.size.y * 0.58f;
                    framingBounds = new Bounds(
                        new Vector3(bodyBounds.center.x, (minY + maxY) * 0.5f, bodyBounds.center.z),
                        new Vector3(0.40f, Mathf.Max(0.35f, maxY - minY), 0.36f));
                }
                fov = 25f;
                pad = 1.28f;
                minHalf = new Vector3(0.15f, 0.15f, 0.14f);
                return true;
            }

            if (opts.AccessorySlot >= 0)
            {
                int slot = opts.AccessorySlot;
                if (slot >= AccessoryAdapter.GetSlotCount(chaCtrl))
                {
                    throw new ArgumentException("Accessory slot " + slot + " is out of range.");
                }
                ChaFileAccessory.PartsInfo part = AccessoryAdapter.GetPart(chaCtrl, slot);
                if (part == null || part.type == 120)
                {
                    throw new ArgumentException("Accessory slot " + slot + " is empty.");
                }
                GameObject go = null;
                try { go = AccessoriesApi.GetAccessoryObject(chaCtrl, slot); } catch { }
                if (go == null && chaCtrl.objAccessory != null && slot < chaCtrl.objAccessory.Length) go = chaCtrl.objAccessory[slot];
                if (go == null)
                {
                    throw new ArgumentException("Accessory slot " + slot + " has no active GameObject.");
                }
                var rends = new List<Renderer>(go.GetComponentsInChildren<Renderer>(false));
                Bounds b;
                if (!TryComputeTightRenderersBounds(rends, out b))
                {
                    throw new ArgumentException("Accessory slot " + slot + " has no visible mesh renderers.");
                }
                framingBounds = b;
                fov = 22f;
                pad = 1.75f;
                minHalf = new Vector3(0.038f, 0.038f, 0.035f);
                return true;
            }

            return false;
        }

        internal static bool TryComputeTightRenderersBounds(List<Renderer> renderers, out Bounds bounds)
        {
            bounds = default(Bounds);
            if (renderers == null || renderers.Count == 0) return false;

            var seen = new HashSet<int>();
            Vector3 min = new Vector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
            Vector3 max = new Vector3(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
            int budget = VertexBudget;
            int totalPts = 0;
            Mesh scratch = new Mesh();
            try
            {
                for (int rIdx = 0; rIdx < renderers.Count; rIdx++)
                {
                    Renderer r = renderers[rIdx];
                    if (r == null || !r.enabled || !r.gameObject.activeInHierarchy) continue;
                    if (!seen.Add(r.GetInstanceID())) continue;

                    Vector3[] pts = ExtractWorldPoints(r, scratch, ref budget);
                    if (pts == null || pts.Length == 0) continue;
                    for (int i = 0; i < pts.Length; i++)
                    {
                        Vector3 p = pts[i];
                        if (float.IsNaN(p.x) || float.IsNaN(p.y) || float.IsNaN(p.z)) continue;
                        if (p.x < min.x) min.x = p.x;
                        if (p.y < min.y) min.y = p.y;
                        if (p.z < min.z) min.z = p.z;
                        if (p.x > max.x) max.x = p.x;
                        if (p.y > max.y) max.y = p.y;
                        if (p.z > max.z) max.z = p.z;
                        totalPts++;
                    }
                }
            }
            finally
            {
                UnityEngine.Object.Destroy(scratch);
            }

            if (totalPts == 0) return false;
            Vector3 size = max - min;
            if (size.x > 6f || size.y > 6f || size.z > 6f) return false;
            bounds = new Bounds((min + max) * 0.5f, size);
            return true;
        }

        private static Vector3[] ExtractWorldPoints(Renderer r, Mesh scratch, ref int budget)
        {
            var skinned = r as SkinnedMeshRenderer;
            var filter = skinned == null ? r.GetComponent<MeshFilter>() : null;
            Mesh source = skinned != null ? skinned.sharedMesh : (filter != null ? filter.sharedMesh : null);
            if (source == null || source.vertexCount == 0) return null;
            if (budget - source.vertexCount < 0) return null;
            budget -= source.vertexCount;

            if (skinned != null)
            {
                Vector3[] world = SkinWorld(skinned, source);
                if (world != null) return world;
                scratch.Clear();
                skinned.BakeMesh(scratch);
                Vector3[] baked = scratch.vertices;
                if (baked == null || baked.Length == 0) return null;
                Matrix4x4 trs = Matrix4x4.TRS(r.transform.position, r.transform.rotation, Vector3.one);
                for (int i = 0; i < baked.Length; i++) baked[i] = trs.MultiplyPoint3x4(baked[i]);
                return baked;
            }

            if (!source.isReadable)
            {
                // Fallback to static MeshFilter bounds transformed to world if unreadable.
                Bounds lb = source.bounds;
                Vector3 c = lb.center, e = lb.extents;
                Matrix4x4 m = r.localToWorldMatrix;
                return new[] {
                    m.MultiplyPoint3x4(c + new Vector3(-e.x, -e.y, -e.z)),
                    m.MultiplyPoint3x4(c + new Vector3( e.x, -e.y, -e.z)),
                    m.MultiplyPoint3x4(c + new Vector3(-e.x,  e.y, -e.z)),
                    m.MultiplyPoint3x4(c + new Vector3( e.x,  e.y, -e.z)),
                    m.MultiplyPoint3x4(c + new Vector3(-e.x, -e.y,  e.z)),
                    m.MultiplyPoint3x4(c + new Vector3( e.x, -e.y,  e.z)),
                    m.MultiplyPoint3x4(c + new Vector3(-e.x,  e.y,  e.z)),
                    m.MultiplyPoint3x4(c + new Vector3( e.x,  e.y,  e.z)),
                };
            }

            Vector3[] verts = source.vertices;
            Matrix4x4 l2w = r.localToWorldMatrix;
            for (int i = 0; i < verts.Length; i++) verts[i] = l2w.MultiplyPoint3x4(verts[i]);
            return verts;
        }

        private static Vector3[] SkinWorld(SkinnedMeshRenderer renderer, Mesh mesh)
        {
            if (!mesh.isReadable) return null;
            for (int i = 0; i < mesh.blendShapeCount; i++)
                if (Mathf.Abs(renderer.GetBlendShapeWeight(i)) > 1e-5f) return null;
            BoneWeight[] weights = mesh.boneWeights;
            Matrix4x4[] bind = mesh.bindposes;
            Transform[] bones = renderer.bones;
            if (weights.Length != mesh.vertexCount || bind.Length == 0 || bones.Length != bind.Length) return null;
            var xform = new Matrix4x4[bind.Length];
            for (int i = 0; i < bind.Length; i++)
                if (bones[i] != null) xform[i] = bones[i].localToWorldMatrix * bind[i];
            Vector3[] verts = mesh.vertices;
            for (int i = 0; i < verts.Length; i++)
            {
                BoneWeight w = weights[i];
                if (w.weight0 <= 0f || bones[w.boneIndex0] == null ||
                    (w.weight1 > 0f && bones[w.boneIndex1] == null) ||
                    (w.weight2 > 0f && bones[w.boneIndex2] == null) ||
                    (w.weight3 > 0f && bones[w.boneIndex3] == null)) return null;
                Vector3 v = verts[i];
                Vector3 p = xform[w.boneIndex0].MultiplyPoint3x4(v) * w.weight0;
                if (w.weight1 > 0f) p += xform[w.boneIndex1].MultiplyPoint3x4(v) * w.weight1;
                if (w.weight2 > 0f) p += xform[w.boneIndex2].MultiplyPoint3x4(v) * w.weight2;
                if (w.weight3 > 0f) p += xform[w.boneIndex3].MultiplyPoint3x4(v) * w.weight3;
                verts[i] = p;
            }
            return verts;
        }

        internal sealed class StudioScope : IDisposable
        {
            private readonly ChaControl _cha;

            // Light state
            private Light _dirLight;
            private Quaternion _savedLightRot;
            private Color _savedLightColor;
            private float _savedLightIntensity;
            private CorrectLightAngle _correctLight;
            private bool _savedCorrectLightEnabled;
            public bool LightApplied { get; private set; }

            // Expression state
            private bool _exprModified;
            private int _savedEbPtn, _savedEyPtn, _savedMoPtn;
            private float _savedEyOpen, _savedMoOpen;
            private bool _savedBlink, _savedMouthFixed;
            private float _savedEbFixed, _savedEyFixed, _savedMoFixed;
            public bool ExpressionApplied { get; private set; }

            // Gaze state
            private bool _gazeModified;
            private float[] _savedAngleH;
            private float _savedAngleV;
            private Vector2[] _savedYureVec;
            private Vector2[] _savedYureScale;
            public bool GazeApplied { get; private set; }

            public StudioScope(ChaControl cha)
            {
                _cha = cha;
            }

            public void ApplyExpression(StudioOptions opts)
            {
                if (_cha == null || opts.Expression == "keep" || _cha.fileStatus == null) return;

                _savedEbPtn = _cha.fileStatus.eyebrowPtn;
                _savedEyPtn = _cha.fileStatus.eyesPtn;
                _savedEyOpen = _cha.fileStatus.eyesOpenMax;
                _savedBlink = _cha.fileStatus.eyesBlink;
                _savedMoPtn = _cha.fileStatus.mouthPtn;
                _savedMoOpen = _cha.fileStatus.mouthOpenMax;
                _savedMouthFixed = _cha.fileStatus.mouthFixed;
                _savedEbFixed = _cha.eyebrowCtrl != null ? _cha.eyebrowCtrl.FixedRate : -1f;
                _savedEyFixed = _cha.eyesCtrl != null ? _cha.eyesCtrl.FixedRate : -1f;
                _savedMoFixed = _cha.mouthCtrl != null ? _cha.mouthCtrl.FixedRate : -1f;
                _exprModified = true;

                int eb = 0, ey = 0, mo = 0;
                float eyOpen = 1f, moOpen = 0f;
                if (opts.Expression == "neutral")
                {
                    eb = 0; ey = 0; eyOpen = 1f; mo = 0; moOpen = 0f;
                }
                else if (opts.Expression == "smile")
                {
                    eb = 1; ey = 0; eyOpen = 1f; mo = 1; moOpen = 0.65f;
                }
                else if (opts.Expression == "happy_closed")
                {
                    eb = 1; ey = 1; eyOpen = 0f; mo = 1; moOpen = 0.75f;
                }
                else if (opts.Expression == "open_mouth")
                {
                    eb = 0; ey = 0; eyOpen = 1f; mo = 0; moOpen = 1.0f;
                }

                _cha.ChangeEyebrowPtn(eb, false);
                _cha.ChangeEyesPtn(ey, false);
                _cha.ChangeEyesBlinkFlag(false);
                _cha.ChangeEyesOpenMax(eyOpen);
                _cha.ChangeMouthPtn(mo, false);
                _cha.ChangeMouthOpenMax(moOpen);
                _cha.ChangeMouthFixed(true);

                if (_cha.eyebrowCtrl != null)
                {
                    _cha.eyebrowCtrl.FixedRate = 1f;
                    _cha.eyebrowCtrl.CalculateBlendShape();
                }
                if (_cha.eyesCtrl != null)
                {
                    _cha.eyesCtrl.FixedRate = eyOpen;
                    _cha.eyesCtrl.CalculateBlendShape();
                }
                if (_cha.mouthCtrl != null)
                {
                    _cha.mouthCtrl.FixedRate = moOpen;
                    _cha.mouthCtrl.CalculateBlendShape();
                    _cha.mouthCtrl.AdjustWidthScale();
                }
                ExpressionApplied = true;
            }

            public void ApplyGazeAndLight(StudioOptions opts, Camera camMain, Vector3 baseForward)
            {
                if (_cha != null && opts.Gaze != "keep" && _cha.eyeLookCtrl != null && _cha.eyeLookCtrl.eyeLookScript != null)
                {
                    EyeLookCalc calc = _cha.eyeLookCtrl.eyeLookScript;
                    if (calc.angleHRate != null && calc.angleHRate.Length >= 2)
                    {
                        _savedAngleH = (float[])calc.angleHRate.Clone();
                        _savedAngleV = calc.angleVRate;
                        SaveEyeShake();
                        _gazeModified = true;

                        float hRate = 0f;
                        float vRate = 0f;
                        if (opts.Gaze == "camera" && camMain != null)
                        {
                            Transform headTf = _cha.objHeadBone != null ? _cha.objHeadBone.transform : _cha.transform;
                            Vector3 toCam = (camMain.transform.position - headTf.position).normalized;
                            Vector3 localDir = headTf.InverseTransformDirection(toCam);
                            float yawDeg = Mathf.Atan2(localDir.x, Mathf.Max(0.001f, localDir.z)) * Mathf.Rad2Deg;
                            float pitchDeg = Mathf.Asin(Mathf.Clamp(localDir.y, -1f, 1f)) * Mathf.Rad2Deg;
                            hRate = Mathf.Clamp(yawDeg / 45f, -1f, 1f);
                            vRate = Mathf.Clamp(pitchDeg / 35f, -1f, 1f);
                        }

                        calc.angleHRate[0] = hRate;
                        calc.angleHRate[1] = hRate;
                        calc.angleVRate = vRate;
                        ZeroEyeShakeAndRefresh();
                        GazeApplied = true;
                    }
                }

                if (opts.HasLightOverride)
                {
                    Light[] lights = UnityEngine.Object.FindObjectsOfType<Light>();
                    Light best = null;
                    for (int i = 0; i < lights.Length; i++)
                    {
                        Light l = lights[i];
                        if (l != null && l.enabled && l.gameObject.activeInHierarchy && l.type == LightType.Directional)
                        {
                            best = l;
                            break;
                        }
                    }
                    if (best != null)
                    {
                        _dirLight = best;
                        _savedLightRot = best.transform.rotation;
                        _savedLightColor = best.color;
                        _savedLightIntensity = best.intensity;
                        _correctLight = best.GetComponent<CorrectLightAngle>();
                        if (_correctLight != null)
                        {
                            _savedCorrectLightEnabled = _correctLight.enabled;
                            _correctLight.enabled = false;
                        }

                        if (opts.HasLightAngle)
                        {
                            Vector3 horiz = Quaternion.AngleAxis(opts.LightYaw, Vector3.up) * baseForward;
                            Vector3 rightAxis = Vector3.Cross(Vector3.up, horiz);
                            if (rightAxis.sqrMagnitude < 1e-6f) rightAxis = Vector3.right;
                            rightAxis.Normalize();
                            Vector3 fromDir = (Quaternion.AngleAxis(-opts.LightPitch, rightAxis) * horiz).normalized;
                            best.transform.rotation = Quaternion.LookRotation(-fromDir, Vector3.up);
                        }
                        if (opts.HasLightColor) best.color = opts.LightColor;
                        if (opts.HasLightIntensity) best.intensity = opts.LightIntensity;
                        LightApplied = true;
                    }
                }
            }

            private void SaveEyeShake()
            {
                if (_cha.eyeLookMatCtrl == null) return;
                int n = _cha.eyeLookMatCtrl.Length;
                _savedYureVec = new Vector2[n];
                _savedYureScale = new Vector2[n];
                for (int i = 0; i < n; i++)
                {
                    EyeLookMaterialControll em = _cha.eyeLookMatCtrl[i];
                    if (em == null) continue;
                    if (YureAddVecField != null) _savedYureVec[i] = (Vector2)YureAddVecField.GetValue(em);
                    if (YureAddScaleField != null) _savedYureScale[i] = (Vector2)YureAddScaleField.GetValue(em);
                }
            }

            private void ZeroEyeShakeAndRefresh()
            {
                if (_cha.eyeLookMatCtrl == null) return;
                for (int i = 0; i < _cha.eyeLookMatCtrl.Length; i++)
                {
                    EyeLookMaterialControll em = _cha.eyeLookMatCtrl[i];
                    if (em == null) continue;
                    if (YureAddVecField != null) YureAddVecField.SetValue(em, Vector2.zero);
                    if (YureAddScaleField != null) YureAddScaleField.SetValue(em, Vector2.zero);
                    if (EyeMatUpdateMethod != null) EyeMatUpdateMethod.Invoke(em, null);
                }
            }

            private void RestoreEyeShakeAndRefresh()
            {
                if (_cha.eyeLookMatCtrl == null) return;
                for (int i = 0; i < _cha.eyeLookMatCtrl.Length; i++)
                {
                    EyeLookMaterialControll em = _cha.eyeLookMatCtrl[i];
                    if (em == null) continue;
                    if (_savedYureVec != null && i < _savedYureVec.Length && YureAddVecField != null)
                        YureAddVecField.SetValue(em, _savedYureVec[i]);
                    if (_savedYureScale != null && i < _savedYureScale.Length && YureAddScaleField != null)
                        YureAddScaleField.SetValue(em, _savedYureScale[i]);
                    if (EyeMatUpdateMethod != null) EyeMatUpdateMethod.Invoke(em, null);
                }
            }

            public void Dispose()
            {
                if (_dirLight != null)
                {
                    _dirLight.transform.rotation = _savedLightRot;
                    _dirLight.color = _savedLightColor;
                    _dirLight.intensity = _savedLightIntensity;
                    if (_correctLight != null) _correctLight.enabled = _savedCorrectLightEnabled;
                    _dirLight = null;
                }

                if (_gazeModified && _cha != null && _cha.eyeLookCtrl != null && _cha.eyeLookCtrl.eyeLookScript != null)
                {
                    EyeLookCalc calc = _cha.eyeLookCtrl.eyeLookScript;
                    if (_savedAngleH != null && calc.angleHRate != null)
                    {
                        for (int i = 0; i < _savedAngleH.Length && i < calc.angleHRate.Length; i++)
                            calc.angleHRate[i] = _savedAngleH[i];
                    }
                    calc.angleVRate = _savedAngleV;
                    RestoreEyeShakeAndRefresh();
                    _gazeModified = false;
                }

                if (_exprModified && _cha != null)
                {
                    _cha.ChangeEyebrowPtn(_savedEbPtn, false);
                    _cha.ChangeEyesPtn(_savedEyPtn, false);
                    _cha.ChangeEyesBlinkFlag(_savedBlink);
                    _cha.ChangeEyesOpenMax(_savedEyOpen);
                    _cha.ChangeMouthPtn(_savedMoPtn, false);
                    _cha.ChangeMouthOpenMax(_savedMoOpen);
                    _cha.ChangeMouthFixed(_savedMouthFixed);

                    if (_cha.eyebrowCtrl != null)
                    {
                        _cha.eyebrowCtrl.FixedRate = _savedEbFixed;
                        _cha.eyebrowCtrl.CalculateBlendShape();
                    }
                    if (_cha.eyesCtrl != null)
                    {
                        _cha.eyesCtrl.FixedRate = _savedEyFixed;
                        _cha.eyesCtrl.CalculateBlendShape();
                    }
                    if (_cha.mouthCtrl != null)
                    {
                        _cha.mouthCtrl.FixedRate = _savedMoFixed;
                        _cha.mouthCtrl.CalculateBlendShape();
                        _cha.mouthCtrl.AdjustWidthScale();
                    }
                    _exprModified = false;
                }
            }
        }
    }
}
