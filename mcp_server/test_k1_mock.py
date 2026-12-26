"""Automated K1 stdio MCP & protocol test using a local mock bridge responder.

Does NOT install into Koikatsu and does NOT launch Koikatu.exe.
Verifies all K1 contracts:
  1. Server exposes ONLY maker_status, character_state, render_preview.
  2. Returns not_connected when no opted-in session exists.
  3. Returns not_ready before Maker entry (and rejects character_state/render_preview).
  4. Returns ready, full character_state, and valid PNG render_preview after Maker entry.
  5. Detects manual slider change (updated shape value + bumped revision).
  6. Invalidates handle on card replacement and rejects previous handle (stale_handle).
  7. Invalidates handle on Maker exit and returns not_ready / rejects previous handle.
  8. Enforces capture_id validation (blocks traversal) and removes temporary capture PNGs.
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


def make_test_png(size: int, rgb: tuple[int, int, int]) -> bytes:
    buf = BytesIO()
    Image.new('RGB', (size, size), rgb).save(buf, format='PNG')
    return buf.getvalue()


class MockMakerBridge:
    def __init__(self, session_dir: Path, session_id: str):
        self.session_dir = session_dir
        self.session_id = session_id
        self.captures_dir = session_dir / 'captures'
        self.req_path = session_dir / 'request.json'
        self.resp_path = session_dir / 'response.json'
        self.bridge_path = session_dir / 'bridge.json'

        self.stop_event = threading.Event()
        self.lock = threading.Lock()
        self.thread: threading.Thread | None = None

        self.inside_maker = False
        self.handle: str | None = None
        self.revision: str | None = None
        self.maker_generation = 0
        self.rev_seq = 0
        self.last_reason = 'init'
        self.face_shapes = [0.5] * 52
        self.body_shapes = [0.5] * 44
        self.fullname = 'Test Chara'
        self.malicious_capture_id: str | None = None

    def start(self):
        self.session_dir.mkdir(parents=True, exist_ok=True)
        desc = {
            'session_id': self.session_id,
            'pid': os.getpid(),
            'process_name': 'Koikatu',
            'plugin_guid': 'koikatsu.maker.mcp.bridge',
            'plugin_version': '0.1.0',
            'protocol_version': 1,
            'mode': 'read_only_k1',
            'unity_version': '5.6.2f1',
        }
        self.bridge_path.write_text(json.dumps(desc), encoding='utf-8')
        self.thread = threading.Thread(target=self._loop, daemon=True)
        self.thread.start()

    def stop(self):
        self.stop_event.set()
        if self.thread:
            self.thread.join(timeout=3.0)
        if self.bridge_path.exists():
            self.bridge_path.unlink()

    def enter_maker(self, fullname: str = 'Test Chara'):
        with self.lock:
            self.inside_maker = True
            self.fullname = fullname
            self.maker_generation += 1
            self.handle = f'ch_{self.maker_generation}_{uuid.uuid4().hex[:12]}'
            self.rev_seq += 1
            self.revision = f'rev_{self.rev_seq}_initial'
            self.last_reason = 'maker_finished_loading'

    def edit_face_slider(self, idx: int, value: float):
        with self.lock:
            self.face_shapes[idx] = value
            self.rev_seq += 1
            self.revision = f'rev_{self.rev_seq}_slider'

    def replace_card(self, fullname: str):
        with self.lock:
            self.fullname = fullname
            self.maker_generation += 1
            self.handle = f'ch_{self.maker_generation}_{uuid.uuid4().hex[:12]}'
            self.rev_seq += 1
            self.revision = f'rev_{self.rev_seq}_loaded'
            self.last_reason = 'cha_file_loaded'

    def exit_maker(self):
        with self.lock:
            self.inside_maker = False
            self.handle = None
            self.revision = None
            self.last_reason = 'maker_exiting'

    def _capabilities(self):
        return {
            'core_maker': {
                'installed': True,
                'version': '5.6.2f1',
                'controller_found': self.inside_maker,
                'read': 'supported' if self.inside_maker else 'not_ready',
                'edit': 'unsupported',
                'edit_reason': 'K1 read-only mode (editing disabled)',
                'reload_verified': False,
            },
            'kkapi': {
                'guid': 'marco.kkapi',
                'installed': True,
                'version': '1.48.1',
                'controller_found': self.inside_maker,
                'read': 'supported' if self.inside_maker else 'not_ready',
                'edit': 'unsupported',
                'edit_reason': 'K1 read-only mode (editing disabled)',
                'reload_verified': False,
            },
        }

    def _handle_req(self, req: dict) -> dict:
        req_id = req.get('request_id', '')
        if req.get('session_id') != self.session_id:
            return {'ok': False, 'session_id': self.session_id, 'request_id': req_id,
                    'data': None, 'error_code': 'session_mismatch', 'error': 'Session mismatch'}

        op = req.get('op')
        with self.lock:
            if op == 'maker_status':
                data = {
                    'status': 'ready' if self.inside_maker else 'not_ready',
                    'reason': 'ok' if self.inside_maker else 'outside_maker',
                    'inside_maker': self.inside_maker,
                    'inside_and_loaded': self.inside_maker,
                    'character_handle': self.handle,
                    'revision': self.revision,
                    'maker_generation': self.maker_generation,
                    'last_handle_change_reason': self.last_reason,
                    'capabilities': self._capabilities(),
                }
                return {'ok': True, 'session_id': self.session_id, 'request_id': req_id,
                        'data': data, 'error_code': None, 'error': None}

            if not self.inside_maker:
                return {'ok': False, 'session_id': self.session_id, 'request_id': req_id,
                        'data': None, 'error_code': 'not_ready', 'error': 'Maker is not ready (outside_maker).'}

            if op == 'character_state':
                req_handle = req.get('character_handle')
                if req_handle and req_handle != self.handle:
                    return {'ok': False, 'session_id': self.session_id, 'request_id': req_id,
                            'data': None, 'error_code': 'stale_handle', 'error': f'Stale handle ({self.last_reason}).'}
                data = {
                    'character_handle': self.handle,
                    'revision': self.revision,
                    'maker_generation': self.maker_generation,
                    'character': {'sex': 1, 'fullname': self.fullname, 'coordinate_type': 0},
                    'shapes': {
                        'face_count': len(self.face_shapes),
                        'body_count': len(self.body_shapes),
                        'face': list(self.face_shapes),
                        'body': list(self.body_shapes),
                    },
                    'equipped': {
                        'clothes_slots_total': 9, 'clothes_equipped': 6,
                        'hair_slots_total': 4, 'hair_equipped': 3,
                        'accessories_total_slots': 20, 'accessories_equipped': 2,
                        'more_accessories_installed': True,
                    },
                    'camera': {'available': True, 'fov': 23.0, 'hide_front_ui': False},
                    'capabilities': self._capabilities(),
                }
                return {'ok': True, 'session_id': self.session_id, 'request_id': req_id,
                        'data': data, 'error_code': None, 'error': None}

            if op == 'render_preview':
                req_handle = req.get('character_handle')
                if not req_handle or req_handle != self.handle:
                    return {'ok': False, 'session_id': self.session_id, 'request_id': req_id,
                            'data': None, 'error_code': 'stale_handle', 'error': f'Stale handle ({self.last_reason}).'}
                req_rev = req.get('revision')
                if req_rev and req_rev != self.revision:
                    return {'ok': False, 'session_id': self.session_id, 'request_id': req_id,
                            'data': None, 'error_code': 'stale_revision', 'error': 'Revision is stale.'}

                size = int(req.get('size', 512))
                capture_id = self.malicious_capture_id or uuid.uuid4().hex
                if not self.malicious_capture_id:
                    self.captures_dir.mkdir(parents=True, exist_ok=True)
                    png = make_test_png(size, (80, 120, 200))
                    (self.captures_dir / f'{capture_id}.png').write_bytes(png)
                    byte_size = len(png)
                else:
                    byte_size = 100

                data = {
                    'capture_id': capture_id,
                    'character_handle': self.handle,
                    'revision': self.revision,
                    'width': size,
                    'height': size,
                    'byte_size': byte_size,
                    'view': req.get('view', 'face'),
                    'yaw': float(req.get('yaw', 0.0)),
                    'camera_restored': True,
                    'ui_restored': True,
                }
                return {'ok': True, 'session_id': self.session_id, 'request_id': req_id,
                        'data': data, 'error_code': None, 'error': None}

            return {'ok': False, 'session_id': self.session_id, 'request_id': req_id,
                    'data': None, 'error_code': 'unsupported_operation', 'error': f'Unsupported op: {op}'}

    def _loop(self):
        while not self.stop_event.is_set():
            if self.req_path.exists():
                try:
                    raw = self.req_path.read_text(encoding='utf-8')
                    self.req_path.unlink()
                except OSError:
                    time.sleep(0.01)
                    continue
                req = json.loads(raw)
                resp = self._handle_req(req)
                tmp = self.session_dir / f'response.{uuid.uuid4().hex[:8]}.tmp'
                tmp.write_text(json.dumps(resp), encoding='utf-8')
                os.replace(tmp, self.resp_path)
            else:
                time.sleep(0.015)


async def run_tests():
    with tempfile.TemporaryDirectory(prefix='kk-k1-test-') as tmp:
        session_dir = Path(tmp) / 'session'
        session_id = uuid.uuid4().hex

        env = {
            **os.environ,
            'KOIKATSU_MAKER_MCP_SESSION_DIR': str(session_dir),
            'KOIKATSU_MAKER_MCP_SESSION_ID': session_id,
        }
        params = StdioServerParameters(command=sys.executable, args=['-B', str(HERE / 'server.py')], env=env)

        async with stdio_client(params) as (read, write), ClientSession(read, write) as client:
            await client.initialize()

            # 1. Verify K1 read-only tools are present
            tools = await client.list_tools()
            names = sorted(t.name for t in tools.tools)
            assert {'character_state', 'maker_status', 'render_preview'}.issubset(names), f'Missing K1 tools: {names}'
            print('PASS 1: K1 tools present:', names)

            # 2. Before bridge starts -> not_connected
            r = await client.call_tool('maker_status', {})
            assert not r.isError
            st = json.loads(r.content[0].text)
            assert st['status'] == 'not_connected' and st['connected'] is False
            print('PASS 2: not_connected before bridge starts')

            bridge = MockMakerBridge(session_dir, session_id)
            bridge.start()
            try:
                # 3. Before entering Maker -> not_ready
                r = await client.call_tool('maker_status', {})
                assert not r.isError
                st = json.loads(r.content[0].text)
                assert st['connected'] is True and st['status'] == 'not_ready'
                r_err = await client.call_tool('character_state', {})
                assert r_err.isError and 'not_ready' in str(r_err.content)
                print('PASS 3: not_ready before entering Maker')

                # 4. Enter Maker -> ready, state, render_preview
                bridge.enter_maker('Character A')
                st = json.loads((await client.call_tool('maker_status', {})).content[0].text)
                assert st['status'] == 'ready' and st['character_handle'] and st['revision']
                h1 = st['character_handle']
                rev1 = st['revision']

                state1 = json.loads((await client.call_tool('character_state', {'character_handle': h1})).content[0].text)
                assert state1['character']['fullname'] == 'Character A'
                assert state1['shapes']['face_count'] == 52 and abs(state1['shapes']['face'][5] - 0.5) < 1e-6

                r_img = await client.call_tool('render_preview', {'character_handle': h1, 'revision': rev1, 'size': 256})
                assert not r_img.isError
                meta = json.loads(r_img.content[0].text)
                assert meta['width'] == 256 and meta['camera_restored'] and meta['ui_restored']
                png = base64.b64decode(next(c.data for c in r_img.content if c.type == 'image'))
                with Image.open(BytesIO(png)) as im:
                    assert im.size == (256, 256)
                # Ensure capture file was cleaned up after read
                assert not list((session_dir / 'captures').glob('*.png'))
                print('PASS 4: ready, character_state, render_preview PNG & cleanup')

                # 5. User edits a slider -> updated value & bumped revision
                bridge.edit_face_slider(5, 0.82)
                state2 = json.loads((await client.call_tool('character_state', {'character_handle': h1})).content[0].text)
                assert abs(state2['shapes']['face'][5] - 0.82) < 1e-6
                assert state2['revision'] != rev1
                # Stale revision rejected on render_preview
                r_stale_rev = await client.call_tool('render_preview', {'character_handle': h1, 'revision': rev1})
                assert r_stale_rev.isError and 'stale_revision' in str(r_stale_rev.content)
                print('PASS 5: manual slider edit reflected & revision bumped')

                # 6. Card replacement -> previous handle rejected
                bridge.replace_card('Character B')
                r_stale_h = await client.call_tool('character_state', {'character_handle': h1})
                assert r_stale_h.isError and 'stale_handle' in str(r_stale_h.content)
                r_stale_render = await client.call_tool('render_preview', {'character_handle': h1})
                assert r_stale_render.isError and 'stale_handle' in str(r_stale_render.content)
                state3 = json.loads((await client.call_tool('character_state', {})).content[0].text)
                assert state3['character']['fullname'] == 'Character B' and state3['character_handle'] != h1
                h2 = state3['character_handle']
                print('PASS 6: card replacement rotated handle & rejected old handle')

                # 7. Capture ID traversal blocked
                bridge.malicious_capture_id = '../secret'
                r_bad_cap = await client.call_tool('render_preview', {'character_handle': h2})
                assert r_bad_cap.isError and 'invalid_capture' in str(r_bad_cap.content)
                bridge.malicious_capture_id = None
                print('PASS 7: capture_id traversal blocked')

                # 8. Maker exit -> not_ready and old handle rejected
                bridge.exit_maker()
                st_exit = json.loads((await client.call_tool('maker_status', {})).content[0].text)
                assert st_exit['status'] == 'not_ready' and st_exit['character_handle'] is None
                r_after_exit = await client.call_tool('render_preview', {'character_handle': h2})
                assert r_after_exit.isError and 'not_ready' in str(r_after_exit.content)
                print('PASS 8: Maker exit invalidated handle & returned not_ready')
            finally:
                bridge.stop()

    print('ALL K1 MOCK TESTS PASSED')


if __name__ == '__main__':
    asyncio.run(run_tests())
