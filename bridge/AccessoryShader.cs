using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace KoikatsuMakerBridge
{
    internal static partial class MaterialEditorAdapter
    {
        private static readonly string[] ShaderNames = {
            "Shader Forge/main_item", "Shader Forge/main_opaque", "Shader Forge/main_alpha"
        };

        // Only offer shaders already registered by the installed Material Editor.
        // Never load external bundles or use Shader.Find as a persistence substitute.
        internal static List<object> AvailableShaders(MonoBehaviour ctrl)
        {
            var result = new List<object>();
            var type = ctrl.GetType().Assembly.GetType("MaterialEditorAPI.MaterialEditorPluginBase");
            if (type == null) return result;
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic;
            var field = type.GetField("LoadedShaders", flags | BindingFlags.Static);
            var registry = field == null ? null : field.GetValue(null) as IDictionary;
            if (registry == null) return result;
            foreach (string name in ShaderNames)
            {
                var data = registry[name];
                if (data == null) continue;
                var shaderField = data.GetType().GetField("Shader", flags | BindingFlags.Instance);
                var shader = shaderField == null ? null : shaderField.GetValue(data) as Shader;
                if (shader != null && shader.isSupported && shader.name == name) result.Add(name);
            }
            return result;
        }

        internal sealed class ShaderEdit
        {
            internal int Coordinate, Slot;
            internal string RendererName, MaterialName, Before, After;
            internal GameObject Go;
            internal Material Target, Copy;
            internal int Queue;
            internal Shader Original;
            internal void Release()
            {
                if (Copy != null) UnityEngine.Object.Destroy(Copy);
                Copy = null;
            }
        }

        // MaterialEditor matches by name, not renderer instance. Duplicate renderer
        // names and duplicate material slots must count as multiple matches too.
        private static Material UniqueTarget(GameObject go, string renderer, string material)
        {
            Renderer match = null;
            int index = -1, count = 0;
            foreach (var r in go.GetComponentsInChildren<Renderer>(true))
            {
                var mats = r.sharedMaterials;
                for (int i = 0; i < mats.Length; ++i)
                {
                    if (mats[i] == null || CleanMaterialName(mats[i].name) != material) continue;
                    count++;
                    if (r.name == renderer) { match = r; index = i; }
                }
            }
            if (match == null || count != 1 || !match.enabled || !match.gameObject.activeInHierarchy ||
                go.GetComponentsInChildren<Projector>(true).Length != 0)
                throw new ArgumentException("Expected one visible, unshared accessory material and no projectors.");
            // Use the same instanced material as MaterialAPI.GetMaterials.
            return match.materials[index];
        }

        private static object ShaderCall(MonoBehaviour ctrl, ShaderEdit edit, string method, params object[] extra)
        {
            var cache = EnsureCache(ctrl);
            var args = new List<object> { edit.Slot, Enum.ToObject(cache.ObjectTypeEnum, 2), edit.Target };
            if (method == "SetMaterialShader") args.Add(edit.After);
            args.Add(edit.Go);
            args.AddRange(extra);
            var values = args.ToArray();
            var fn = ctrl.GetType().GetMethod(method, Type.GetTypeArray(values));
            if (fn == null) throw new InvalidOperationException("Material Editor method unavailable: " + method);
            return fn.Invoke(ctrl, values);
        }

        internal static ShaderEdit SwapShader(ChaControl c, Dictionary<string, object> req, ref bool needsResync)
        {
            var ctrl = FindController(c);
            if (ctrl == null) throw new InvalidOperationException("Material Editor unavailable.");
            int slot;
            if (!MiniJson.TryGetInt(req, "slot", out slot) || slot < 0 || slot >= AccessoryAdapter.GetSlotCount(c))
                throw new ArgumentException("Invalid slot.");
            var edit = new ShaderEdit {
                Slot = slot, Coordinate = c.fileStatus.coordinateType,
                RendererName = MiniJson.GetString(req, "renderer_name", ""),
                MaterialName = CleanMaterialName(MiniJson.GetString(req, "material_name", "")),
                Before = MiniJson.GetString(req, "expected_shader", ""),
                After = MiniJson.GetString(req, "shader_name", ""),
                Go = ResolveSingleGameObject(c, "accessory", slot)
            };
            if (edit.Go == null || edit.MaterialName.Length == 0 || edit.RendererName.Length == 0)
                throw new ArgumentException("Select an equipped accessory renderer and material.");
            if (Array.IndexOf(ShaderNames, edit.Before) < 0 || edit.Before == edit.After || !AvailableShaders(ctrl).Contains(edit.After))
                throw new ArgumentException("Unsupported or unchanged shader. Check material_list.accessory_shaders.");
            edit.Target = UniqueTarget(edit.Go, edit.RendererName, edit.MaterialName);
            if (edit.Target.shader == null || edit.Target.shader.name != edit.Before)
                throw new ArgumentException("Shader changed. Refresh material_list.");
            if (!string.IsNullOrEmpty((string)ShaderCall(ctrl, edit, "GetMaterialShader")) ||
                ShaderCall(ctrl, edit, "GetMaterialShaderRenderQueue") != null)
                throw new ArgumentException("Revert the existing shader or render queue override first.");
            edit.Queue = edit.Target.renderQueue;
            edit.Original = edit.Target.shader;
            edit.Copy = new Material(edit.Target);
            try
            {
                ShaderCall(ctrl, edit, "SetMaterialShader", true);
                if (!ShaderMatches(c, edit) || !edit.Target.HasProperty("_MainTex"))
                    throw new InvalidOperationException("Shader or _MainTex readback failed.");
                return edit;
            }
            catch
            {
                try { RestoreShader(c, edit); } catch { needsResync = true; }
                finally { edit.Release(); }
                throw;
            }
        }

        internal static bool ShaderMatches(ChaControl c, ShaderEdit edit)
        {
            var ctrl = FindController(c);
            return ctrl != null && c.fileStatus.coordinateType == edit.Coordinate && edit.Go != null &&
                ResolveSingleGameObject(c, "accessory", edit.Slot) == edit.Go && edit.Target != null &&
                UniqueTarget(edit.Go, edit.RendererName, edit.MaterialName) == edit.Target && edit.Target.shader != null &&
                edit.Target.shader.name == edit.After && (string)ShaderCall(ctrl, edit, "GetMaterialShader") == edit.After &&
                ShaderCall(ctrl, edit, "GetMaterialShaderRenderQueue") == null;
        }

        internal static void RestoreShader(ChaControl c, ShaderEdit edit)
        {
            var ctrl = FindController(c);
            // Removing the KKEx entry alone does not undo shader defaults and keywords.
            ShaderCall(ctrl, edit, "RemoveMaterialShader", false);
            edit.Target.shader = edit.Original;
            edit.Target.CopyPropertiesFromMaterial(edit.Copy);
            edit.Target.shaderKeywords = edit.Copy.shaderKeywords;
            edit.Target.renderQueue = edit.Queue;
            if (edit.Target.shader != edit.Original || edit.Target.renderQueue != edit.Queue ||
                !string.IsNullOrEmpty((string)ShaderCall(ctrl, edit, "GetMaterialShader")))
                throw new InvalidOperationException("Shader restore readback failed.");
        }
    }
}
