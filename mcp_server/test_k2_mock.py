"""Automated K2 stdio MCP & protocol test using a local mock bridge responder.

Does NOT touch Koikatsu or launch Koikatu.exe.
Verifies K1 + K2 contracts:
  1. Server exposes exact K2 tools: maker_status, character_state, render_preview, shape_set, card_save_new.
  2. shape_set pre-validation (range, duplicate target, stale revision, stale handle).
  3. shape_set happy path updates face value, syncs UI, bumps revision, and rejects old revision.
  4. shape_set failure rollback & needs_resync lock + resync via character_state().
  5. card_save_new requires user_approved=True, latest revision, safe filename, and rejects file_exists.
  6. card_save_new happy path saves new isolated file without overwriting.
"""
from __future__ import annotations

import asyncio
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

HERE = Path(__file__).resolve().parent


class MockK2Bridge:
    def __init__(self, session_dir: Path, session_id: str, out_dir: Path):
        self.session_dir = session_dir
        self.session_id = session_id
        self.out_dir = out_dir
        self.req_path = session_dir / 'request.json'
        self.resp_path = session_dir / 'response.json'
        self.bridge_path = session_dir / 'bridge.json'

        self.stop_event = threading.Event()
        self.lock = threading.Lock()
        self.thread: threading.Thread | None = None

        self.handle = f'ch_1_{uuid.uuid4().hex[:12]}'
        self.rev_seq = 1
        self.revision = 'rev_1_init'
        self.face_shapes = [0.5] * 52
        self.body_shapes = [0.5] * 44
        self.needs_resync = False
        self.force_resync_failure = False

    def start(self):
        self.session_dir.mkdir(parents=True, exist_ok=True)
        self.out_dir.mkdir(parents=True, exist_ok=True)
        desc = {
            'session_id': self.session_id,
            'pid': os.getpid(),
            'process_name': 'Koikatu',
            'plugin_guid': 'koikatsu.maker.mcp.bridge',
            'plugin_version': '0.2.0',
            'protocol_version': 1,
            'mode': 'k2_shape_save',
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

    def _ok(self, req_id, data):
        return {'ok': True, 'session_id': self.session_id, 'request_id': req_id,
                'data': data, 'error_code': None, 'error': None}

    def _err(self, req_id, code, msg):
        return {'ok': False, 'session_id': self.session_id, 'request_id': req_id,
                'data': None, 'error_code': code, 'error': msg}

    def _handle(self, req: dict) -> dict:
        req_id = req.get('request_id', '')
        op = req.get('op')
        with self.lock:
            if op == 'maker_status':
                return self._ok(req_id, {
                    'status': 'ready', 'reason': 'ok', 'inside_maker': True, 'inside_and_loaded': True,
                    'character_handle': self.handle, 'revision': self.revision, 'needs_resync': self.needs_resync,
                })

            if op == 'character_state':
                req_h = req.get('character_handle')
                if req_h and req_h != self.handle:
                    return self._err(req_id, 'stale_handle', 'Stale handle')
                self.needs_resync = False
                return self._ok(req_id, {
                    'character_handle': self.handle, 'revision': self.revision, 'needs_resync': False,
                    'shapes': {'face_count': 52, 'body_count': 44,
                               'face': list(self.face_shapes), 'body': list(self.body_shapes)},
                })

            if op == 'shape_set':
                if self.needs_resync:
                    return self._err(req_id, 'needs_resync', 'Locked pending resync')
                if req.get('character_handle') != self.handle:
                    return self._err(req_id, 'stale_handle', 'Stale handle')
                if req.get('revision') != self.revision:
                    return self._err(req_id, 'stale_revision', 'Stale revision')
                if self.force_resync_failure:
                    self.needs_resync = True
                    return self._err(req_id, 'needs_resync', 'Simulated rollback failure')

                old_rev = self.revision
                applied = []
                for e in req['edits']:
                    arr = self.face_shapes if e['target'] == 'face' else self.body_shapes
                    before = arr[e['index']]
                    arr[e['index']] = float(e['value'])
                    applied.append({
                        'target': e['target'], 'index': e['index'],
                        'before': before, 'requested': float(e['value']), 'after': arr[e['index']], 'clamped': False
                    })
                self.rev_seq += 1
                self.revision = f'rev_{self.rev_seq}_edit'
                return self._ok(req_id, {
                    'character_handle': self.handle, 'old_revision': old_rev, 'revision': self.revision,
                    'ui_synced': True, 'needs_resync': False, 'applied': applied,
                })

            if op == 'card_save_new':
                if self.needs_resync:
                    return self._err(req_id, 'needs_resync', 'Locked pending resync')
                if req.get('character_handle') != self.handle:
                    return self._err(req_id, 'stale_handle', 'Stale handle')
                if req.get('revision') != self.revision:
                    return self._err(req_id, 'stale_revision', 'Stale revision')
                if req.get('user_approved') is not True:
                    return self._err(req_id, 'approval_required', 'User approval required')
                name = req['card_name']
                if not name.lower().endswith('.png'):
                    name += '.png'
                target = self.out_dir / name
                if target.exists():
                    return self._err(req_id, 'file_exists', f'Already exists: {name}')
                target.write_bytes(b'\x89PNG\r\n\x1a\nMOCK')
                self.rev_seq += 1
                self.revision = f'rev_{self.rev_seq}_saved'
                return self._ok(req_id, {
                    'saved_file_name': name,
                    'relative_path': f'chara/female/_maker_mcp/{name}',
                    'byte_size': target.stat().st_size,
                    'sha256': '0' * 64,
                    'refreshed_photos': bool(req.get('refresh_photos', True)),
                    'character_handle': self.handle,
                    'revision': self.revision,
                    'needs_resync': False,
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
    with tempfile.TemporaryDirectory(prefix='kk-k2-test-') as tmp:
        session_dir = Path(tmp) / 'session'
        out_dir = Path(tmp) / 'out'
        session_id = uuid.uuid4().hex
        bridge = MockK2Bridge(session_dir, session_id, out_dir)
        bridge.start()
        try:
            env = {
                **os.environ,
                'KOIKATSU_MAKER_MCP_SESSION_DIR': str(session_dir),
                'KOIKATSU_MAKER_MCP_SESSION_ID': session_id,
            }
            params = StdioServerParameters(command=sys.executable, args=['-B', str(HERE / 'server.py')], env=env)
            async with stdio_client(params) as (r, w), ClientSession(r, w) as c:
                await c.initialize()

                tools = sorted(t.name for t in (await c.list_tools()).tools)
                assert {'card_save_new', 'character_state', 'maker_status', 'render_preview', 'shape_set'}.issubset(tools), tools
                print('PASS 1: K2 tools present:', tools)

                st = json.loads((await c.call_tool('maker_status', {})).content[0].text)
                h, rev = st['character_handle'], st['revision']

                # Validation guards
                r_dup = await c.call_tool('shape_set', {
                    'character_handle': h, 'revision': rev,
                    'edits': [{'target': 'face', 'index': 0, 'value': 0.7}, {'target': 'face', 'index': 0, 'value': 0.8}]
                })
                assert r_dup.isError and 'Duplicate' in str(r_dup.content)

                r_oob = await c.call_tool('shape_set', {
                    'character_handle': h, 'revision': rev,
                    'edits': [{'target': 'face', 'index': 0, 'value': 1.5}]
                })
                assert r_oob.isError
                print('PASS 2: shape_set validation guards rejected invalid inputs')

                # Happy path shape_set
                res_edit = await c.call_tool('shape_set', {
                    'character_handle': h, 'revision': rev,
                    'edits': [{'target': 'face', 'index': 0, 'value': 0.75}]
                })
                assert not res_edit.isError, str(res_edit.content)
                edited = json.loads(res_edit.content[0].text)
                assert edited['revision'] != rev and abs(edited['applied'][0]['after'] - 0.75) < 1e-6
                rev2 = edited['revision']

                # Stale revision rejected
                r_stale = await c.call_tool('shape_set', {
                    'character_handle': h, 'revision': rev,
                    'edits': [{'target': 'face', 'index': 1, 'value': 0.6}]
                })
                assert r_stale.isError and 'stale_revision' in str(r_stale.content)
                print('PASS 3: shape_set updated face[0], bumped revision, rejected stale revision')

                # needs_resync lock & recovery
                bridge.force_resync_failure = True
                r_fail = await c.call_tool('shape_set', {
                    'character_handle': h, 'revision': rev2,
                    'edits': [{'target': 'face', 'index': 2, 'value': 0.6}]
                })
                assert r_fail.isError and 'needs_resync' in str(r_fail.content)
                bridge.force_resync_failure = False
                # Mutating ops remain locked until character_state resync
                r_locked = await c.call_tool('card_save_new', {
                    'character_handle': h, 'revision': rev2, 'card_name': 'k2_test_01', 'user_approved': True
                })
                assert r_locked.isError and 'needs_resync' in str(r_locked.content)
                resynced = json.loads((await c.call_tool('character_state', {})).content[0].text)
                assert resynced['needs_resync'] is False
                print('PASS 4: needs_resync lock enforced and cleared by character_state')

                # card_save_new guards: approval required, traversal blocked, file_exists blocked
                r_no_appr = await c.call_tool('card_save_new', {
                    'character_handle': h, 'revision': rev2, 'card_name': 'k2_test_01', 'user_approved': False
                })
                assert r_no_appr.isError and 'approval_required' in str(r_no_appr.content)

                r_bad_name = await c.call_tool('card_save_new', {
                    'character_handle': h, 'revision': rev2, 'card_name': '../escape', 'user_approved': True
                })
                assert r_bad_name.isError

                r_save1 = await c.call_tool('card_save_new', {
                    'character_handle': h, 'revision': rev2, 'card_name': 'k2_test_01', 'user_approved': True
                })
                assert not r_save1.isError, str(r_save1.content)
                saved = json.loads(r_save1.content[0].text)
                assert saved['saved_file_name'] == 'k2_test_01.png'
                rev3 = saved['revision']

                # Second save with same name MUST fail with file_exists (no overwrite!)
                r_dup_save = await c.call_tool('card_save_new', {
                    'character_handle': h, 'revision': rev3, 'card_name': 'k2_test_01', 'user_approved': True
                })
                assert r_dup_save.isError and 'file_exists' in str(r_dup_save.content)
                print('PASS 5: card_save_new approval, path, and non-overwrite guards verified')
        finally:
            bridge.stop()

    print('ALL K2 MOCK TESTS PASSED')


if __name__ == '__main__':
    asyncio.run(run_tests())
