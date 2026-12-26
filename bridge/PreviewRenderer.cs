using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using ChaCustom;
using KKAPI.Maker;
using UnityEngine;

namespace KoikatsuMakerBridge
{
    /// <summary>
    /// Captures clean UI-free preview PNGs of the active Maker character on the Unity main thread.
    /// All camera, guide-gizmo, and UI-visibility changes are unconditionally restored in finally.
    /// </summary>
    internal static class PreviewRenderer
    {
        public const int MinSize = 128;
        public const int MaxSize = 768;
        public const int DefaultSize = 512;
        public const int MaxPngBytes = 4 * 1024 * 1024;

        private static readonly FieldInfo CamCtrlField =
            typeof(CustomControl).GetField("camCtrl", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        private static readonly FieldInfo CamBgField =
            typeof(CustomCapture).GetField("camBG", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        public static List<KeyValuePair<string, object>> ReadCameraState(CustomBase customBase)
        {
            var camObj = MiniJson.NewObject();
            CustomControl customCtrl = customBase != null ? customBase.customCtrl : null;
            CameraControl_Ver2 camCtrl = GetCamCtrl(customCtrl);
            Camera camMain = GetMainCamera(customCtrl, camCtrl);

            MiniJson.Add(camObj, "available", camMain != null);
            MiniJson.Add(camObj, "hide_front_ui", customCtrl != null && customCtrl.hideFrontUI);
            if (camMain != null)
            {
                MiniJson.Add(camObj, "fov", camMain.fieldOfView);
                MiniJson.Add(camObj, "position", Vec3(camMain.transform.position));
                MiniJson.Add(camObj, "forward", Vec3(camMain.transform.forward));
            }
            else
            {
                MiniJson.Add(camObj, "fov", null);
                MiniJson.Add(camObj, "position", null);
                MiniJson.Add(camObj, "forward", null);
            }

            if (camCtrl != null)
            {
                MiniJson.Add(camObj, "target_pos", Vec3(camCtrl.TargetPos));
                MiniJson.Add(camObj, "camera_angle", Vec3(camCtrl.CameraAngle));
                MiniJson.Add(camObj, "camera_dir", Vec3(camCtrl.CameraDir));
                MiniJson.Add(camObj, "controller_fov", camCtrl.CameraFov);
            }
            else
            {
                MiniJson.Add(camObj, "target_pos", null);
                MiniJson.Add(camObj, "camera_angle", null);
                MiniJson.Add(camObj, "camera_dir", null);
                MiniJson.Add(camObj, "controller_fov", null);
            }

            return camObj;
        }

        public static List<KeyValuePair<string, object>> RenderToSessionCapture(
            ChaControl chaCtrl,
            CustomBase customBase,
            string capturesDir,
            StudioOptions opts,
            StudioCapture.StudioScope activeScope = null)
        {
            Vector3 captureCamPos;
            Vector3 captureCamForward;
            float captureFov;
            Bounds framingBounds;
            bool lightApplied = false;
            bool exprApplied = false;
            bool gazeApplied = false;

            bool rotateHead = Mathf.Abs(opts.HeadYaw) > 1e-4f && chaCtrl != null && chaCtrl.objHeadBone != null;
            Transform headTf = rotateHead ? chaCtrl.objHeadBone.transform : null;
            Quaternion savedHeadRot = rotateHead ? headTf.localRotation : Quaternion.identity;

            byte[] pngBytes;
            List<object> headTurnAccessoryPositions = null;
            try
            {
                if (rotateHead)
                {
                    headTf.localRotation = savedHeadRot * Quaternion.Euler(0f, opts.HeadYaw, 0f);
                    headTurnAccessoryPositions = SnapshotAccessoryWorldPositions(chaCtrl);
                }

                pngBytes = RenderPngBytes(
                    chaCtrl, customBase, opts, opts.Size, opts.Size,
                    out captureCamPos, out captureCamForward, out captureFov, out framingBounds,
                    out lightApplied, out exprApplied, out gazeApplied, activeScope);
            }
            finally
            {
                if (rotateHead && headTf != null)
                {
                    headTf.localRotation = savedHeadRot;
                }
            }

            string captureId = Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(capturesDir);
            string finalPath = Path.Combine(capturesDir, captureId + ".png");
            string tmpPath = finalPath + ".tmp";
            File.WriteAllBytes(tmpPath, pngBytes);
            if (File.Exists(finalPath))
            {
                File.Replace(tmpPath, finalPath, null);
            }
            else
            {
                File.Move(tmpPath, finalPath);
            }

            var meta = MiniJson.NewObject();
            MiniJson.Add(meta, "capture_id", captureId);
            MiniJson.Add(meta, "width", opts.Size);
            MiniJson.Add(meta, "height", opts.Size);
            MiniJson.Add(meta, "byte_size", pngBytes.Length);
            MiniJson.Add(meta, "view", opts.View);
            MiniJson.Add(meta, "yaw", opts.Yaw);
            MiniJson.Add(meta, "pitch", opts.Pitch);
            MiniJson.Add(meta, "head_yaw", opts.HeadYaw);
            MiniJson.Add(meta, "studio", opts.Studio);
            MiniJson.Add(meta, "background", opts.Background);
            MiniJson.Add(meta, "expression", opts.Expression);
            MiniJson.Add(meta, "gaze", opts.Gaze);
            MiniJson.Add(meta, "light_applied", lightApplied);
            MiniJson.Add(meta, "expression_applied", exprApplied);
            MiniJson.Add(meta, "gaze_applied", gazeApplied);
            MiniJson.Add(meta, "fov", captureFov);
            MiniJson.Add(meta, "camera_position", Vec3(captureCamPos));
            MiniJson.Add(meta, "camera_forward", Vec3(captureCamForward));
            MiniJson.Add(meta, "bounds_center", Vec3(framingBounds.center));
            MiniJson.Add(meta, "bounds_size", Vec3(framingBounds.size));
            MiniJson.Add(meta, "camera_restored", true);
            MiniJson.Add(meta, "ui_restored", true);
            MiniJson.Add(meta, "head_restored", true);
            MiniJson.Add(meta, "studio_restored", true);
            if (headTurnAccessoryPositions != null)
            {
                MiniJson.Add(meta, "accessory_world_positions_during_head_yaw", headTurnAccessoryPositions);
            }
            return meta;
        }

        private static List<object> SnapshotAccessoryWorldPositions(ChaControl chaCtrl)
        {
            var list = new List<object>();
            int total = AccessoryAdapter.GetSlotCount(chaCtrl);
            for (int i = 0; i < total; i++)
            {
                ChaFileAccessory.PartsInfo p = AccessoryAdapter.GetPart(chaCtrl, i);
                if (p == null || p.type == 120) continue;
                GameObject obj = null;
                try { obj = KKAPI.Maker.AccessoriesApi.GetAccessoryObject(chaCtrl, i); } catch { }
                if (obj == null && chaCtrl.objAccessory != null && i < chaCtrl.objAccessory.Length) obj = chaCtrl.objAccessory[i];
                if (obj != null)
                {
                    var row = MiniJson.NewObject();
                    MiniJson.Add(row, "slot", i);
                    MiniJson.Add(row, "parent_key", p.parentKey ?? string.Empty);
                    MiniJson.Add(row, "world_position", Vec3(obj.transform.position));
                    list.Add(row);
                }
            }
            return list;
        }

        public static byte[] RenderPngBytes(
            ChaControl chaCtrl,
            CustomBase customBase,
            string view,
            float yaw,
            int width,
            int height,
            out Vector3 captureCamPos,
            out Vector3 captureCamForward,
            out float captureFov,
            out Bounds framingBounds)
        {
            var opts = new StudioOptions { View = view ?? "face", Yaw = yaw };
            bool l, e, g;
            return RenderPngBytes(chaCtrl, customBase, opts, width, height,
                out captureCamPos, out captureCamForward, out captureFov, out framingBounds,
                out l, out e, out g);
        }

        public static byte[] RenderPngBytes(
            ChaControl chaCtrl,
            CustomBase customBase,
            StudioOptions opts,
            int width,
            int height,
            out Vector3 captureCamPos,
            out Vector3 captureCamForward,
            out float captureFov,
            out Bounds framingBounds,
            out bool lightApplied,
            out bool exprApplied,
            out bool gazeApplied,
            StudioCapture.StudioScope activeScope = null)
        {
            lightApplied = false;
            exprApplied = false;
            gazeApplied = false;
            if (chaCtrl == null) throw new InvalidOperationException("Character control is null.");

            CustomControl customCtrl = customBase != null ? customBase.customCtrl : null;
            CameraControl_Ver2 camCtrl = GetCamCtrl(customCtrl);
            Camera camMain = GetMainCamera(customCtrl, camCtrl);
            Camera camBg = GetBgCamera(customCtrl);
            if (camMain == null)
            {
                throw new InvalidOperationException("Maker main camera is not available.");
            }

            // Snapshot UI, guide gizmos, and camera state BEFORE mutating anything.
            bool hadCustomCtrl = customCtrl != null;
            bool savedHideFrontUI = hadCustomCtrl && customCtrl.hideFrontUI;

            Component[] guides = hadCustomCtrl ? (Component[])customCtrl.cmpGuid : null;
            bool[] savedGuideActive = null;
            if (guides != null && guides.Length > 0)
            {
                savedGuideActive = new bool[guides.Length];
                for (int i = 0; i < guides.Length; i++)
                {
                    savedGuideActive[i] = guides[i] != null && guides[i].gameObject.activeSelf;
                }
            }

            bool savedCamCtrlEnabled = camCtrl != null && camCtrl.enabled;
            Vector3 savedTargetPos = camCtrl != null ? camCtrl.TargetPos : Vector3.zero;
            Vector3 savedCamAngle = camCtrl != null ? camCtrl.CameraAngle : Vector3.zero;
            Vector3 savedCamDir = camCtrl != null ? camCtrl.CameraDir : Vector3.zero;
            float savedCtrlFov = camCtrl != null ? camCtrl.CameraFov : camMain.fieldOfView;

            Vector3 savedCamPos = camMain.transform.position;
            Quaternion savedCamRot = camMain.transform.rotation;
            float savedCamFov = camMain.fieldOfView;
            Rect savedCamRect = camMain.rect;
            RenderTexture savedCamTarget = camMain.targetTexture;
            bool savedCamHdr = camMain.allowHDR;
            CameraClearFlags savedClearFlags = camMain.clearFlags;
            Color savedBgColor = camMain.backgroundColor;

            RenderTexture savedBgTarget = camBg != null ? camBg.targetTexture : null;
            Rect savedBgRect = camBg != null ? camBg.rect : new Rect(0f, 0f, 1f, 1f);
            bool savedBgHdr = camBg != null && camBg.allowHDR;

            RenderTexture savedActiveRt = RenderTexture.active;
            RenderTexture tempRt = null;
            Texture2D tex = null;

            byte[] pngBytes;

            bool ownsScope = activeScope == null;
            StudioCapture.StudioScope studioScope = ownsScope ? new StudioCapture.StudioScope(chaCtrl) : activeScope;
            try
            {
                if (hadCustomCtrl)
                {
                    customCtrl.hideFrontUI = true;
                }

                if (guides != null)
                {
                    for (int i = 0; i < guides.Length; i++)
                    {
                        if (guides[i] != null && guides[i].gameObject.activeSelf)
                        {
                            guides[i].gameObject.SetActive(false);
                        }
                    }
                }

                if (camCtrl != null)
                {
                    camCtrl.enabled = false;
                }

                if (ownsScope)
                {
                    studioScope.ApplyExpression(opts);
                }
                exprApplied = studioScope.ExpressionApplied;

                bool isFace = string.Equals(opts.View, "face", StringComparison.OrdinalIgnoreCase);
                Bounds faceBounds = ComputeBounds(chaCtrl, true);
                Bounds bodyBounds = ComputeBounds(chaCtrl, false);
                float pad;
                Vector3 minHalf;
                if (!StudioCapture.TryComputeExtendedView(chaCtrl, opts, faceBounds, bodyBounds, out framingBounds, out captureFov, out pad, out minHalf))
                {
                    framingBounds = isFace ? faceBounds : bodyBounds;
                    captureFov = isFace ? 24f : 28f;
                    pad = isFace ? 1.25f : 1.12f;
                    minHalf = isFace ? new Vector3(0.11f, 0.12f, 0.08f) : new Vector3(0.28f, 0.40f, 0.18f);
                }

                Vector3 baseForward = chaCtrl.transform.forward;
                baseForward.y = 0f;
                if (baseForward.sqrMagnitude < 1e-6f) baseForward = Vector3.forward;
                baseForward.Normalize();

                Vector3 horizDir = Quaternion.AngleAxis(opts.Yaw, Vector3.up) * baseForward;
                Vector3 camRight = Vector3.Cross(Vector3.up, horizDir);
                if (camRight.sqrMagnitude < 1e-6f) camRight = Vector3.right;
                camRight.Normalize();
                Vector3 viewDir = Mathf.Abs(opts.Pitch) > 1e-4f
                    ? (Quaternion.AngleAxis(-opts.Pitch, camRight) * horizDir).normalized
                    : horizDir;
                Vector3 camUp = Vector3.Cross(viewDir, camRight).normalized;

                float aspect = width / (float)height;
                float halfV;
                float halfH;
                float depthHalf;
                if (opts.View == "face" || opts.View == "body")
                {
                    halfV = Mathf.Max(framingBounds.extents.y, minHalf.y);
                    halfH = Mathf.Max(framingBounds.extents.x, minHalf.x);
                    depthHalf = framingBounds.extents.z;
                }
                else
                {
                    Vector3 e = framingBounds.extents;
                    float projH = Mathf.Abs(camRight.x) * e.x + Mathf.Abs(camRight.y) * e.y + Mathf.Abs(camRight.z) * e.z;
                    float projV = Mathf.Abs(camUp.x) * e.x + Mathf.Abs(camUp.y) * e.y + Mathf.Abs(camUp.z) * e.z;
                    float projD = Mathf.Abs(viewDir.x) * e.x + Mathf.Abs(viewDir.y) * e.y + Mathf.Abs(viewDir.z) * e.z;
                    halfH = Mathf.Max(projH, minHalf.x);
                    halfV = Mathf.Max(projV, minHalf.y);
                    depthHalf = projD;
                }
                float tanHalfV = Mathf.Tan(captureFov * 0.5f * Mathf.Deg2Rad);
                float tanHalfH = tanHalfV * Mathf.Max(aspect, 0.25f);
                float distV = (halfV / tanHalfV) * pad;
                float distH = (halfH / tanHalfH) * pad;
                float distance = Mathf.Max(distV, distH) + depthHalf;

                camMain.fieldOfView = captureFov;
                camMain.transform.position = framingBounds.center + viewDir * distance;
                camMain.transform.LookAt(framingBounds.center, Vector3.up);
                camMain.rect = new Rect(0f, 0f, 1f, 1f);
                camMain.allowHDR = false;

                studioScope.ApplyGazeAndLight(opts, camMain, baseForward);
                lightApplied = studioScope.LightApplied;
                gazeApplied = studioScope.GazeApplied;

                captureCamPos = camMain.transform.position;
                captureCamForward = camMain.transform.forward;

                int aa = QualitySettings.antiAliasing;
                if (aa <= 0) aa = 1;
                if (aa > 4) aa = 4;

                tempRt = RenderTexture.GetTemporary(width, height, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default, aa);
                if (!opts.UseSolidBackground && camBg != null && camBg.enabled && camBg.gameObject.activeInHierarchy)
                {
                    camBg.targetTexture = tempRt;
                    camBg.rect = new Rect(0f, 0f, 1f, 1f);
                    camBg.allowHDR = false;
                    camBg.Render();
                    camBg.targetTexture = savedBgTarget;
                }
                else
                {
                    camMain.clearFlags = CameraClearFlags.SolidColor;
                    camMain.backgroundColor = opts.UseSolidBackground
                        ? opts.SolidBackgroundColor
                        : new Color(0.14f, 0.15f, 0.18f, 1f);
                }

                camMain.targetTexture = tempRt;
                camMain.Render();

                RenderTexture.active = tempRt;
                tex = new Texture2D(width, height, TextureFormat.RGB24, false);
                tex.ReadPixels(new Rect(0f, 0f, width, height), 0, 0);
                tex.Apply();

                pngBytes = tex.EncodeToPNG();
                if (pngBytes == null || pngBytes.Length == 0)
                {
                    throw new InvalidOperationException("Failed to encode preview PNG.");
                }
                if (pngBytes.Length > MaxPngBytes)
                {
                    throw new InvalidOperationException("Encoded PNG exceeds maximum allowed size.");
                }
            }
            finally
            {
                // Unconditionally restore studio overrides (light, gaze, expression), RenderTexture, cameras, controller, gizmos, and UI.
                if (ownsScope) studioScope.Dispose();
                RenderTexture.active = savedActiveRt;
                if (tex != null) UnityEngine.Object.Destroy(tex);
                if (tempRt != null) RenderTexture.ReleaseTemporary(tempRt);

                if (camBg != null)
                {
                    camBg.targetTexture = savedBgTarget;
                    camBg.rect = savedBgRect;
                    camBg.allowHDR = savedBgHdr;
                }

                if (camMain != null)
                {
                    camMain.targetTexture = savedCamTarget;
                    camMain.rect = savedCamRect;
                    camMain.allowHDR = savedCamHdr;
                    camMain.clearFlags = savedClearFlags;
                    camMain.backgroundColor = savedBgColor;
                    camMain.fieldOfView = savedCamFov;
                    camMain.transform.position = savedCamPos;
                    camMain.transform.rotation = savedCamRot;
                }

                if (camCtrl != null)
                {
                    camCtrl.TargetPos = savedTargetPos;
                    camCtrl.CameraAngle = savedCamAngle;
                    camCtrl.CameraDir = savedCamDir;
                    camCtrl.CameraFov = savedCtrlFov;
                    camCtrl.enabled = savedCamCtrlEnabled;
                }

                if (guides != null && savedGuideActive != null)
                {
                    for (int i = 0; i < guides.Length; i++)
                    {
                        if (guides[i] != null)
                        {
                            guides[i].gameObject.SetActive(savedGuideActive[i]);
                        }
                    }
                }

                if (hadCustomCtrl)
                {
                    customCtrl.hideFrontUI = savedHideFrontUI;
                }
            }

            return pngBytes;
        }

        private static Bounds ComputeBounds(ChaControl chaCtrl, bool isFace)
        {
            // Note: Koikatsu SkinnedMeshRenderers intentionally set oversized anti-culling bounds (~2.1m).
            // Compute tight face bounds via BakeMesh on rendFace (or head bone fallback), and derive
            // body framing from character feet-to-head span instead of Renderer.bounds.
            Vector3 headCenter;
            Vector3 faceExtents = new Vector3(0.13f, 0.14f, 0.13f);
            bool hasTightFace = TryComputeTightFaceBounds(chaCtrl, out headCenter, out faceExtents);

            if (!hasTightFace)
            {
                if (chaCtrl.objHeadBone != null)
                {
                    headCenter = chaCtrl.objHeadBone.transform.position + new Vector3(0f, 0.085f, 0f);
                }
                else if (chaCtrl.objHead != null)
                {
                    headCenter = chaCtrl.objHead.transform.position + new Vector3(0f, 0.085f, 0f);
                }
                else
                {
                    headCenter = chaCtrl.transform.position + new Vector3(0f, 1.44f, 0f);
                }
            }

            if (isFace)
            {
                // Slight upward bias to keep chin, eyes, bangs, and top of hair balanced in frame.
                Vector3 center = headCenter + new Vector3(0f, faceExtents.y * 0.12f, 0f);
                Vector3 size = new Vector3(
                    Mathf.Clamp(faceExtents.x * 2.3f, 0.24f, 0.42f),
                    Mathf.Clamp(faceExtents.y * 2.4f, 0.26f, 0.46f),
                    Mathf.Clamp(faceExtents.z * 2.2f, 0.22f, 0.40f));
                return new Bounds(center, size);
            }

            Vector3 basePos = chaCtrl.transform.position;
            float feetY = basePos.y;
            float headTopY = Mathf.Max(feetY + 1.1f, headCenter.y + Mathf.Max(faceExtents.y * 1.35f, 0.18f));
            float totalH = headTopY - feetY;
            Vector3 bodyCenter = new Vector3(headCenter.x, feetY + totalH * 0.5f, headCenter.z);
            return new Bounds(bodyCenter, new Vector3(0.55f, totalH, 0.45f));
        }

        private static bool TryComputeTightFaceBounds(ChaControl chaCtrl, out Vector3 center, out Vector3 extents)
        {
            center = Vector3.zero;
            extents = new Vector3(0.13f, 0.14f, 0.13f);

            SkinnedMeshRenderer smr = chaCtrl.rendFace as SkinnedMeshRenderer;
            if (smr == null || !smr.enabled || !smr.gameObject.activeInHierarchy)
            {
                return false;
            }

            Mesh baked = null;
            try
            {
                baked = new Mesh();
                smr.BakeMesh(baked);
                Vector3[] verts = baked.vertices;
                if (verts == null || verts.Length == 0) return false;

                // Determine whether BakeMesh output is in local space or world space by comparing
                // distance to objHeadBone/objHead reference point.
                Vector3 refHead = chaCtrl.objHeadBone != null
                    ? chaCtrl.objHeadBone.transform.position
                    : (chaCtrl.objHead != null ? chaCtrl.objHead.transform.position : chaCtrl.transform.position + new Vector3(0f, 1.44f, 0f));

                Vector3 rawCenter = baked.bounds.center;
                Vector3 xformedCenter = smr.transform.localToWorldMatrix.MultiplyPoint3x4(rawCenter);
                bool useLocalToWorld = (xformedCenter - refHead).sqrMagnitude < (rawCenter - refHead).sqrMagnitude;
                Matrix4x4 mat = useLocalToWorld ? smr.transform.localToWorldMatrix : Matrix4x4.identity;

                Vector3 min = new Vector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
                Vector3 max = new Vector3(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
                for (int i = 0; i < verts.Length; i++)
                {
                    Vector3 p = mat.MultiplyPoint3x4(verts[i]);
                    if (p.x < min.x) min.x = p.x;
                    if (p.y < min.y) min.y = p.y;
                    if (p.z < min.z) min.z = p.z;
                    if (p.x > max.x) max.x = p.x;
                    if (p.y > max.y) max.y = p.y;
                    if (p.z > max.z) max.z = p.z;
                }

                Vector3 sz = max - min;
                if (sz.x <= 0.02f || sz.y <= 0.02f || sz.x > 0.8f || sz.y > 0.8f)
                {
                    return false;
                }

                center = (min + max) * 0.5f;
                extents = sz * 0.5f;
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (baked != null) UnityEngine.Object.Destroy(baked);
            }
        }

        private static CameraControl_Ver2 GetCamCtrl(CustomControl customCtrl)
        {
            if (customCtrl == null || CamCtrlField == null) return null;
            try
            {
                return CamCtrlField.GetValue(customCtrl) as CameraControl_Ver2;
            }
            catch
            {
                return null;
            }
        }

        private static Camera GetMainCamera(CustomControl customCtrl, CameraControl_Ver2 camCtrl)
        {
            if (customCtrl != null && customCtrl.customCap != null && customCtrl.customCap.camMain != null)
            {
                return customCtrl.customCap.camMain;
            }
            if (camCtrl != null && camCtrl.thisCmaera != null)
            {
                return camCtrl.thisCmaera;
            }
            return Camera.main;
        }

        private static Camera GetBgCamera(CustomControl customCtrl)
        {
            if (customCtrl == null || customCtrl.customCap == null || CamBgField == null) return null;
            try
            {
                return CamBgField.GetValue(customCtrl.customCap) as Camera;
            }
            catch
            {
                return null;
            }
        }

        private static List<object> Vec3(Vector3 v)
        {
            return new List<object> { v.x, v.y, v.z };
        }
    }
}
