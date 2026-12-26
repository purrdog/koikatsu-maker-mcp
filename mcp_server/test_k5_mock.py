"""Automated K5 stdio MCP & protocol test using a local mock bridge responder.

Verifies:
  1. All 20 K5 tools exposed.
  2. clothes_uv_export returns BOTH base_texture and uv_guide PNGs distinctly and cleans up capture files.
  3. clothes_overlay_set stages transparent PNG via input_id, scopes to coordinate 0, and coordinate_set(1)
     shows coordinate 1 unaffected.
  4. material_set updates exact ribbon material, blocks shared same-name material without allow_shared_material=True,
     and rejects shader swaps (deferred in K5).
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


def make_png(size=128, rgba=(255, 255, 255, 255)) -> bytes:
    buf = BytesIO()
    Image.new('RGBA', (size, size), rgba).save(buf, format='PNG')
    return buf.getvalue()


class MockK5Bridge:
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
        self.coord = 0
        self.clothes_overlays: dict[int, dict[str, bytes]] = {0: {}, 1: {}}
        self.ribbon_color = {0: '#CC2222FF', 1: '#CC2222FF'}

    def start(self):
        self.session_dir.mkdir(parents=True, exist_ok=True)
        self.bridge_path.write_text(json.dumps({
            'session_id': self.session_id, 'pid': os.getpid(), 'process_name': 'Koikatu',
            'plugin_version': '0.5.0', 'protocol_version': 1, 'mode': 'k5_clothes_materials'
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
            if op == 'clothes_uv_export':
                cap = self.session_dir / 'captures'
                cap.mkdir(parents=True, exist_ok=True)
                bid = uuid.uuid4().hex
                uid = uuid.uuid4().hex
                (cap / f'{bid}.png').write_bytes(make_png(128, (180, 40, 40, 255)))
                (cap / f'{uid}.png').write_bytes(make_png(128, (20, 220, 200, 255)))
                return self._ok(req_id, {
                    'clothes_id': req['clothes_id'], 'mode': req['mode'], 'renderer_count': 1, 'uv_triangle_count': 512,
                    'base_capture_id': bid if req['mode'] in ('base', 'both') else None, 'base_width': 128, 'base_height': 128,
                    'uv_capture_id': uid if req['mode'] in ('uv_guide', 'both') else None, 'uv_width': 128, 'uv_height': 128,
                })
            if op == 'clothes_overlay_set':
                if req.get('revision') != self.revision:
                    return self._err(req_id, 'stale_revision', 'Stale revision')
                old_rev = self.revision
                iid = req.get('input_id')
                cid = req['clothes_id']
                if iid:
                    p = self.session_dir / 'inputs' / f'{iid}.png'
                    data = p.read_bytes()
                    p.unlink()
                    self.clothes_overlays[self.coord][cid] = data
                else:
                    self.clothes_overlays[self.coord].pop(cid, None)
                self._bump('kcox')
                return self._ok(req_id, {'edit_id': 'clothes_overlay_1', 'old_revision': old_rev, 'revision': self.revision,
                                         'clothes_id': cid, 'coordinate_type': self.coord, 'present': cid in self.clothes_overlays[self.coord]})
            if op == 'material_list':
                return self._ok(req_id, {
                    'coordinate_type': self.coord, 'count': 2,
                    'materials': [
                        {'object_type': 'clothing', 'slot': 0, 'renderer_name': 'o_ribbon', 'material_name': 'ribbon_mat',
                         'shared_renderer_count': 1, 'colors': {'_Color': self.ribbon_color[self.coord]}},
                        {'object_type': 'clothing', 'slot': 0, 'renderer_name': 'o_sleeve_l', 'material_name': 'shared_mat',
                         'shared_renderer_count': 2, 'colors': {'_Color': '#FFFFFFFF'}},
                    ]
                })
            if op == 'material_set':
                if req.get('revision') != self.revision:
                    return self._err(req_id, 'stale_revision', 'Stale revision')
                old_rev = self.revision
                for e in req['edits']:
                    if e['material_name'] == 'shared_mat' and not e.get('allow_shared_material'):
                        return self._err(req_id, 'invalid_request', 'material shared_mat is shared by multiple renderers')
                    if e['material_name'] == 'ribbon_mat' and e['kind'] == 'color':
                        self.ribbon_color[self.coord] = e['color']
                self._bump('mat')
                return self._ok(req_id, {'edit_id': 'material_2', 'old_revision': old_rev, 'revision': self.revision,
                                         'applied': [{'material_name': 'ribbon_mat', 'after_color': self.ribbon_color[self.coord]}]})
            if op == 'coordinate_set':
                if req.get('revision') != self.revision:
                    return self._err(req_id, 'stale_revision', 'Stale revision')
                old_rev = self.revision
                prev = self.coord
                self.coord = req['coordinate_type']
                self._bump('coord')
                return self._ok(req_id, {
                    'old_revision': old_rev, 'revision': self.revision,
                    'previous_coordinate_type': prev, 'coordinate_type': self.coord,
                    'clothes_overlays': {'slots': [{'clothes_id': 'ct_clothesBot', 'has_overlay': 'ct_clothesBot' in self.clothes_overlays[self.coord]}]}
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
    with tempfile.TemporaryDirectory(prefix='kk-k5-test-') as tmp:
        session_dir = Path(tmp) / 'session'
        session_id = uuid.uuid4().hex
        bridge = MockK5Bridge(session_dir, session_id)
        bridge.start()
        try:
            env = {**os.environ, 'KOIKATSU_MAKER_MCP_SESSION_DIR': str(session_dir), 'KOIKATSU_MAKER_MCP_SESSION_ID': session_id}
            params = StdioServerParameters(command=sys.executable, args=['-B', str(HERE / 'server.py')], env=env)
            async with stdio_client(params) as (r, w), ClientSession(r, w) as c:
                await c.initialize()

                tools = sorted(t.name for t in (await c.list_tools()).tools)
                assert len(tools) >= 20 and {'clothes_uv_export', 'clothes_overlay_set', 'material_list', 'material_set', 'coordinate_set'}.issubset(tools), tools
                print(f'PASS 1: all K5 tools verified ({len(tools)} total)')

                st = json.loads((await c.call_tool('maker_status', {})).content[0].text)
                h, rev = st['character_handle'], st['revision']

                uv = await c.call_tool('clothes_uv_export', {'clothes_id': 'ct_clothesBot', 'mode': 'both'})
                assert not uv.isError
                uv_meta = json.loads(uv.content[0].text)
                imgs = [x for x in uv.content if x.type == 'image']
                assert uv_meta['returned_images'] == ['base_texture', 'uv_guide'] and len(imgs) == 2
                assert not list((session_dir / 'captures').glob('*.png'))
                print('PASS 2: clothes_uv_export returned distinct base_texture + uv_guide and cleaned up')

                # Apply skirt overlay on coord 0
                b64 = base64.b64encode(make_png(128, (255, 220, 80, 200))).decode('ascii')
                r_ov = json.loads((await c.call_tool('clothes_overlay_set', {
                    'character_handle': h, 'revision': rev, 'clothes_id': 'ct_clothesBot', 'png_base64': b64
                })).content[0].text)
                rev = r_ov['revision']
                assert r_ov['present'] is True

                # Reject shared material without opt-in and reject shader kind
                r_shared = await c.call_tool('material_set', {
                    'character_handle': h, 'revision': rev,
                    'edits': [{'object_type': 'clothing', 'slot': 0, 'renderer_name': 'o_sleeve_l', 'material_name': 'shared_mat',
                               'property_name': '_Color', 'kind': 'color', 'color': '#112233'}]
                })
                assert r_shared.isError and 'shared' in str(r_shared.content)

                r_shader = await c.call_tool('material_set', {
                    'character_handle': h, 'revision': rev,
                    'edits': [{'object_type': 'clothing', 'slot': 0, 'renderer_name': 'o_ribbon', 'material_name': 'ribbon_mat',
                               'property_name': 'shader', 'kind': 'shader'}]
                })
                assert r_shader.isError

                # Update ribbon material on coord 0
                r_mat = json.loads((await c.call_tool('material_set', {
                    'character_handle': h, 'revision': rev,
                    'edits': [{'object_type': 'clothing', 'slot': 0, 'renderer_name': 'o_ribbon', 'material_name': 'ribbon_mat',
                               'property_name': '_Color', 'kind': 'color', 'color': '#2288EE'}]
                })).content[0].text)
                rev = r_mat['revision']
                print('PASS 3: shared-material guard, shader-defer guard, and ribbon material_set verified')

                # Switch to coord 1 -> verify unaffected, then back to coord 0 -> verify preserved
                c1 = json.loads((await c.call_tool('coordinate_set', {'character_handle': h, 'revision': rev, 'coordinate_type': 1})).content[0].text)
                rev = c1['revision']
                assert c1['clothes_overlays']['slots'][0]['has_overlay'] is False
                m1 = json.loads((await c.call_tool('material_list', {'character_handle': h})).content[0].text)
                assert m1['materials'][0]['colors']['_Color'] == '#CC2222FF'

                c0 = json.loads((await c.call_tool('coordinate_set', {'character_handle': h, 'revision': rev, 'coordinate_type': 0})).content[0].text)
                assert c0['clothes_overlays']['slots'][0]['has_overlay'] is True
                m0 = json.loads((await c.call_tool('material_list', {'character_handle': h})).content[0].text)
                assert m0['materials'][0]['colors']['_Color'] == '#2288EE'
                print('PASS 4: coordinate switch & return preserved coord 0 without leaking into coord 1')
        finally:
            bridge.stop()

    print('ALL K5 MOCK TESTS PASSED')


if __name__ == '__main__':
    asyncio.run(run_tests())
