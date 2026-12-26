"""Offline aggregate survey. Never writes cards, names, paths or texture data."""
import argparse
from collections import Counter
import json
import os
from pathlib import Path

from inspect_card import inspect_card


def survey(root):
    plugins, populated, errors, totals, lengths = (Counter() for _ in range(5))
    shapes = {'face': Counter(), 'body': Counter()}
    for path in root.rglob('*.png'):
        if '_maker_mcp' in path.parts:
            continue
        try:
            card = inspect_card(path)
            if not card['face_shapes'] or not card['body_shapes']:
                raise ValueError('Missing sliders')
            props = {k for k, v in card['kkex'].items() if v['property_count']}
            outside = {key: [i for i, x in enumerate(card[key + '_shapes']) if not 0 <= x <= 1]
                       for key in shapes}
        except Exception as exc:
            errors[type(exc).__name__] += 1
            continue
        totals['cards'] += 1
        totals['with_kkex_block'] += 'KKEx' in card['blocks']
        totals['outside_01'] += any(outside.values())
        plugins.update(card['kkex_keys'])
        populated.update(props)
        lengths[f"{card['face_count']}/{card['body_count']}"] += 1
        for key, indices in outside.items():
            shapes[key].update(indices)
    return dict(totals=totals, errors=errors, slider_counts=lengths, outside_by_index=shapes,
                plugin_entries=plugins, plugins_with_properties=populated)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('root', type=Path, nargs='?')
    root = parser.parse_args().root
    if root is None:
        game_root = os.environ.get('KOIKATSU_GAME_ROOT', '').strip()
        if not game_root:
            parser.error('Pass a card folder path or set KOIKATSU_GAME_ROOT')
        root = Path(game_root) / 'UserData/chara'
    if not root.is_dir():
        parser.error('Card folder not found')
    print(json.dumps(survey(root), indent=2))
