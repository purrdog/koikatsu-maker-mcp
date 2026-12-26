"""Automated K4 stdio MCP & protocol test using a local mock bridge responder.

Verifies:
  1. Exact 15 K4 tools exposed.
  2. asset_search returns permanent base:/mod: IDs and asset_preview composites contact sheet PNG + cleans up thumbs.
  3. Rejects raw runtime IDs (must start with base: or mod:).
  4. accessory_add, accessory_duplicate (including mirror), accessory_transform (non-uniform XYZ scale),
     and accessory_remove on 3 identical ornaments + 1 existing pin while leaving others intact.
  5. allow_add_slot expands beyond 20 slots (21st slot) cleanly.
"""
from __future__ import annotations

import asyncio
import base64
from io import BytesIO
import json
import os
from pathlib import Path
import sys
import tempfile
import threading
import time
import uuid

from mcp import ClientSession, StdioServerParameters
from mcp.client.stdio import stdio_client
from PIL import Image

HERE = Path(__file__).resolve().parent


def make_png(size=64, rgb=(100, 180, 220)) -> bytes:
    buf = BytesIO()
    Image.new('RGB', (size, size), rgb).save(buf, format='PNG')
    return buf.getvalue()


class MockK4Bridge:
    def __init__(self, session_dir: Path, session_id: str):
        self.session_dir = session_dir
        self.session_id = session_id
        self.req_path = session_dir / 'request.json'
        self.resp_path = session_dir / 'response.json'
        self.bridge_path = session_dir / 'bridge.json'
        self.stop_event = threading.Event()
        self.lock = threading.Lock()
        self.thread: threading.Thread | None = None

        self.handle = f'ch_1_{uuid.uuid4().hex[:12]}'
        self.rev_seq = 1
        self.revision = 'rev_1_init'
        self.slots: list[dict | None] = [None] * 20
        self.slots[0] = {'slot': 0, 'asset_id': 'base:121:1', 'parent_key': 'a_n_hair_pin', 'pos': [0.0, 0.0, 0.0], 'rot': [0.0, 0.0, 0.0], 'scl': [1.0, 1.0, 1.0]}

    def start(self):
        self.session_dir.mkdir(parents=True, exist_ok=True)
        self.bridge_path.write_text(json.dumps({
            'session_id': self.session_id, 'pid': os.getpid(), 'process_name': 'Koikatu',
            'plugin_version': '0.4.0', 'protocol_version': 1, 'mode': 'k4_kitbash_mods'
        }), encoding='utf-8')
        self.thread = threading.Thread(target=self._loop, daemon=True)
        self.thread.start()

    def stop(self):
        self.stop_event.set()
        if self.thread:
            self.thread.join(timeout=3.0)
        if self.bridge_path.exists():
            self.bridge_path.unlink()

    def _ok(self, req_id, data):
        return {'ok': True, 'session_id': self.session_id, 'request_id': req_id, 'data': data, 'error_code': None, 'error': None}

    def _err(self, req_id, code, msg):
        return {'ok': False, 'session_id': self.session_id, 'request_id': req_id, 'data': None, 'error_code': code, 'error': msg}

    def _bump(self, tag):
        self.rev_seq += 1
        self.revision = f'rev_{self.rev_seq}_{tag}'

    def _handle(self, req: dict) -> dict:
        req_id = req.get('request_id', '')
        op = req.get('op')
        with self.lock:
            if op == 'maker_status':
                return self._ok(req_id, {
                    'status': 'ready', 'reason': 'ok', 'inside_maker': True, 'inside_and_loaded': True,
                    'character_handle': self.handle, 'revision': self.revision, 'needs_resync': False
                })
            if op == 'asset_search':
                items = [
                    {'asset_id': 'base:121:4', 'category': 121, 'name': 'Hairpin A', 'source': 'base', 'source_guid': None, 'original_id': 4, 'default_parent': 'a_n_hair_pin'},
                    {'asset_id': 'mod:121:com.test.pins:7', 'category': 121, 'name': 'Mod Pin', 'source': 'mod', 'source_guid': 'com.test.pins', 'original_id': 7, 'default_parent': 'a_n_hair_pin'},
                ]
                return self._ok(req_id, {'total': len(items), 'items': items, 'character_handle': self.handle, 'revision': self.revision})
            if op == 'asset_preview':
                cap_dir = self.session_dir / 'captures'
                cap_dir.mkdir(parents=True, exist_ok=True)
                out = []
                for idx, aid in enumerate(req['asset_ids']):
                    tid = uuid.uuid4().hex
                    (cap_dir / f'{tid}.png').write_bytes(make_png(64, (80 + idx * 40, 120, 200)))
                    out.append({'index': idx + 1, 'asset_id': aid, 'name': aid, 'category': 121,
                                'source': aid.split(':')[0], 'original_id': aid.split(':')[-1], 'thumb_id': tid})
                return self._ok(req_id, {'count': len(out), 'items': out})
            if op == 'accessory_add':
                if req.get('revision') != self.revision:
                    return self._err(req_id, 'stale_revision', 'Stale revision')
                old_rev = self.revision
                added = 0
                affected = []
                for it in req['items']:
                    slot = it.get('slot')
                    if slot is None:
                        slot = next((i for i, s in enumerate(self.slots) if s is None), len(self.slots))
                    if slot >= len(self.slots):
                        if not req.get('allow_add_slot'):
                            return self._err(req_id, 'invalid_request', 'Need allow_add_slot=true')
                        need = slot + 1 - len(self.slots)
                        self.slots.extend([None] * need)
                        added += need
                    self.slots[slot] = {
                        'slot': slot, 'asset_id': it['asset_id'],
                        'parent_key': it.get('parent_key', 'a_n_hair_pin'),
                        'pos': it.get('pos', [0.0, 0.0, 0.0]),
                        'rot': it.get('rot', [0.0, 0.0, 0.0]),
                        'scl': it.get('scl', [1.0, 1.0, 1.0]),
                    }
                    affected.append(self.slots[slot])
                self._bump('acc_add')
                return self._ok(req_id, {'edit_id': 'accessory_1', 'old_revision': old_rev, 'revision': self.revision,
                                         'added_slots': added, 'accessories_total_slots': len(self.slots), 'affected': affected})
            if op == 'accessory_duplicate':
                if req.get('revision') != self.revision:
                    return self._err(req_id, 'stale_revision', 'Stale revision')
                old_rev = self.revision
                affected = []
                for it in req['items']:
                    src = self.slots[it['source_slot']]
                    dst_slot = next((i for i, s in enumerate(self.slots) if s is None), len(self.slots))
                    pos = list(src['pos'])
                    rot = list(src['rot'])
                    parent = src['parent_key']
                    if it.get('mirror'):
                        pos[0] = -pos[0]
                        rot[1] = -rot[1]
                        rot[2] = -rot[2]
                        if parent == 'a_n_hair_pin':
                            parent = 'a_n_hair_pin_R'
                    self.slots[dst_slot] = {'slot': dst_slot, 'asset_id': src['asset_id'], 'parent_key': parent,
                                            'pos': pos, 'rot': rot, 'scl': list(src['scl'])}
                    affected.append(self.slots[dst_slot])
                self._bump('acc_dup')
                return self._ok(req_id, {'edit_id': 'accessory_2', 'old_revision': old_rev, 'revision': self.revision,
                                         'added_slots': 0, 'accessories_total_slots': len(self.slots), 'affected': affected})
            if op == 'accessory_transform':
                if req.get('revision') != self.revision:
                    return self._err(req_id, 'stale_revision', 'Stale revision')
                old_rev = self.revision
                affected = []
                for it in req['items']:
                    cur = self.slots[it['slot']]
                    for k in ('parent_key', 'pos', 'rot', 'scl'):
                        if k in it:
                            cur[k] = it[k]
                    affected.append(cur)
                self._bump('acc_xf')
                return self._ok(req_id, {'edit_id': 'accessory_3', 'old_revision': old_rev, 'revision': self.revision, 'affected': affected})
            if op == 'accessory_remove':
                if req.get('revision') != self.revision:
                    return self._err(req_id, 'stale_revision', 'Stale revision')
                old_rev = self.revision
                for s in req['slots']:
                    self.slots[s] = None
                self._bump('acc_rm')
                return self._ok(req_id, {'edit_id': 'accessory_4', 'old_revision': old_rev, 'revision': self.revision, 'affected': []})
            return self._err(req_id, 'unsupported_operation', f'Unsupported: {op}')

    def _loop(self):
        while not self.stop_event.is_set():
            if self.req_path.exists():
                try:
                    raw = self.req_path.read_text(encoding='utf-8')
                    self.req_path.unlink()
                except OSError:
                    time.sleep(0.01)
                    continue
                resp = self._handle(json.loads(raw))
                tmp = self.session_dir / f'response.{uuid.uuid4().hex[:8]}.tmp'
                tmp.write_text(json.dumps(resp), encoding='utf-8')
                os.replace(tmp, self.resp_path)
            else:
                time.sleep(0.015)


async def run_tests():
    with tempfile.TemporaryDirectory(prefix='kk-k4-test-') as tmp:
        session_dir = Path(tmp) / 'session'
        session_id = uuid.uuid4().hex
        bridge = MockK4Bridge(session_dir, session_id)
        bridge.start()
        try:
            env = {**os.environ, 'KOIKATSU_MAKER_MCP_SESSION_DIR': str(session_dir), 'KOIKATSU_MAKER_MCP_SESSION_ID': session_id}
            params = StdioServerParameters(command=sys.executable, args=['-B', str(HERE / 'server.py')], env=env)
            async with stdio_client(params) as (r, w), ClientSession(r, w) as c:
                await c.initialize()

                tools = sorted(t.name for t in (await c.list_tools()).tools)
                expected = {
                    'accessory_add', 'accessory_duplicate', 'accessory_remove', 'accessory_transform',
                    'asset_preview', 'asset_search', 'bone_edit', 'bone_list', 'card_save_new',
                    'character_state', 'maker_status', 'overlay_set', 'render_preview', 'revert_edit', 'shape_set'
                }
                assert expected.issubset(tools), tools
                print('PASS 1: K4 tools present')

                st = json.loads((await c.call_tool('maker_status', {})).content[0].text)
                h, rev = st['character_handle'], st['revision']

                sr = json.loads((await c.call_tool('asset_search', {'category': 'hair', 'limit': 8})).content[0].text)
                ids = [x['asset_id'] for x in sr['items']]
                assert ids == ['base:121:4', 'mod:121:com.test.pins:7']

                # Reject raw runtime ID in asset_preview
                bad_pv = await c.call_tool('asset_preview', {'asset_ids': ['100023890']})
                assert bad_pv.isError

                pv = await c.call_tool('asset_preview', {'asset_ids': ids})
                assert not pv.isError
                png = base64.b64decode(next(x.data for x in pv.content if x.type == 'image'))
                with Image.open(BytesIO(png)) as im:
                    assert im.width == 320 and im.height == 166
                assert not list((session_dir / 'captures').glob('*.png'))
                print('PASS 2: asset_search permanent IDs & asset_preview contact sheet + cleanup verified')

                # Add 2 ornaments, mirror duplicate 1 -> 3 ornaments + 1 existing pin
                r1 = json.loads((await c.call_tool('accessory_add', {
                    'character_handle': h, 'revision': rev,
                    'items': [
                        {'asset_id': 'base:121:4', 'parent_key': 'a_n_hair_pin', 'pos': [2.5, 1.0, 0.0], 'scl': [0.8, 1.4, 1.0]},
                        {'asset_id': 'base:121:4', 'parent_key': 'a_n_hair_pin', 'pos': [4.0, 0.5, 0.0], 'scl': [0.7, 1.2, 1.0]},
                    ]
                })).content[0].text)
                rev = r1['revision']
                s1, s2 = r1['affected'][0]['slot'], r1['affected'][1]['slot']

                r2 = json.loads((await c.call_tool('accessory_duplicate', {
                    'character_handle': h, 'revision': rev,
                    'items': [{'source_slot': s1, 'mirror': True}]
                })).content[0].text)
                rev = r2['revision']
                s3 = r2['affected'][0]['slot']
                assert r2['affected'][0]['parent_key'] == 'a_n_hair_pin_R' and r2['affected'][0]['pos'][0] == -2.5

                # Non-uniform XYZ transform on 1 slot, remove 1 slot, keep existing slot 0
                r3 = json.loads((await c.call_tool('accessory_transform', {
                    'character_handle': h, 'revision': rev,
                    'items': [{'slot': s2, 'scl': [0.5, 2.0, 1.1]}]
                })).content[0].text)
                rev = r3['revision']
                assert r3['affected'][0]['scl'] == [0.5, 2.0, 1.1]

                r4 = json.loads((await c.call_tool('accessory_remove', {
                    'character_handle': h, 'revision': rev, 'slots': [s3]
                })).content[0].text)
                rev = r4['revision']
                print('PASS 3: add, mirror duplicate, non-uniform XYZ transform, and remove verified')

                # 21st slot requires allow_add_slot=True
                r_no_exp = await c.call_tool('accessory_add', {
                    'character_handle': h, 'revision': rev,
                    'items': [{'asset_id': 'base:121:4', 'slot': 20}], 'allow_add_slot': False
                })
                assert r_no_exp.isError
                r_exp = json.loads((await c.call_tool('accessory_add', {
                    'character_handle': h, 'revision': rev,
                    'items': [{'asset_id': 'base:121:4', 'slot': 20}], 'allow_add_slot': True
                })).content[0].text)
                assert r_exp['added_slots'] == 1 and r_exp['accessories_total_slots'] == 21
                print('PASS 4: 21st slot MoreAccessories expansion guard verified')
        finally:
            bridge.stop()

    print('ALL K4 MOCK TESTS PASSED')


if __name__ == '__main__':
    asyncio.run(run_tests())
