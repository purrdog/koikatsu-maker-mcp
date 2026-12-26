"""MCP stdio server for an opt-in Koikatu Character Maker session.

Server name: koikatsu-maker
Exposes 33 tools covering inspection, studio previews, shapes, named face sliders,
head/hair/face-detail/clothes editing, KKABMX bones, KSOX/KCOX overlays,
asset catalog search/preview, accessory kitbashing & surface snapping,
MaterialEditor properties & shader swaps, session checkpoints, undo, and isolated PNG card saving.
"""
from __future__ import annotations

import asyncio
from functools import wraps
import json
from typing import Annotated, Literal

from mcp.server.fastmcp import FastMCP, Image
from pydantic import BaseModel, Field
from session import MakerSession

session = MakerSession()

mcp = FastMCP(
    'koikatsu-maker',
    instructions=(
        'Bridge to a user-launched, opt-in Koikatu.exe Character Maker session (shapes, named face sliders, '
        'head/hair/face-detail/clothes editing, KKABMX bones, KSOX/KCOX overlays, asset_search/preview with permanent '
        'base:/mod: IDs, accessory kitbashing & surface snapping, MaterialEditor properties & safe shader swaps, '
        'session checkpoints, studio verification previews, and isolated card_save_new). '
        'Always start with maker_status/character_state. Use asset_search/asset_preview for permanent asset_ids (never raw runtime IDs). '
        'Every edit returns an edit_id for independent revert_edit. Only call card_save_new with user_approved=True after user confirmation.'
    ),
)


class ClothesChannel(BaseModel):
    model_config = {'extra': 'forbid'}
    color: str | None = None
    pattern: str | None = None
    pattern_color: str | None = None
    tile_x: Annotated[float, Field(ge=0.1, le=10, strict=True)] | None = None
    tile_y: Annotated[float, Field(ge=0.1, le=10, strict=True)] | None = None


class ClothesEditInput(BaseModel):
    model_config = {'extra': 'forbid'}
    part: Literal['top', 'bot', 'bra', 'shorts', 'gloves', 'panst', 'socks', 'shoes_inner', 'shoes_outer']
    asset_id: str | None = None
    sub_parts: dict[Literal['a', 'b', 'c'], str] | None = None
    channels: dict[Literal['1', '2', '3', '4'], ClothesChannel] | None = None


class HairEditInput(BaseModel):
    model_config = {'extra': 'forbid'}
    part: Literal['back', 'front', 'side', 'ext']
    asset_id: str | None = None
    base_color: str | None = None
    start_color: str | None = None
    end_color: str | None = None
    length: Annotated[float, Field(ge=0, le=1, strict=True)] | None = None


class ShapeEditInput(BaseModel):
    target: Literal['face', 'body']
    index: Annotated[int, Field(ge=0, le=64)]
    value: Annotated[float, Field(ge=-1.0, le=2.0, strict=True)]


class BoneEditInput(BaseModel):
    bone_name: str
    reset: bool = False
    scale: list[float] | None = None
    length: float | None = None
    position: list[float] | None = None
    rotation: list[float] | None = None


class AccessoryAddInput(BaseModel):
    asset_id: str
    slot: int | None = None
    parent_key: str | None = None
    correct_no: Literal[0, 1] = 0
    pos: list[float] | None = None
    rot: list[float] | None = None
    scl: list[float] | None = None
    colors: list[str] | None = None
    no_shake: bool | None = None


class AccessoryDuplicateInput(BaseModel):
    source_slot: int
    target_slot: int | None = None
    mirror: bool = False
    parent_key: str | None = None
    pos_offset: list[float] | None = None
    rot_offset: list[float] | None = None
    correct_no: Literal[0, 1] = 0
    pos: list[float] | None = None
    rot: list[float] | None = None
    scl: list[float] | None = None
    colors: list[str] | None = None
    no_shake: bool | None = None


class AccessoryTransformInput(BaseModel):
    slot: int
    parent_key: str | None = None
    correct_no: Literal[0, 1] = 0
    pos: list[float] | None = None
    rot: list[float] | None = None
    scl: list[float] | None = None
    colors: list[str] | None = None
    no_shake: bool | None = None


class MaterialEditInput(BaseModel):
    object_type: Literal['clothing', 'accessory', 'hair', 'character']
    slot: Annotated[int, Field(ge=0)]
    renderer_name: str
    material_name: str
    property_name: str
    kind: Literal['color', 'float', 'texture']
    color: str | None = None
    float_value: float | None = None
    png_base64: str | None = None
    reset: bool = False
    allow_shared_material: bool = False


OverlayTexType = Literal[
    'eye_over', 'eye_over_l', 'eye_over_r',
    'eye_under', 'eye_under_l', 'eye_under_r',
    'face_over', 'face_under', 'eyebrow_under', 'eyeline_under',
]


def tool(fn):
    @wraps(fn)
    async def wrapped(*args, **kwargs):
        def execute():
            with session.lock:
                return fn(*args, **kwargs)
        return await asyncio.to_thread(execute)
    return mcp.tool(structured_output=False)(wrapped)


@tool
def maker_status() -> dict:
    """Check whether an opt-in Koikatu Maker session is connected and ready, returning active handle, revision, needs_resync, and plugin capabilities."""
    return session.maker_status()


@tool
def character_state(character_handle: str | None = None) -> dict:
    """Read the current Koikatsu Maker character state: character/coordinate metadata, face/body shapes, equipped accessories (with permanent asset_ids, parent bones, transforms, world positions), kitbash groups, hair sync flags, skin overlays, camera, and capabilities."""
    return session.character_state(character_handle=character_handle)


@tool
def render_preview(
    character_handle: str,
    revision: str | None = None,
    view: str = 'face',
    yaw: Annotated[float, Field(ge=-180, le=180)] = 0.0,
    size: Annotated[int, Field(ge=128, le=768)] = 512,
    head_yaw: Annotated[float, Field(ge=-45, le=45)] = 0.0,
    pitch: Annotated[float, Field(ge=-45, le=45)] = 0.0,
    studio: bool = False,
    background: str | None = None,
    expression: Literal['keep', 'neutral', 'smile', 'happy_closed', 'open_mouth'] | None = None,
    gaze: Literal['keep', 'front', 'camera'] | None = None,
    light_yaw: Annotated[float, Field(ge=-180, le=180)] | None = None,
    light_pitch: Annotated[float, Field(ge=-60, le=85)] | None = None,
    light_color: str | None = None,
    light_intensity: Annotated[float, Field(ge=0.1, le=3.0)] | None = None,
) -> list:
    """Render a clean UI-free PNG preview. view supports face, body, eyes, hair, upper_body, skirt, or accessory:<slot>. yaw (0=front, +-90=side, 180=back), pitch (-45..45), optional head_yaw (-45..45). Set studio=True for temporary neutral_gray background + neutral expression + front gaze + clean studio key light (or override background/expression/gaze/light_* individually); all overrides restore unconditionally in finally."""
    meta, png_bytes = session.render_preview(
        character_handle=character_handle,
        revision=revision,
        view=view,
        yaw=yaw,
        size=size,
        head_yaw=head_yaw,
        pitch=pitch,
        studio=studio,
        background=background,
        expression=expression,
        gaze=gaze,
        light_yaw=light_yaw,
        light_pitch=light_pitch,
        light_color=light_color,
        light_intensity=light_intensity,
    )
    return [json.dumps(meta, ensure_ascii=False), Image(data=png_bytes, format='png')]


@tool
def checkpoint_save(character_handle: str, revision: str, name: str) -> dict:
    """Mark this session before shape, face, hair or clothing edits. Not a card. Other edits, manual changes or restart invalidate marks."""
    return session.checkpoint(character_handle, revision, name, False)


@tool
def checkpoint_restore(character_handle: str, revision: str, name: str) -> dict:
    """Undo supported edits since the mark, newest first. Verify readback. Failure may leave partial undo; inspect state."""
    return session.checkpoint(character_handle, revision, name, True)


@tool
def face_schema() -> dict:
    """Named facial sliders (live Japanese label mapping), face asset categories, color and scalar fields."""
    from face_schema import LABELS, ASSETS, COLORS, SCALARS
    return dict(sliders=LABELS, asset_categories=ASSETS, colors=sorted(COLORS), scalars=sorted(SCALARS))


@tool
def face_shape_set(character_handle: str, revision: str, values: dict[str, float], extended: bool = False) -> dict:
    """Edit named face sliders (0..1 unless extended=True; see character_state.shapes), e.g. eye_width, eye_height, jaw_width. See face_schema."""
    return session.face_shape_set(character_handle, revision, values, extended=extended)


@tool
def face_detail_set(character_handle: str, revision: str, edits: dict[str, str | float]) -> dict:
    """Batch face_schema assets (permanent IDs), #RRGGBB[AA] colors and 0..1 scalars. Linked irises need identical edits for both sides. Base makeup only."""
    return session.face_detail_set(character_handle, revision, edits)


@tool
def clothes_set(
    character_handle: str,
    revision: str,
    edits: Annotated[list[ClothesEditInput], Field(min_length=1, max_length=9)],
) -> dict:
    """Edit active outfit. Search part names or jacket_a/b/c, sailor_a/b/c, pattern. Supply all a/b/c on family change. Channels 1..4 are shared per garment (#RRGGBB); top C uses 4. Not every mesh uses each channel."""
    return session.clothes_set(character_handle, revision, [e.model_dump(exclude_none=True) for e in edits])


@tool
def head_set(character_handle: str, revision: str, asset_id: str) -> dict:
    """Switch the face base. Search head_base (100), not head (accessories). Undo with revert_edit."""
    return session.head_set(character_handle, revision, asset_id)


@tool
def hair_set(
    character_handle: str,
    revision: str,
    edits: Annotated[list[HairEditInput], Field(min_length=1, max_length=4)],
) -> dict:
    """Edit hairstyle slots, length (0..1 where supported) and/or #RRGGBB base/start/end colors together. Search hair_back/front/side/ext, not hair (pins)."""
    return session.hair_set(character_handle, revision, [e.model_dump(exclude_none=True) for e in edits])


@tool
def shape_set(
    character_handle: str,
    revision: str,
    edits: Annotated[list[ShapeEditInput], Field(min_length=1, max_length=96)],
    extended: bool = False,
) -> dict:
    """Apply face/body edits. Default 0..1. extended=True requires active Slider Unlocker and character_state.shapes bounds."""
    return session.shape_set(
        extended=extended,
        character_handle=character_handle,
        revision=revision,
        edits=[e.model_dump() for e in edits],
    )


@tool
def bone_list(
    character_handle: str | None = None,
    filter: str = '',
    scope: Literal['face', 'head', 'all'] = 'face',
    modified_only: bool = False,
    offset: Annotated[int, Field(ge=0)] = 0,
    limit: Annotated[int, Field(ge=1, le=128)] = 40,
) -> dict:
    """Inspect real KKABMX bone names, parent names, world positions, local axes (right/up/forward), and baseline modifiers."""
    return session.bone_list(
        character_handle=character_handle,
        filter=filter,
        scope=scope,
        modified_only=modified_only,
        offset=offset,
        limit=limit,
    )


@tool
def bone_edit(
    character_handle: str,
    revision: str,
    edits: Annotated[list[BoneEditInput], Field(min_length=1, max_length=32)],
) -> dict:
    """Apply KKABMX bone modifiers (scale/length/position/rotation or reset=True), wait for LateUpdate refresh, and return edit_id."""
    return session.bone_edit(
        character_handle=character_handle,
        revision=revision,
        edits=[e.model_dump(exclude_none=True) for e in edits],
    )


@tool
def overlay_set(
    character_handle: str,
    revision: str,
    tex_type: OverlayTexType,
    png_base64: str | None = None,
) -> dict:
    """Apply or clear (png_base64=None) a KSOX iris/face overlay PNG (max 4 MB, 2048x2048). Returns edit_id."""
    return session.overlay_set(
        character_handle=character_handle,
        revision=revision,
        tex_type=tex_type,
        png_base64=png_base64,
    )


@tool
def asset_search(
    category: str = 'all',
    query: str = '',
    source: Literal['all', 'base', 'mod'] = 'all',
    offset: Annotated[int, Field(ge=0)] = 0,
    limit: Annotated[int, Field(ge=1, le=24)] = 16,
    character_handle: str | None = None,
) -> dict:
    """Search real loaded Koikatsu Maker parts (categories: top, bot, bra, shorts, gloves, panst, socks, shoes_inner/outer, sailor_a/b/c, jacket_a/b/c, pattern; head_base, eyebrow, iris, highlight_up/down, eyeline_up/down, eyeshadow, lip, cheek; hair_parts/hair_back/hair_front/hair_side/hair_ext for hairstyles; accessory aliases all/hair/head/face/neck/body/waist/leg/arm/hand/crotch or numeric ID). Returns narrowed candidates with permanent base:/mod: asset_ids (never runtime remapped IDs)."""
    return session.asset_search(
        category=category,
        query=query,
        source=source,
        offset=offset,
        limit=limit,
        character_handle=character_handle,
    )


@tool
def asset_preview(
    asset_ids: Annotated[list[str], Field(min_length=1, max_length=16)],
    character_handle: str | None = None,
) -> list:
    """Return a numbered thumbnail contact sheet PNG and metadata legend for 1..16 permanent asset_ids."""
    legend, png_bytes = session.asset_preview(
        asset_ids=asset_ids,
        character_handle=character_handle,
    )
    return [json.dumps(legend, ensure_ascii=False), Image(data=png_bytes, format='png')]


@tool
def accessory_add(
    character_handle: str,
    revision: str,
    items: Annotated[list[AccessoryAddInput], Field(min_length=1, max_length=20)],
    allow_add_slot: bool = False,
) -> dict:
    """Batch-add accessories by permanent asset_id with built-in parent_key, pos (cm), rot (deg), non-uniform XYZ scl, and colors. Set allow_add_slot=True to expand beyond 20 slots via MoreAccessories."""
    return session.accessory_add(
        character_handle=character_handle,
        revision=revision,
        items=[i.model_dump(exclude_none=True) for i in items],
        allow_add_slot=allow_add_slot,
    )


@tool
def accessory_duplicate(
    character_handle: str,
    revision: str,
    items: Annotated[list[AccessoryDuplicateInput], Field(min_length=1, max_length=20)],
    allow_add_slot: bool = False,
) -> dict:
    """Batch-duplicate equipped accessory slots with optional left-right mirror (swapping _L/_R or a_n_hair_pin/_R and mirroring X pos / Y,Z rot) and pos/rot offsets."""
    return session.accessory_duplicate(
        character_handle=character_handle,
        revision=revision,
        items=[i.model_dump(exclude_none=True) for i in items],
        allow_add_slot=allow_add_slot,
    )


@tool
def accessory_group_create(character_handle: str, revision: str, parent_slot: int,
                           children: Annotated[list[int], Field(min_length=1, max_length=19)]) -> dict:
    """Create a flat Accessory Parents group on one built-in attachment point, preserving positions. Use accessory_group_transform for linked edits. No nested or overlapping groups."""
    return session.accessory_group_create(character_handle, revision, parent_slot, children)


@tool
def accessory_group_transform(character_handle: str, revision: str, parent_slot: int,
                              translation: list[float] | None = None, rotation: list[float] | None = None,
                              scale: float = 1.) -> dict:
    """Transform a flat group around its parent pivot. Deltas in anchor-local Maker units, XYZ degrees and uniform scale factor. Does not change attachment bones."""
    return session.accessory_group_transform(character_handle, revision, parent_slot, translation, rotation, scale)


@tool
def hair_accessory_set(character_handle: str, revision: str, slot: int,
                       match_color: Annotated[bool, Field(strict=True)],
                       gloss: Annotated[bool, Field(strict=True)]) -> dict:
    """Set native HairAccessoryCustomizer color matching and gloss on a slot listed in character_state.kitbash.hair_accessories."""
    return session.hair_accessory_set(character_handle, revision, slot, match_color, gloss)


@tool
def accessory_snap_to_surface(
    character_handle: str, revision: str, slot: int, target: str = 'hair',
    yaw: float = 0, offset_cm: float = .1, max_move_cm: float = 5,
    align_axis: Literal['keep', 'x', '-x', 'y', '-y', 'z', '-z'] = 'keep',
    apply: Annotated[bool, Field(strict=True)] = False,
) -> dict:
    """Preview a ray through the accessory mesh center at render_preview yaw. Target hair, hair_front/back/side/ext, face or clothing slot. Optional local axis faces the surface normal. apply=True commits an undoable transform; not a permanent constraint."""
    return session.accessory_snap_to_surface(character_handle, revision, slot, target, yaw,
                                             offset_cm, max_move_cm, align_axis, apply)


@tool
def accessory_transform(
    character_handle: str,
    revision: str,
    items: Annotated[list[AccessoryTransformInput], Field(min_length=1, max_length=20)],
) -> dict:
    """Batch-update equipped accessory parent_key (built-in bone), pos (cm), rot (deg), non-uniform XYZ scl, colors, or no_shake."""
    return session.accessory_transform(
        character_handle=character_handle,
        revision=revision,
        items=[i.model_dump(exclude_none=True) for i in items],
    )


@tool
def accessory_remove(
    character_handle: str,
    revision: str,
    slots: Annotated[list[int], Field(min_length=1, max_length=20)],
) -> dict:
    """Batch-remove occupied accessory slots (returns edit_id for revert)."""
    return session.accessory_remove(
        character_handle=character_handle,
        revision=revision,
        slots=slots,
    )


@tool
def clothes_uv_export(
    clothes_id: str,
    mode: Literal['base', 'uv_guide', 'both'] = 'both',
    uv_size: Annotated[int, Field(ge=256, le=1024)] = 512,
    character_handle: str | None = None,
) -> list:
    """Export original base texture (DumpBaseTexture) and/or true mesh UV wireframe guide (rasterized from Mesh.uv/triangles) separately for a KCOX clothes_id (e.g. ct_clothesBot, ct_clothesTop, ct_top_parts_C)."""
    meta, images = session.clothes_uv_export(
        clothes_id=clothes_id,
        mode=mode,
        uv_size=uv_size,
        character_handle=character_handle,
    )
    out: list = [json.dumps({**meta, 'returned_images': [label for label, _ in images]}, ensure_ascii=False)]
    for _, png_bytes in images:
        out.append(Image(data=png_bytes, format='png'))
    return out


@tool
def clothes_overlay_set(
    character_handle: str,
    revision: str,
    clothes_id: str,
    png_base64: str | None = None,
    override_base: bool = False,
) -> dict:
    """Apply or clear (png_base64=None) a transparent PNG KCOX clothes overlay on the current outfit coordinate. Returns edit_id for independent revert."""
    return session.clothes_overlay_set(
        character_handle=character_handle,
        revision=revision,
        clothes_id=clothes_id,
        png_base64=png_base64,
        override_base=override_base,
    )


@tool
def material_list(
    object_type: Literal['clothing', 'accessory', 'hair', 'character', 'all'] = 'clothing',
    slot: Annotated[int, Field(ge=0)] | None = None,
    filter: str = '',
    character_handle: str | None = None,
) -> dict:
    """List exact renderers, material names, shaders, shared_renderer_count, and current color/float properties on the current outfit."""
    return session.material_list(
        object_type=object_type,
        slot=slot,
        filter=filter,
        character_handle=character_handle,
    )


@tool
def accessory_shader_set(character_handle: str, revision: str, slot: int, renderer_name: str,
                         material_name: str, expected_shader: str, shader_name: str) -> dict:
    """Change one unshared accessory shader. Check material_list.accessory_shaders first. If supports_main_tex is true, use material_set directly even if has_main_tex is false. Undo later texture edits before reverting this shader."""
    return session.accessory_shader_set(character_handle, revision, slot, renderer_name,
                                        material_name, expected_shader, shader_name)


@tool
def material_set(
    character_handle: str,
    revision: str,
    edits: Annotated[list[MaterialEditInput], Field(min_length=1, max_length=24)],
) -> dict:
    """Edit MaterialEditor color/float/texture properties on an exact (object_type, slot, renderer_name, material_name). Refuses shared same-name materials unless allow_shared_material=True. For a shader change use accessory_shader_set."""
    return session.material_set(
        character_handle=character_handle,
        revision=revision,
        edits=[e.model_dump(exclude_none=True) for e in edits],
    )


@tool
def coordinate_set(
    character_handle: str,
    revision: str,
    coordinate_type: Annotated[int, Field(ge=0, le=6)],
) -> dict:
    """Switch active outfit coordinate (0=School01..6=Casual) while preserving current coordinate edits."""
    return session.coordinate_set(
        character_handle=character_handle,
        revision=revision,
        coordinate_type=coordinate_type,
    )


@tool
def revert_edit(
    character_handle: str,
    revision: str,
    edit_id: str,
) -> dict:
    """Independently revert one prior shape_set, bone_edit, overlay_set, or accessory_* edit by its edit_id."""
    return session.revert_edit(
        character_handle=character_handle,
        revision=revision,
        edit_id=edit_id,
    )


@tool
def card_save_new(
    character_handle: str,
    revision: str,
    card_name: str,
    user_approved: bool = False,
    refresh_photos: bool = True,
    reload_saved: bool = False,
) -> dict:
    """Save the active Maker character as a brand-new PNG card inside UserData/chara/{female|male}/_maker_mcp/. Requires user_approved=True and latest revision; never overwrites. reload_saved=True reloads only this new card and clears undo history. Check reloaded before continuing."""
    return session.card_save_new(
        character_handle=character_handle,
        revision=revision,
        card_name=card_name,
        user_approved=user_approved,
        refresh_photos=refresh_photos,
        reload_saved=reload_saved,
    )


if __name__ == '__main__':
    mcp.run(transport='stdio')
