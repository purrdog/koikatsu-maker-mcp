# Koikatsu Maker MCP (`koikatsu-maker`)

> Language: **English** | [한국어](README.ko.md)

A local **Model Context Protocol (MCP) stdio server**, **BepInEx 5 bridge plugin**, and **Unity 5.6 `.zipmod` ModPacker** that let AI agents (Claude Desktop, Cursor, Antigravity, etc.) safely inspect, edit, preview, and save characters in `Koikatu.exe` Character Maker — and **pair seamlessly with Blender / Blender MCP** to sculpt custom faces, hair, outfits, and accessories without needing Unity 5.6 Editor.

> **Disclaimer:** This repository contains only our bridge plugin, MCP server, and ModPacker source code. It does **not** include the game (`Koikatu.exe`, `Assembly-CSharp.dll`, etc.), BepInEx, mods, or character cards. You must supply your own local Koikatsu installation.

---

## Key Features & Safety Design

- **End-to-End Blender ↔ Koikatsu Pipeline (`modpacker/`):**
  - Sliders and existing parts alone cannot reproduce arbitrary facial silhouettes, custom hairstyles, or bespoke outfits.
  - `KoikatsuModPacker` (`net9.0`, `AssetsTools.NET`) extracts Koikatsu Unity 5.6 `.unity3d` meshes, UVs, bone lists, bindposes, 4-bone skin weights, and `m_Shapes` expression blendshapes to JSON for editing in **Blender** (manually or via a **Blender MCP** server), then repacks the result directly into a Sideloader `.zipmod` — **no Unity 5.6 Editor required**.
  - `koikatsu-maker` MCP then discovers the new part via Sideloader permanent IDs (`mod:<cat>:<guid>:<id>`), equips it (`head_set`, `hair_set`, `clothes_set`, `accessory_add`), refines shaders/materials/overlays, verifies across angles and expressions with `render_preview(studio=True)`, and saves a clean new PNG card.
- **Opt-in Session Isolation:** `KoikatsuMakerBridge.dll` activates only when running inside `Koikatu.exe` **and** both session environment variables (`KOIKATSU_MAKER_MCP_SESSION_DIR`, `KOIKATSU_MAKER_MCP_SESSION_ID`) are set. Normal game launches and `CharaStudio.exe` stay completely dormant.
- **No Open Network Ports:** Communicates strictly through atomic JSON/PNG request-response files under `%LOCALAPPDATA%\KoikatsuMakerMCP\sessions\<session_id>\` (serialized, concurrency = 1) with no loopback HTTP server.
- **Zero Compile-Time Optional Dependencies:** Only `BepInEx 5` and `KKAPI` are hard dependencies. All optional plugins (KKABMX, KSOX, KCOX, MoreAccessories, MaterialEditor, etc.) are isolated via runtime reflection so the bridge loads cleanly even when they are not installed.
- **Optimistic Concurrency, Undo & Isolated Saving:**
  - Every mutating tool verifies the latest `character_handle` and `revision`, automatically detecting manual UI edits or card swaps.
  - Every edit returns an `edit_id` for independent `revert_edit`, and `checkpoint_save` / `checkpoint_restore` let you roll back batches of edits.
  - `card_save_new` requires `user_approved=true` and writes only brand-new files inside `UserData/chara/{female|male}/_maker_mcp/` using `FileMode.CreateNew` (existing cards can never be overwritten).

---

## Architecture

```text
AI Agent / MCP Client
  ├─ Blender MCP (optional) ──► Blender (sculpt face, model hair/outfit/accessories)
  │                               ▲  extract JSON (mesh, UV, bones, weights, blendshapes)
  │                               ▼  pack Sideloader .zipmod (no Unity 5.6 Editor needed)
  │                             modpacker/KoikatsuModPacker (.NET 9, AssetsTools.NET)
  │                               └─► <GameRoot>/mods/*.zipmod
  │
  └─ koikatsu-maker MCP (stdio) ──► mcp_server/server.py (Python FastMCP)
       └─ %LOCALAPPDATA%\KoikatsuMakerMCP\sessions\<session_id>\ (atomic JSON/PNG files)
            └─ bridge/KoikatsuMakerBridge.dll (BepInEx 5, net35, Unity main-thread coroutine)
                 └─ KKAPI / ChaControl / optional plugin reflection adapters
```

---

## Requirements & Plugin Matrix

### 1. Runtime & Build Requirements

- **Windows** + local **Koikatsu (`Koikatu.exe`)** installation
- **.NET SDK 9.0+** (builds both `bridge/` on `net35` via reference assemblies and `modpacker/` on `net9.0`)
- **Python 3.11+** (`mcp==1.30.0`, `Pillow>=11.3,<13`)
- **Blender** *(optional, for custom 3D part creation & Blender MCP workflows; tested with Blender 5.2)*

### 2. Required BepInEx Plugins

Both plugins below are **required** to build and run the bridge.

| Plugin | GUID / File | Tested Version | Purpose |
|---|---|---|---|
| **BepInEx 5** | `BepInEx/core/BepInEx.dll` | 5.4.23.x | Unity/Koikatu mod loader framework |
| **Illusion Modding API (KKAPI)** | `marco.kkapi` (`BepInEx/plugins/KKAPI.dll`) | 1.48.1 | Maker lifecycle hooks (`MakerAPI`, `CharacterApi`, `AccessoriesApi`) |

### 3. Optional BepInEx Plugins

The bridge loads cleanly without any of these installed. Detected plugins are reported in `maker_status` / `character_state` under `capabilities`; calling a tool whose plugin is missing is rejected cleanly with a reason.

| Plugin | GUID / Controller Type | Tested Version | Unlocked MCP Features / Tools |
|---|---|---|---|
| **BepisPlugins — ExtensibleSaveFormat** | `com.bepis.bepinex.extendedsave` | 21.1.x | Preserves all plugin KKEx extended data on `card_save_new` |
| **BepisPlugins — Sideloader** | `com.bepis.bepinex.sideloader` | 21.1.x | **Required for Blender-packed `.zipmod` parts**; search, preview, and equip mods via permanent IDs (`mod:<cat>:<guid>:<id>`) |
| **BepisPlugins — SliderUnlocker** | `com.bepis.bepinex.sliderunlocker` | — | Extended slider bounds (`extended=true` in `shape_set` / `face_shape_set`, intersected with `[-1, 2]`) |
| **KKABMX (Advanced BonemodX)** | `KKABMX.Core` (`KKABMX.Core.BoneController`) | 5.4 | `bone_list`, `bone_edit` (per-bone position, rotation, scale, and length) |
| **MoreAccessories** | `com.joan6694.illusionplugins.moreaccessories` | 2.0.21.x | Expanding beyond 20 accessory slots (`allow_add_slot=true` in `accessory_add` / `accessory_duplicate`) |
| **KoiSkinOverlayX (KSOX)** | `KSOX` (`KoiSkinOverlayX.KoiSkinOverlayController`) | 7.1.x | `overlay_set` (iris, face, eyebrow, and eyeline custom PNG overlays) |
| **KoiClothesOverlayX (KCOX)** | `KCOX` (`KoiClothesOverlayX.KoiClothesOverlayController`) | 7.1.x | `clothes_uv_export` (base texture + true mesh UV wireframe guide), `clothes_overlay_set` |
| **KK_MaterialEditor** | `com.deathweasel.bepinex.materialeditor` (`KK_Plugins.MaterialEditor.MaterialEditorCharaController`) | 5.0 | `material_list`, `material_set` (color/float/texture), `accessory_shader_set` (safe shader whitelist swap) |
| **Accessory Parents** | `Accessory_Parents.CharaEvent` | — | `accessory_group_create`, `accessory_group_transform` (pivot-based group transforms on a shared anchor) |
| **HairAccessoryCustomizer** | `KK_Plugins.HairAccessoryCustomizer+HairAccessoryController` | — | `hair_accessory_set` (hair color sync and gloss toggle on hair accessories) |

> **Tip:** Most optional plugins above are bundled with standard community mod packs (such as HF Patch). If you use the Blender + `KoikatsuModPacker` workflow, make sure **Sideloader** and **ExtensibleSaveFormat** are installed.

---

## Setup & Usage

### 1. Set Your Game Root (Optional)

To avoid passing `-GameRoot` to every script, set `KOIKATSU_GAME_ROOT`:

```powershell
$env:KOIKATSU_GAME_ROOT = "C:\Path\To\Koikatsu"
```

### 2. Build the C# Bridge Plugin

```powershell
powershell -NoProfile -File bridge\build.ps1 -GameRoot "C:\Path\To\Koikatsu"
```

This produces `bridge\bin\Release\KoikatsuMakerBridge.dll`.

### 3. Install / Uninstall the Bridge

Installs into a dedicated subfolder (`<GameRoot>\BepInEx\plugins\KoikatsuMakerBridge\KoikatsuMakerBridge.dll`):

```powershell
# Install (add -WhatIf to preview)
powershell -NoProfile -File mcp_server\install_bridge.ps1 -GameRoot "C:\Path\To\Koikatsu"

# Clean uninstall (removes plugin subfolder and local session directory)
powershell -NoProfile -File mcp_server\uninstall_bridge.ps1 -GameRoot "C:\Path\To\Koikatsu"
```

### 4. Set Up the Python Environment

```powershell
python -m venv .venv
.\.venv\Scripts\python.exe -m pip install -r mcp_server\requirements.txt
```

### 5. Launch a Dedicated Opt-in Maker Session

```powershell
powershell -NoProfile -File mcp_server\launch_session.ps1 -GameRoot "C:\Path\To\Koikatsu"
```

Enter **Character Maker** in `Koikatu.exe` once the game loads.

### 6. Register the MCP Server

Add the following entry to your MCP client configuration (update paths to match your clone). For custom 3D part workflows, register a **Blender MCP** server alongside `koikatsu-maker` so your AI agent can orchestrate both tools in the same session:

```json
{
  "mcpServers": {
    "koikatsu-maker": {
      "command": "C:/Path/To/koikatsu-maker-mcp/.venv/Scripts/python.exe",
      "args": ["-B", "C:/Path/To/koikatsu-maker-mcp/mcp_server/server.py"]
    }
  }
}
```

---

## Blender / Blender MCP Integration (`modpacker/`)

Because Koikatsu's body rig (`cf_j_*`), physics/dynamic bones, clothing states, and facial expression blendshape indices (`bo_head` `m_Shapes`) follow strict internal contracts, the cleanest way to build custom anime characters with AI is **keeping Koikatsu's base skeleton/expression contract while creating or sculpting custom parts in Blender**:

1. **Build `KoikatsuModPacker`:**
   ```powershell
   dotnet build modpacker\KoikatsuModPacker.csproj -c Release
   ```
2. **Inspect & extract a Koikatsu `.unity3d` template bundle (or existing `.zipmod`):**
   ```powershell
   # List AssetBundle containers, Mesh PathIDs, vertex/bone/blendshape counts, Transforms, Materials, and Textures
   modpacker\bin\Release\net9.0\KoikatsuModPacker.exe inspect "<GameRoot>\abdata\chara\bo_head_00.unity3d"

   # Extract mesh positions, normals, tangents, UVs, submeshes, bone_names, bindposes, 4-bone skin weights, and blendshapes to JSON
   modpacker\bin\Release\net9.0\KoikatsuModPacker.exe extract "<GameRoot>\abdata\chara\bo_head_00.unity3d" head_face.json cf_O_face
   ```
3. **Edit or model in Blender (manually or via Blender MCP):**
   - Coordinate convention: Unity `(x, y, z)` maps to Blender `(-x, -z, y)` (meters).
   - Keep Koikatsu's bone names and expression channels intact:
     - **Face sculpting (`reshape`):** Edit vertex positions (and recompute expression blendshape deltas) while preserving vertex order, UVs, weights, and `m_Shapes` channel order.
     - **Custom hair / outfits (`replace-skinned`):** Model new topology in Blender and transfer 4-bone skin weights onto the template's `bone_names` / `bindposes` (e.g. via `mathutils.kdtree`).
     - **Custom rigid accessories (`replace-rigid`):** Model arbitrary rigid meshes + custom RGBA textures.
     - **Custom textures (`texture-only`):** Swap `Texture2D` assets (sRGB or Linear, e.g. eyelashes, color/detail masks) without touching meshes.
4. **Pack into a Sideloader `.zipmod` (no Unity 5.6 Editor required):**
   ```powershell
   modpacker\bin\Release\net9.0\KoikatsuModPacker.exe pack spec.json
   ```
   `KoikatsuModPacker` patches the Unity 5.6 `.unity3d` bundle with a deterministic `SHA256(guid|bundle|version)` `CAB-<32hex>` ID, LZ4-compresses it, and writes a complete Sideloader `.zipmod` (`manifest.xml`, `abdata/list/characustom/*.csv`, `abdata/chara/*.unity3d`, optional thumbnail PNG).

   **Supported `spec.json` capabilities:**
   - `Mode`: `reshape` | `replace-rigid` | `replace-skinned` | `texture-only`
   - `AdditionalMeshes`: multi-mesh patching (e.g. `hi`/`low` hair LODs or outfit `Shift` state meshes with separate bone lists)
   - `MaterialSlots`: per-submesh material slot assignment by template material name or PathID
   - `AdditionalTextures` & `AdditionalColors`: multi-texture RGBA32 replacement (`sRGB` / `Linear`) and template material color overrides
   - `ResetTransforms` & `ExpandSkinnedBounds`: fix template prefab child offsets or expand `SkinnedMeshRenderer` culling bounds
   - `blendshapes`: full Unity 5.6 `m_Shapes` read/write support (multi-frame weights, vertex indices, position/normal/tangent deltas)
5. **Equip, refine, verify & save via `koikatsu-maker` MCP:**
   - Copy the generated `.zipmod` into `<GameRoot>\mods\` and launch a Maker session (`mcp_server\launch_session.ps1`).
   - Use `asset_search(source="mod")` to locate the new part's permanent `mod:<cat>:<guid>:<orig_id>` ID.
   - Equip with `head_set` / `hair_set` / `clothes_set` / `accessory_add`, adjust shaders/colors/overlays/sliders, inspect multi-angle & expression renders with `render_preview(studio=True, expression=...)`, and save a new card with `card_save_new(user_approved=True, reload_saved=True)`.

---

## Tool Reference (33 Tools)

### Inspection, Previews & Checkpoints (5)
| Tool | Description |
|---|---|
| `maker_status` | Check bridge connection, active handle/revision, `needs_resync`, and plugin `capabilities` |
| `character_state` | Read character/coordinate metadata, face & body shapes, hair/clothes/accessories, overlays, kitbash groups, and camera state |
| `render_preview` | Render a UI/gizmo-free PNG preview (`view`: `face`, `body`, `eyes`, `hair`, `upper_body`, `skirt`, `accessory:<slot>`, `yaw`/`pitch`/`head_yaw`, plus `studio=true` temporary neutral background, expression, gaze, and key light overrides) |
| `checkpoint_save` | Mark a session-local edit-history rollback point (up to 8 named marks) |
| `checkpoint_restore` | Undo supported edits back to a named checkpoint in reverse order |

### Shapes, Face, Hair & Clothes (8)
| Tool | Description |
|---|---|
| `face_schema` | Return named English keys ↔ live Japanese labels for all 52 face sliders plus face asset/color/scalar fields |
| `face_shape_set` | Batch-edit face sliders by semantic English key (`extended=true` uses SliderUnlocker bounds) |
| `face_detail_set` | Batch-edit eyebrow, iris, highlight, eyeline, and base makeup assets, colors, and scalars |
| `head_set` | Switch the base head mesh (`head_base`, category 100) — ideal for equipping Blender-sculpted head `.zipmod`s |
| `hair_set` | Batch-edit `back`/`front`/`side`/`ext` hair parts, length, and 3-stop gradient colors |
| `clothes_set` | Edit active outfit slots (`top`, `bot`, `bra`, `shorts`, `gloves`, `panst`, `socks`, `shoes_inner/outer`, `sub_parts` a/b/c) and color/pattern channels |
| `shape_set` | Batch-edit indexed face (52) and body (44) sliders |
| `coordinate_set` | Switch active outfit coordinate (`0=School01` .. `6=Casual`) |

### Bones, Overlays & Materials (7)
| Tool | Description |
|---|---|
| `bone_list` | Inspect KKABMX bone names, parents, world positions, local axes, and baseline modifiers |
| `bone_edit` | Apply or reset KKABMX bone scale, length, position, and rotation modifiers |
| `overlay_set` | Apply or clear KSOX iris/face/eyebrow/eyeline PNG overlays (max 4 MB, 2048×2048) |
| `clothes_uv_export` | Export KCOX base texture (`DumpBaseTexture`) and/or rasterized mesh UV wireframe guide |
| `clothes_overlay_set` | Apply or clear transparent PNG KCOX clothes overlays on the active coordinate |
| `material_list` | List renderers, material names, shaders, `supports_main_tex`, `shared_renderer_count`, and properties |
| `material_set` | Edit MaterialEditor color, float, or texture properties (includes shared-material protection guard) |

### Catalog, Accessory Kitbashing & Shaders (11)
| Tool | Description |
|---|---|
| `asset_search` | Search loaded base and modded parts, returning permanent `base:<cat>:<id>` / `mod:<cat>:<guid>:<orig_id>` IDs |
| `asset_preview` | Render a numbered thumbnail contact sheet PNG and legend for 1–16 permanent `asset_id`s |
| `accessory_add` | Batch-equip accessories (`allow_add_slot=true` expands past 20 slots via MoreAccessories) |
| `accessory_duplicate` | Batch-duplicate slots with optional left/right mirroring (`_L`/`_R` parent key swap and X-pos / YZ-rot mirroring) |
| `accessory_transform` | Batch-update parent bone, position (cm), rotation (deg), non-uniform XYZ scale, colors, and `no_shake` |
| `accessory_remove` | Batch-remove occupied accessory slots |
| `accessory_snap_to_surface` | Raycast through an accessory toward `hair`, `face`, or clothing meshes to preview or apply surface snapping & normal alignment |
| `accessory_group_create` | Create a flat Accessory Parents group on a shared built-in attachment point |
| `accessory_group_transform` | Transform an Accessory Parents group around its parent pivot |
| `hair_accessory_set` | Toggle HairAccessoryCustomizer color matching and gloss on a hair accessory slot |
| `accessory_shader_set` | Swap an unshared accessory material's shader within a safe whitelist (`Shader Forge/main_item`, `main_opaque`, `main_alpha`) |

### Undo & Isolated Saving (2)
| Tool | Description |
|---|---|
| `revert_edit` | Independently undo a prior edit by its returned `edit_id` |
| `card_save_new` | Save a brand-new PNG card to `UserData/chara/{female\|male}/_maker_mcp/` (`user_approved=true` required, optional `reload_saved=true`) |

---

## Utilities & Offline Tests

Offline protocol mock tests and unit tests run without Koikatsu installed or running:

```powershell
# Stdio MCP protocol mock tests (K1-K5)
.\.venv\Scripts\python.exe -B mcp_server\test_k1_mock.py
.\.venv\Scripts\python.exe -B mcp_server\test_k2_mock.py
.\.venv\Scripts\python.exe -B mcp_server\test_k3_mock.py
.\.venv\Scripts\python.exe -B mcp_server\test_k4_mock.py
.\.venv\Scripts\python.exe -B mcp_server\test_k5_mock.py

# Unit tests (K8-K10)
.\.venv\Scripts\python.exe -B -m unittest discover -s mcp_server -p "test_k*.py"

# ModPacker blendshape roundtrip test (requires UnityPy + local bo_head_00.unity3d)
python modpacker\check_blendshapes.py modpacker\bin\Release\net9.0\KoikatsuModPacker.exe "<GameRoot>\abdata\chara\bo_head_00.unity3d"

# Pure-Python Koikatsu PNG card & KKEx comparator
.\.venv\Scripts\python.exe -B mcp_server\inspect_card.py --compare <original.png> <saved.png>

# Live session CLI probe
.\.venv\Scripts\python.exe -B mcp_server\probe_cli.py status
```

---

## License

[MIT License](LICENSE)
