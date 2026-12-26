using System;
using System.Collections.Generic;
using KKAPI.Maker;
using UnityEngine;

namespace KoikatsuMakerBridge
{
    // Read-only planner. No colliders, temporary transforms or changes to the card.
    internal static class SurfaceSnap
    {
        private const int VertexBudget = 400000;
        private const int TriangleBudget = 600000;
        private static readonly string[] Hair = { "hair_back", "hair_front", "hair_side", "hair_ext" };
        private static readonly string[] Clothes = { "top", "bot", "bra", "shorts", "gloves", "panst", "socks", "shoes_inner", "shoes_outer" };

        private static List<object> Vec(Vector3 v) { return new List<object> { v.x, v.y, v.z }; }

        private static float Number(Dictionary<string, object> req, string key, double low, double high)
        {
            double n;
            if (!MiniJson.TryGetDouble(req, key, out n) || !(n >= low && n <= high)) throw new ArgumentException("Invalid " + key);
            return (float)n;
        }

        private static List<Renderer> Targets(ChaControl c, string target)
        {
            var result = new List<Renderer>();
            if (target == "face") result.Add(c.rendFace);
            else if (target == "hair" || Array.IndexOf(Hair, target) >= 0)
            {
                for (int i = 0; i < Hair.Length; ++i)
                {
                    if (target != "hair" && target != Hair[i]) continue;
                    var hair = c.GetCustomHairComponent(i);
                    if (hair != null && hair.rendHair != null) result.AddRange(hair.rendHair);
                }
            }
            else
            {
                int slot = Array.IndexOf(Clothes, target);
                if (slot < 0) throw new ArgumentException("Unknown snap target.");
                GameObject item = c.objClothes[slot];
                if (item != null) result.AddRange(item.GetComponentsInChildren<Renderer>());
            }
            return result;
        }

        // For ordinary weighted meshes, compute world positions directly. BakeMesh
        // plus Renderer.localToWorldMatrix can apply rig scaling twice on this Unity.
        private static Vector3[] SkinWorld(SkinnedMeshRenderer renderer, Mesh mesh)
        {
            if (!mesh.isReadable) return null;
            for (int i = 0; i < mesh.blendShapeCount; i++)
                if (Mathf.Abs(renderer.GetBlendShapeWeight(i)) > 1e-5f) return null;
            var weights = mesh.boneWeights;
            var bind = mesh.bindposes;
            var bones = renderer.bones;
            if (weights.Length != mesh.vertexCount || bind.Length == 0 || bones.Length != bind.Length) return null;
            for (int i = 0; i < bind.Length; i++)
                if (bones[i] != null) bind[i] = bones[i].localToWorldMatrix * bind[i];
            var vertices = mesh.vertices;
            for (int i = 0; i < vertices.Length; i++)
            {
                var w = weights[i];
                if (w.weight0 <= 0 || bones[w.boneIndex0] == null ||
                    (w.weight1 > 0 && bones[w.boneIndex1] == null) ||
                    (w.weight2 > 0 && bones[w.boneIndex2] == null) ||
                    (w.weight3 > 0 && bones[w.boneIndex3] == null)) return null;
                var v = vertices[i];
                Vector3 p = bind[w.boneIndex0].MultiplyPoint3x4(v) * w.weight0;
                if (w.weight1 > 0) p += bind[w.boneIndex1].MultiplyPoint3x4(v) * w.weight1;
                if (w.weight2 > 0) p += bind[w.boneIndex2].MultiplyPoint3x4(v) * w.weight2;
                if (w.weight3 > 0) p += bind[w.boneIndex3].MultiplyPoint3x4(v) * w.weight3;
                vertices[i] = p;
            }
            return vertices;
        }

        // Bake remaining skinned meshes (including active facial blendshapes).
        private static Vector3[] Points(Renderer r, Mesh scratch, ref int budget, out Mesh source)
        {
            source = null;
            if (r == null || !r.enabled || !r.gameObject.activeInHierarchy) return null;
            var skinned = r as SkinnedMeshRenderer;
            var filter = skinned == null ? r.GetComponent<MeshFilter>() : null;
            source = skinned != null ? skinned.sharedMesh : filter != null ? filter.sharedMesh : null;
            if (source == null || source.vertexCount == 0) return null;
            budget -= source.vertexCount;
            if (budget < 0) throw new ArgumentException("Snap vertex budget exceeded. Select a narrower target.");
            if (skinned != null)
            {
                var world = SkinWorld(skinned, source);
                if (world != null) return world;
                scratch.Clear();
                skinned.BakeMesh(scratch);
                source = scratch;
            }
            var vertices = source.vertices;
            Matrix4x4 matrix = skinned == null ? r.localToWorldMatrix :
                Matrix4x4.TRS(r.transform.position, r.transform.rotation, Vector3.one);
            for (int i = 0; i < vertices.Length; ++i) vertices[i] = matrix.MultiplyPoint3x4(vertices[i]);
            return vertices;
        }

        // Two-sided ray/triangle intersection. Prefer the outermost visible layer, not
        // whichever triangle is closest to an already buried accessory.
        internal static bool Hit(Vector3 origin, Vector3 direction, Vector3 a, Vector3 b, Vector3 c,
                                 ref float distance, ref Vector3 normal)
        {
            Vector3 ab = b - a, ac = c - a;
            Vector3 p = Vector3.Cross(direction, ac);
            float det = Vector3.Dot(ab, p);
            if (Mathf.Abs(det) < 1e-10f) return false;
            Vector3 fromA = origin - a;
            float u = Vector3.Dot(fromA, p) / det;
            if (u < 0 || u > 1) return false;
            Vector3 q = Vector3.Cross(fromA, ab);
            float v = Vector3.Dot(direction, q) / det;
            if (v < 0 || u + v > 1) return false;
            float t = Vector3.Dot(ac, q) / det;
            if (!(t > 0 && t < distance)) return false;
            Vector3 n = Vector3.Cross(ab, ac);
            // Unity's Vector3.normalized zeros small triangles on detailed faces.
            float magnitude = n.magnitude;
            if (magnitude < 1e-10f) return false;
            normal = n / (det < 0 ? -magnitude : magnitude);
            distance = t;
            return true;
        }

        private static Vector3 Axis(string axis)
        {
            switch (axis)
            {
                case "x": return Vector3.right;
                case "-x": return Vector3.left;
                case "y": return Vector3.up;
                case "-y": return Vector3.down;
                case "z": return Vector3.forward;
                case "-z": return Vector3.back;
                case "keep": return Vector3.zero;
                default: throw new ArgumentException("Use keep or a signed local axis.");
            }
        }

        internal static List<KeyValuePair<string, object>> Plan(ChaControl c, Dictionary<string, object> req)
        {
            int slot;
            if (!MiniJson.TryGetInt(req, "slot", out slot) || slot < 0 || slot >= AccessoryAdapter.GetSlotCount(c))
                throw new ArgumentException("Invalid accessory slot.");
            var part = AccessoryAdapter.GetPart(c, slot);
            if (part == null || part.type == 120) throw new ArgumentException("Empty accessory slot.");
            var info = c.lstCtrl.GetListInfo((ChaListDefine.CategoryNo)part.type, part.id);
            if (info == null || info.GetInfoInt(ChaListDefine.KeyType.HideHair) == 1)
                throw new ArgumentException("This accessory does not support normal position correction.");
            GameObject acc = AccessoriesApi.GetAccessoryObject(c, slot);
            if (acc == null) throw new ArgumentException("Accessory object not available.");
            Transform move = null;
            foreach (var child in acc.GetComponentsInChildren<Transform>(true))
                if (child.name == "N_move") { move = child; break; }
            if (move == null || move.parent == null || (move.localPosition - part.addMove[0, 0] * .01f).sqrMagnitude > 1e-8f)
                throw new ArgumentException("No synchronized N_move transform for this slot.");
            string target = MiniJson.GetString(req, "target", "hair");
            var targets = Targets(c, target);
            float yaw = Number(req, "yaw", -180, 180);
            float offset = Number(req, "offset_cm", 0, 3) * .01f;
            float maxMove = Number(req, "max_move_cm", .1, 30);
            Vector3 axis = Axis(MiniJson.GetString(req, "align_axis", "keep"));
            Mesh scratch = new Mesh();
            try
            {
                int budget = VertexBudget, triangles = 0;
                var points = new List<Vector3>();
                foreach (var renderer in move.GetComponentsInChildren<Renderer>())
                {
                    Mesh ignored;
                    var vs = Points(renderer, scratch, ref budget, out ignored);
                    if (vs != null) points.AddRange(vs);
                }
                if (points.Count == 0) throw new ArgumentException("No visible accessory mesh under N_move.");
                Bounds bounds = new Bounds(points[0], Vector3.zero);
                foreach (var point in points) bounds.Encapsulate(point);
                Vector3 center = bounds.center;
                Vector3 forward = c.transform.forward;
                forward.y = 0;
                if (forward.sqrMagnitude < 1e-6f) forward = Vector3.forward;
                Vector3 view = Quaternion.AngleAxis(yaw, Vector3.up) * forward.normalized;
                Vector3 origin = center + view * 2f, normal = Vector3.zero;
                float distance = float.PositiveInfinity;
                string meshName = null;
                foreach (var renderer in targets)
                {
                    if (renderer == null || renderer.transform.IsChildOf(acc.transform)) continue;
                    Mesh mesh;
                    var vs = Points(renderer, scratch, ref budget, out mesh);
                    if (vs == null) continue;
                    var indices = mesh.triangles;
                    triangles += indices.Length / 3;
                    if (triangles > TriangleBudget) throw new ArgumentException("Snap triangle budget exceeded.");
                    for (int i = 0; i + 2 < indices.Length; i += 3)
                        if (Hit(origin, -view, vs[indices[i]], vs[indices[i + 1]], vs[indices[i + 2]], ref distance, ref normal))
                            meshName = renderer.name;
                }
                if (meshName == null) throw new ArgumentException("No surface under accessory center. Move closer in the selected yaw view.");
                Vector3 contact = origin - view * distance;
                Transform parent = move.parent;
                Quaternion turn = Quaternion.identity;
                if (axis != Vector3.zero)
                    turn = Quaternion.FromToRotation(move.localRotation * axis, parent.InverseTransformVector(normal).normalized);
                // Rotate around the actual mesh center and put its rear-most point
                // on the contact tangent plane. Account for nonuniform parent scale.
                Vector3 localCenter = parent.InverseTransformPoint(center);
                float support = 0;
                foreach (var point in points)
                {
                    Vector3 delta = parent.TransformVector(turn * (parent.InverseTransformPoint(point) - localCenter));
                    support = Mathf.Max(support, -Vector3.Dot(delta, normal));
                }
                // Keep the center on the original viewing ray, so the next snap
                // samples the same strand instead of drifting across curved bangs.
                float facing = Vector3.Dot(view, normal);
                if (!(facing >= .15f)) throw new ArgumentException("Grazing angle. Choose a more frontal yaw for this patch.");
                Vector3 desired = contact + view * ((support + offset) / facing);
                Vector3 local = parent.InverseTransformPoint(desired) - turn * (localCenter - move.localPosition);
                float cm = Vector3.Distance(center, desired) * 100f;
                Vector3 pos = local * 100f;
                if (!(cm <= maxMove && Mathf.Abs(pos.x) <= 100 && Mathf.Abs(pos.y) <= 100 && Mathf.Abs(pos.z) <= 100))
                    throw new ArgumentException("Snap exceeds travel or local position limit. Reposition first.");
                var patch = MiniJson.NewObject();
                MiniJson.Add(patch, "slot", slot);
                MiniJson.Add(patch, "pos", Vec(pos));
                if (axis != Vector3.zero) MiniJson.Add(patch, "rot", Vec((turn * move.localRotation).eulerAngles));
                var result = MiniJson.NewObject();
                MiniJson.Add(result, "patch", patch);
                MiniJson.Add(result, "renderer", meshName);
                MiniJson.Add(result, "center_world", Vec(center));
                MiniJson.Add(result, "desired_center_world", Vec(desired));
                MiniJson.Add(result, "support_cm", support * 100f);
                MiniJson.Add(result, "contact_world", Vec(contact));
                MiniJson.Add(result, "normal_world", Vec(normal));
                MiniJson.Add(result, "travel_cm", cm);
                MiniJson.Add(result, "offset_cm", offset * 100f);
                return result;
            }
            finally { UnityEngine.Object.Destroy(scratch); }
        }
    }
}
