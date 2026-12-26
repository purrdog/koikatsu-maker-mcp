"""Preflight for Koikatsu native outfit channels. Runtime still verifies loaded asset IDs."""
import re

CATEGORIES = {'top': 105, 'bot': 106, 'bra': 107, 'shorts': 108, 'gloves': 109,
              'panst': 110, 'socks': 111, 'shoes_inner': 112, 'shoes_outer': 112}


def category(asset):
    match = isinstance(asset, str) and re.fullmatch(r'(?:base:([0-9]+)|mod:([0-9]+):.+):[0-9]+', asset)
    if not match:
        raise ValueError('Use permanent base:/mod: IDs from asset_search.')
    return int(match[1] or match[2])


def fields(obj, allowed):
    if not isinstance(obj, dict) or not obj or not obj.keys() <= allowed:
        raise ValueError(f'Expected nonempty object with keys from {sorted(allowed)}.')
    return obj.items()


def validate_outfit(edits):
    if not isinstance(edits, list) or not 1 <= len(edits) <= 9:
        raise ValueError('Expected 1..9 clothing edits.')
    seen = set()
    for edit in edits:
        fields(edit, {'part', 'asset_id', 'sub_parts', 'channels'})
        part = edit.get('part')
        if not isinstance(part, str) or part not in CATEGORIES or part in seen or len(edit) < 2:
            raise ValueError('Invalid, duplicate or empty clothing edit.')
        seen.add(part)
        if 'asset_id' in edit and category(edit['asset_id']) != CATEGORIES[part]:
            raise ValueError(f'Wrong asset category for {part}.')
        if 'sub_parts' in edit:
            groups = {category(asset) - 'abc'.index(key)
                      for key, asset in fields(edit['sub_parts'], {'a', 'b', 'c'})}
            if part != 'top' or groups not in ({200}, {210}):
                raise ValueError('Use one family of jacket or sailor subparts on top only.')
        if 'channels' not in edit:
            continue
        for _, channel in fields(edit['channels'], {'1', '2', '3', '4'}):
            for key, value in fields(channel, {'color', 'pattern_color', 'pattern', 'tile_x', 'tile_y'}):
                if key == 'pattern':
                    if category(value) != 430:
                        raise ValueError('Expected pattern ID from category 430.')
                elif key.startswith('tile_'):
                    if type(value) not in (int, float) or not .1 <= value <= 10:
                        raise ValueError('Tiling must be in [0.1, 10].')
                elif not isinstance(value, str) or not re.fullmatch(r'#[a-fA-F0-9]{6}', value):
                    raise ValueError('Use #RRGGBB for clothing colors.')
