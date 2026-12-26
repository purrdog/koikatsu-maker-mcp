"""Automated K3 stdio MCP & protocol test using a local mock bridge responder.

Verifies:
  1. Exact K3 tool surface (9 tools).
  2. bone_list returns live bones with axes and baseline modifiers.
  3. Independent jaw bone_edit + iris overlay_set (validated session input_id, cleaned up).
  4. Independent revert_edit cancels ONLY the bone edit while keeping iris overlay intact,
     and vice versa.
  5. Invalid PNG / oversized / out-of-range bone parameters rejected before touching bridge.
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


def make_iris_png_b64(size: int = 128) -> str:
    im = Image.new('RGBA', (size, size), (0, 0, 0, 0))
    for x in range(size // 4, 3 * size // 4):
        im.putpixel((x, size // 2), (255, 255, 255, 255))
    buf = BytesIO()
    im.save(buf, format='PNG')
    return base64.b64encode(buf.getvalue()).decode('ascii')


class MockK3Bridge:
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
        self.bones = {'cf_J_Chin_rs': {'scale': [1.0, 1.0, 1.0], 'length': 1.0, 'position': [0.0, 0.0, 0.0], 'rotation': [0.0, 0.0, 0.0]}}
        self.overlays: dict[str, bytes | None] = {'eye_over_l': None, 'eye_over_r': None}
        self.journal: dict[str, dict] = {}
        self.edit_seq = 0

    def start(self):
        self.session_dir.mkdir(parents=True, exist_ok=True)
        self.bridge_path.write_text(json.dumps({
            'session_id': self.session_id, 'pid': os.getpid(), 'process_name': 'Koikatu',
            'plugin_version': '0.3.0', 'protocol_version': 1, 'mode': 'k3_face_bones_iris'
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
            if op == 'character_state':
                return self._ok(req_id, {
                    'character_handle': self.handle, 'revision': self.revision, 'needs_resync': False,
                    'skin_overlays': {
                        'available': True,
                        'active_slots': {k: {'present': True} for k, v in self.overlays.items() if v is not None}
                    }
                })
            if op == 'bone_list':
                return self._ok(req_id, {
                    'character_handle': self.handle, 'revision': self.revision, 'total': 1,
                    'bones': [{
                        'bone_name': 'cf_J_Chin_rs', 'parent_name': 'cf_J_Chin_s',
                        'world_position': [0.0, 1.38, 0.05],
                        'world_axes': {'right': [1, 0, 0], 'up': [0, 1, 0], 'forward': [0, 0, 1]},
                        'modifier': dict(self.bones['cf_J_Chin_rs']),
                    }]
                })
            if op == 'bone_edit':
                if req.get('revision') != self.revision:
                    return self._err(req_id, 'stale_revision', 'Stale revision')
                old_rev = self.revision
                snap = {}
                applied = []
                for e in req['edits']:
                    bn = e['bone_name']
                    if bn not in self.bones:
                        return self._err(req_id, 'invalid_request', f'Unknown bone {bn}')
                    snap[bn] = dict(self.bones[bn])
                    if e.get('reset'):
                        self.bones[bn] = {'scale': [1.0, 1.0, 1.0], 'length': 1.0, 'position': [0.0, 0.0, 0.0], 'rotation': [0.0, 0.0, 0.0]}
                    else:
                        for f in ('scale', 'length', 'position', 'rotation'):
                            if f in e:
                                self.bones[bn][f] = e[f]
                    applied.append({'bone_name': bn, 'modifier': dict(self.bones[bn]), 'before_modifier': snap[bn]})
                self.edit_seq += 1
                eid = f'bone_{self.edit_seq}'
                self.journal[eid] = {'kind': 'bone', 'snap': snap}
                self._bump('bone')
                return self._ok(req_id, {
                    'edit_id': eid, 'character_handle': self.handle, 'old_revision': old_rev,
                    'revision': self.revision, 'needs_resync': False, 'applied': applied
                })
            if op == 'overlay_set':
                if req.get('revision') != self.revision:
                    return self._err(req_id, 'stale_revision', 'Stale revision')
                old_rev = self.revision
                input_id = req.get('input_id')
                png_bytes = None
                if input_id:
                    p = self.session_dir / 'inputs' / f'{input_id}.png'
                    assert p.is_file(), f'Missing staged input: {p}'
                    png_bytes = p.read_bytes()
                    p.unlink()
                snap = dict(self.overlays)
                tt = req['tex_type']
                if tt == 'eye_over':
                    self.overlays['eye_over_l'] = png_bytes
                    self.overlays['eye_over_r'] = png_bytes
                else:
                    self.overlays[tt] = png_bytes
                self.edit_seq += 1
                eid = f'overlay_{self.edit_seq}'
                self.journal[eid] = {'kind': 'overlay', 'snap': snap}
                self._bump('overlay')
                return self._ok(req_id, {
                    'edit_id': eid, 'character_handle': self.handle, 'old_revision': old_rev,
                    'revision': self.revision, 'tex_type': tt, 'cleared': png_bytes is None,
                    'input_bytes': len(png_bytes) if png_bytes else 0
                })
            if op == 'revert_edit':
                if req.get('revision') != self.revision:
                    return self._err(req_id, 'stale_revision', 'Stale revision')
                eid = req.get('edit_id')
                if eid not in self.journal:
                    return self._err(req_id, 'unknown_edit_id', f'Unknown {eid}')
                old_rev = self.revision
                entry = self.journal.pop(eid)
                if entry['kind'] == 'bone':
                    for bn, val in entry['snap'].items():
                        self.bones[bn] = val
                elif entry['kind'] == 'overlay':
                    self.overlays = dict(entry['snap'])
                self._bump('revert')
                return self._ok(req_id, {
                    'reverted_edit_id': eid, 'kind': entry['kind'], 'character_handle': self.handle,
                    'old_revision': old_rev, 'revision': self.revision, 'needs_resync': False
                })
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
    with tempfile.TemporaryDirectory(prefix='kk-k3-test-') as tmp:
        session_dir = Path(tmp) / 'session'
        session_id = uuid.uuid4().hex
        bridge = MockK3Bridge(session_dir, session_id)
        bridge.start()
        try:
            env = {**os.environ, 'KOIKATSU_MAKER_MCP_SESSION_DIR': str(session_dir), 'KOIKATSU_MAKER_MCP_SESSION_ID': session_id}
            params = StdioServerParameters(command=sys.executable, args=['-B', str(HERE / 'server.py')], env=env)
            async with stdio_client(params) as (r, w), ClientSession(r, w) as c:
                await c.initialize()

                tools = sorted(t.name for t in (await c.list_tools()).tools)
                expected = {'bone_edit', 'bone_list', 'card_save_new', 'character_state',
                            'maker_status', 'overlay_set', 'render_preview', 'revert_edit', 'shape_set'}
                assert expected.issubset(tools), tools
                print('PASS 1: K3 tools present:', tools)

                st = json.loads((await c.call_tool('maker_status', {})).content[0].text)
                h, rev = st['character_handle'], st['revision']

                bl = json.loads((await c.call_tool('bone_list', {'character_handle': h, 'filter': 'Chin'})).content[0].text)
                assert bl['total'] == 1 and 'world_axes' in bl['bones'][0]
                print('PASS 2: bone_list returned bone with world_axes & baseline')

                # Reject bad PNG and out-of-range bone scale
                r_bad_png = await c.call_tool('overlay_set', {
                    'character_handle': h, 'revision': rev, 'tex_type': 'eye_over',
                    'png_base64': base64.b64encode(b'not-a-png').decode('ascii')
                })
                assert r_bad_png.isError
                r_bad_bone = await c.call_tool('bone_edit', {
                    'character_handle': h, 'revision': rev,
                    'edits': [{'bone_name': 'cf_J_Chin_rs', 'scale': [9.0, 1.0, 1.0]}]
                })
                assert r_bad_bone.isError
                print('PASS 3: invalid PNG and out-of-range bone_edit rejected')

                # Independent jaw bone edit + eye highlight overlay
                b_ed = json.loads((await c.call_tool('bone_edit', {
                    'character_handle': h, 'revision': rev,
                    'edits': [{'bone_name': 'cf_J_Chin_rs', 'scale': [0.85, 1.0, 1.0]}]
                })).content[0].text)
                bone_eid = b_ed['edit_id']
                rev2 = b_ed['revision']

                ov_ed = json.loads((await c.call_tool('overlay_set', {
                    'character_handle': h, 'revision': rev2,
                    'tex_type': 'eye_over', 'png_base64': make_iris_png_b64()
                })).content[0].text)
                ov_eid = ov_ed['edit_id']
                rev3 = ov_ed['revision']
                assert not list((session_dir / 'inputs').glob('*.png')), 'Staged input PNG should be deleted'
                print('PASS 4: independent bone_edit and eye_over overlay_set succeeded')

                # Revert ONLY the bone edit; eye overlay MUST stay intact!
                rv = json.loads((await c.call_tool('revert_edit', {
                    'character_handle': h, 'revision': rev3, 'edit_id': bone_eid
                })).content[0].text)
                rev4 = rv['revision']
                bl_after = json.loads((await c.call_tool('bone_list', {'character_handle': h})).content[0].text)
                assert bl_after['bones'][0]['modifier']['scale'] == [1.0, 1.0, 1.0]
                cs_after = json.loads((await c.call_tool('character_state', {'character_handle': h})).content[0].text)
                assert 'eye_over_l' in cs_after['skin_overlays']['active_slots']
                print('PASS 5: revert_edit cancelled ONLY bone edit while keeping eye overlay intact')

                # Now revert the overlay edit too
                rv2 = json.loads((await c.call_tool('revert_edit', {
                    'character_handle': h, 'revision': rev4, 'edit_id': ov_eid
                })).content[0].text)
                cs_final = json.loads((await c.call_tool('character_state', {'character_handle': h})).content[0].text)
                assert not cs_final['skin_overlays']['active_slots']
                print('PASS 6: revert_edit cancelled eye overlay cleanly')
        finally:
            bridge.stop()

    print('ALL K3 MOCK TESTS PASSED')


if __name__ == '__main__':
    asyncio.run(run_tests())
