using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Bootstrap;
using KKAPI.Chara;
using KKAPI.Maker;
using UnityEngine;

namespace KoikatsuMakerBridge
{
    /// <summary>
    /// Detects installed optional BepInEx plugins and character-attached controllers
    /// strictly by plugin GUID and runtime type name, with ZERO compile-time references
    /// to optional plugin assemblies.
    /// </summary>
    internal static class OptionalPluginProbe
    {
        private const string UnimplementedEditReason = "Not yet implemented in K5";

        private struct PluginSpec
        {
            public string Key;
            public string Guid;
            public string ControllerTypeName;
            public bool ReadSupportedInK1;
        }

        private static readonly PluginSpec[] Specs = new[]
        {
            new PluginSpec
            {
                Key = "kkapi",
                Guid = "marco.kkapi",
                ControllerTypeName = null,
                ReadSupportedInK1 = true
            },
            new PluginSpec
            {
                Key = "extended_save",
                Guid = "com.bepis.bepinex.extendedsave",
                ControllerTypeName = null,
                ReadSupportedInK1 = false
            },
            new PluginSpec
            {
                Key = "sideloader",
                Guid = "com.bepis.bepinex.sideloader",
                ControllerTypeName = null,
                ReadSupportedInK1 = true
            },
            new PluginSpec
            {
                Key = "kkabmx",
                Guid = "KKABMX.Core",
                ControllerTypeName = "KKABMX.Core.BoneController",
                ReadSupportedInK1 = true
            },
            new PluginSpec
            {
                Key = "more_accessories",
                Guid = "com.joan6694.illusionplugins.moreaccessories",
                ControllerTypeName = null,
                ReadSupportedInK1 = true
            },
            new PluginSpec
            {
                Key = "skin_overlay",
                Guid = "KSOX",
                ControllerTypeName = "KoiSkinOverlayX.KoiSkinOverlayController",
                ReadSupportedInK1 = true
            },
            new PluginSpec
            {
                Key = "clothes_overlay",
                Guid = "KCOX",
                ControllerTypeName = "KoiClothesOverlayX.KoiClothesOverlayController",
                ReadSupportedInK1 = true
            },
            new PluginSpec
            {
                Key = "material_editor",
                Guid = "com.deathweasel.bepinex.materialeditor",
                ControllerTypeName = "KK_Plugins.MaterialEditor.MaterialEditorCharaController",
                ReadSupportedInK1 = true
            }
        };

        public static List<KeyValuePair<string, object>> BuildCapabilities(ChaControl chaCtrl)
        {
            var caps = MiniJson.NewObject();

            // Core Maker K3 capability (read + face/body shapes + isolated card_save_new, K2 reload verified)
            var core = MiniJson.NewObject();
            MiniJson.Add(core, "installed", true);
            MiniJson.Add(core, "version", Application.unityVersion);
            MiniJson.Add(core, "controller_found", chaCtrl != null);
            MiniJson.Add(core, "read", chaCtrl != null ? "supported" : "not_ready");
            MiniJson.Add(core, "edit", chaCtrl != null ? "supported_shapes_and_save_new" : "not_ready");
            MiniJson.Add(core, "edit_reason", chaCtrl != null ? "K2/K3 shape_set and card_save_new" : "outside Maker");
            MiniJson.Add(core, "reload_verified", true);
            MiniJson.Add(caps, "core_maker", core);

            HashSet<string> controllerTypes = CollectCharacterControllerTypes(chaCtrl);

            for (int i = 0; i < Specs.Length; i++)
            {
                PluginSpec spec = Specs[i];
                PluginInfo info = FindPlugin(spec.Guid);
                bool installed = info != null;
                string version = installed && info.Metadata != null && info.Metadata.Version != null
                    ? info.Metadata.Version.ToString()
                    : null;

                bool controllerFound = false;
                if (installed)
                {
                    if (spec.Key == "kkapi")
                    {
                        controllerFound = MakerAPI.InsideAndLoaded && chaCtrl != null;
                    }
                    else if (spec.Key == "more_accessories")
                    {
                        try
                        {
                            controllerFound = AccessoriesApi.MoreAccessoriesInstalled;
                        }
                        catch
                        {
                            controllerFound = false;
                        }
                    }
                    else if (!string.IsNullOrEmpty(spec.ControllerTypeName))
                    {
                        controllerFound = controllerTypes.Contains(spec.ControllerTypeName);
                    }
                    else
                    {
                        // Global singleton / hook-based plugin without per-character controller
                        controllerFound = info.Instance != null;
                    }
                }

                string readStatus;
                if (!installed)
                {
                    readStatus = "not_installed";
                }
                else if (spec.ReadSupportedInK1)
                {
                    readStatus = controllerFound ? "supported" : "not_ready";
                }
                else
                {
                    readStatus = "unimplemented_in_k1";
                }

                string editStatus = "unsupported";
                string editReason = installed ? UnimplementedEditReason : "plugin not installed";
                if (installed && spec.Key == "kkabmx")
                {
                    editStatus = controllerFound ? "supported_bone_edit" : "not_ready";
                    editReason = controllerFound ? "K3 bone_list/bone_edit/revert_edit" : "outside Maker or controller missing";
                }
                else if (installed && spec.Key == "skin_overlay")
                {
                    editStatus = controllerFound ? "supported_iris_and_face_overlay" : "not_ready";
                    editReason = controllerFound ? "K3 overlay_set/revert_edit" : "outside Maker or controller missing";
                }
                else if (installed && spec.Key == "more_accessories")
                {
                    editStatus = controllerFound ? "supported_slot_expansion" : "not_ready";
                    editReason = controllerFound ? "K4 accessory_add/duplicate with allow_add_slot" : "MoreAccessories not ready";
                }
                else if (installed && spec.Key == "clothes_overlay")
                {
                    editStatus = controllerFound ? "supported_clothes_overlay" : "not_ready";
                    editReason = controllerFound ? "K5 clothes_uv_export/clothes_overlay_set/revert_edit" : "KCOX not ready";
                }
                else if (installed && spec.Key == "material_editor")
                {
                    editStatus = controllerFound ? "supported_color_float_texture" : "not_ready";
                    editReason = controllerFound ? "K5 material_list/material_set (shader swap deferred)" : "MaterialEditor not ready";
                }

                var entry = MiniJson.NewObject();
                MiniJson.Add(entry, "guid", spec.Guid);
                MiniJson.Add(entry, "installed", installed);
                MiniJson.Add(entry, "version", version);
                MiniJson.Add(entry, "controller_found", controllerFound);
                MiniJson.Add(entry, "read", readStatus);
                MiniJson.Add(entry, "edit", editStatus);
                MiniJson.Add(entry, "edit_reason", editReason);
                bool reloadVerified = installed && (spec.Key == "kkabmx" || spec.Key == "skin_overlay" || spec.Key == "more_accessories" || spec.Key == "sideloader" || spec.Key == "clothes_overlay" || spec.Key == "material_editor");
                MiniJson.Add(entry, "reload_verified", reloadVerified);
                MiniJson.Add(caps, spec.Key, entry);
            }

            return caps;
        }

        private static PluginInfo FindPlugin(string guid)
        {
            Dictionary<string, PluginInfo> plugins = Chainloader.PluginInfos;
            if (plugins == null) return null;
            PluginInfo info;
            if (plugins.TryGetValue(guid, out info))
            {
                return info;
            }
            return null;
        }

        private static HashSet<string> CollectCharacterControllerTypes(ChaControl chaCtrl)
        {
            var found = new HashSet<string>(StringComparer.Ordinal);
            if (chaCtrl == null) return found;

            try
            {
                IEnumerable<CharaCustomFunctionController> behaviours = CharacterApi.GetBehaviours(chaCtrl);
                if (behaviours != null)
                {
                    foreach (CharaCustomFunctionController b in behaviours)
                    {
                        if (b != null)
                        {
                            string fullName = b.GetType().FullName;
                            if (!string.IsNullOrEmpty(fullName)) found.Add(fullName);
                        }
                    }
                }
            }
            catch
            {
                // Ignore transient errors during character load/unload; fallback to GetComponents below.
            }

            try
            {
                MonoBehaviour[] comps = chaCtrl.GetComponents<MonoBehaviour>();
                if (comps != null)
                {
                    for (int i = 0; i < comps.Length; i++)
                    {
                        if (comps[i] != null)
                        {
                            string fullName = comps[i].GetType().FullName;
                            if (!string.IsNullOrEmpty(fullName)) found.Add(fullName);
                        }
                    }
                }
            }
            catch
            {
            }

            return found;
        }
    }
}
