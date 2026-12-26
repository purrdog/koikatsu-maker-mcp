"""File-based serial session client for an opt-in Koikatu Maker bridge.

Security & isolation invariants (K1):
- No loopback HTTP or network sockets.
- Never launches, attaches to, or kills Koikatu.exe.
- Connects ONLY to an explicitly opted-in session (env vars or user-only active.json).
- Serializes all requests (concurrency = 1) with random session_id, request_id,
  atomic file replacement, and validated session-local capture IDs with byte limits.
"""
from __future__ import annotations

import base64
import ctypes
from io import BytesIO
import json
import math
import os
from pathlib import Path
import re
import tempfile
import threading
import time
import uuid

from PIL import Image as Pillow, ImageDraw

SESSION_ID_RE = re.compile(r'^[0-9a-fA-F]{16,64}$')
CAPTURE_ID_RE = re.compile(r'^[0-9a-fA-F]{16,64}$')
CARD_NAME_RE = re.compile(r'^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$')
PNG_MAGIC = b'\x89PNG\r\n\x1a\n'
MAX_PNG_BYTES = 4 * 1024 * 1024
MAX_OVERLAY_DIM = 2048
ALLOWED_OVERLAY_TYPES = frozenset({
    'eye_over', 'eye_over_l', 'eye_over_r',
    'eye_under', 'eye_under_l', 'eye_under_r',
    'face_over', 'face_under', 'eyebrow_under', 'eyeline_under',
})
PROTOCOL_VERSION = 1

ENV_SESSION_DIR = 'KOIKATSU_MAKER_MCP_SESSION_DIR'
ENV_SESSION_ID = 'KOIKATSU_MAKER_MCP_SESSION_ID'


def default_sessions_root() -> Path:
    base = os.environ.get('LOCALAPPDATA') or tempfile.gettempdir()
    return (Path(base) / 'KoikatsuMakerMCP' / 'sessions').resolve()


def _is_pid_alive(pid: int) -> bool:
    if not isinstance(pid, int) or pid <= 0:
        return False
    if os.name == 'nt':
        PROCESS_QUERY_LIMITED_INFORMATION = 0x1000
        STILL_ACTIVE = 259
        kernel32 = ctypes.windll.kernel32
        handle = kernel32.OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, False, pid)
        if not handle:
            return False
        try:
            code = ctypes.c_ulong(0)
            if not kernel32.GetExitCodeProcess(handle, ctypes.byref(code)):
                return False
            return code.value == STILL_ACTIVE
        finally:
            kernel32.CloseHandle(handle)
    try:
        os.kill(pid, 0)
        return True
    except OSError:
        return False


def _is_within(child: Path, parent: Path) -> bool:
    try:
        child.resolve().relative_to(parent.resolve())
        return True
    except ValueError:
        return False


class BridgeError(RuntimeError):
    def __init__(self, code: str, message: str):
        super().__init__(f'{code}: {message}')
        self.code = code
        self.message = message


class MakerSession:
    def __init__(self, sessions_root: Path | None = None):
        self.sessions_root = (sessions_root or default_sessions_root()).resolve()
        self.lock = threading.Lock()
        self._marks = {}
        self._history = []
        self._cursor = None

    def _observe(self, op, args, data):
        if not self._marks:
            return
        handle, rev = self._cursor
        if (data.get('character_handle', handle) != handle or data.get('needs_resync') or
                args.get('revision', rev) not in (None, rev)):
            self._marks.clear()
            return
        current = data.get('revision', rev)
        if op in ('shape_set', 'hair_set', 'head_set', 'face_detail_set', 'clothes_set') and data.get('edit_id'):
            if len(self._history) >= 32:
                self._marks.clear()
                return
            self._history.append(data['edit_id'])
        elif op == 'revert_edit' and self._history and data.get('reverted_edit_id') == self._history[-1]:
            self._history.pop()
            self._marks = {k: v for k, v in self._marks.items() if v[0] <= len(self._history)}
        elif current != rev or data.get('edit_id') or op in ('coordinate_set', 'revert_edit'):
            self._marks.clear()
            return
        self._cursor = (handle, current)

    @staticmethod
    def _checkpoint_state(state):
        return {key: state.get(key) for key in ('shapes', 'face_details', 'equipped', 'character')}

    def checkpoint(self, character_handle: str, revision: str, name: str, restore: bool) -> dict:
        if not character_handle or not revision or not isinstance(name, str) or not 1 <= len(name.strip()) <= 48:
            raise BridgeError('invalid_request', 'Expected handle, revision and a 1..48 character checkpoint name.')
        name = name.strip()
        status = self.maker_status()
        if status.get('needs_resync') or status.get('character_handle') != character_handle:
            raise BridgeError('checkpoint_conflict', 'Check Maker state before using checkpoints.')
        state = self.character_state(character_handle)
        if state.get('revision') != revision:
            raise BridgeError('stale_revision', 'Read character_state before using checkpoints.')
        snapshot = self._checkpoint_state(state)
        if not restore:
            if not self._marks:
                self._history.clear()
                self._cursor = (character_handle, revision)
            if name in self._marks or len(self._marks) >= 8:
                raise BridgeError('checkpoint_limit', 'Use a new name (maximum 8 active checkpoints).')
            self._marks[name] = (len(self._history), snapshot)
            return dict(name=name, revision=revision, checkpoints=list(self._marks))
        if name not in self._marks or self._cursor != (character_handle, revision):
            raise BridgeError('checkpoint_conflict', 'Checkpoint missing or invalidated by another edit/session.')
        depth, expected = self._marks[name]
        count = len(self._history) - depth
        completed = 0
        try:
            for _ in range(count):
                result = self.revert_edit(character_handle, revision, self._history[-1])
                completed += 1
                if name not in self._marks or result.get('needs_resync'):
                    raise BridgeError('checkpoint_conflict', 'Unexpected journal state.')
                revision = result['revision']
            state = self.character_state(character_handle)
            if name not in self._marks or self._checkpoint_state(state) != expected:
                raise BridgeError('checkpoint_mismatch', 'Readback differs from checkpoint.')
        except Exception as exc:
            self._marks.clear()
            raise BridgeError('checkpoint_incomplete', f'{completed}/{count} undos completed. Inspect character_state: {exc}') from exc
        return dict(name=name, revision=revision, undone=count, verified=True, checkpoints=list(self._marks))

    def _resolve_active_session(self) -> tuple[Path, str, dict] | tuple[None, None, str]:
        env_dir = (os.environ.get(ENV_SESSION_DIR) or '').strip()
        env_id = (os.environ.get(ENV_SESSION_ID) or '').strip()

        if env_dir or env_id:
            if not env_dir or not env_id:
                return None, None, 'Both KOIKATSU_MAKER_MCP_SESSION_DIR and KOIKATSU_MAKER_MCP_SESSION_ID must be set.'
            if not SESSION_ID_RE.fullmatch(env_id):
                return None, None, 'Invalid KOIKATSU_MAKER_MCP_SESSION_ID format.'
            session_dir = Path(env_dir).resolve()
            session_id = env_id
        else:
            pointer = self.sessions_root / 'active.json'
            if not pointer.is_file():
                return None, None, 'No opted-in Koikatsu Maker session found. Launch a dedicated session first.'
            try:
                meta = json.loads(pointer.read_text(encoding='utf-8'))
            except Exception as ex:
                return None, None, f'Could not read active session pointer: {ex}'
            session_id = str(meta.get('session_id') or '').strip()
            raw_dir = str(meta.get('session_dir') or '').strip()
            if not SESSION_ID_RE.fullmatch(session_id) or not raw_dir:
                return None, None, 'Invalid active session pointer.'
            session_dir = Path(raw_dir).resolve()
            if not _is_within(session_dir, self.sessions_root):
                return None, None, 'Active session directory is outside the user session root.'

        if not session_dir.is_dir():
            return None, None, 'Opted-in session directory does not exist.'

        bridge_file = session_dir / 'bridge.json'
        if not bridge_file.is_file():
            return None, None, 'Bridge descriptor (bridge.json) not found; Koikatu.exe bridge is not running.'

        try:
            bridge = json.loads(bridge_file.read_text(encoding='utf-8'))
        except Exception as ex:
            return None, None, f'Could not read bridge.json: {ex}'

        if bridge.get('session_id') != session_id:
            return None, None, 'bridge.json session_id mismatch.'
        if bridge.get('protocol_version') != PROTOCOL_VERSION:
            return None, None, f'Unsupported bridge protocol_version: {bridge.get("protocol_version")}'

        pid = bridge.get('pid')
        if not isinstance(pid, int) or not _is_pid_alive(pid):
            return None, None, 'Recorded bridge process is no longer running.'

        return session_dir, session_id, bridge

    def _call(self, op: str, timeout: float = 15.0, **args) -> dict:
        resolved = self._resolve_active_session()
        if resolved[0] is None:
            raise BridgeError('not_connected', resolved[2])

        session_dir, session_id, bridge = resolved
        pid = bridge['pid']
        request_id = uuid.uuid4().hex
        req_path = session_dir / 'request.json'
        resp_path = session_dir / 'response.json'

        # Clear any stale response file left from a previous timed-out call.
        try:
            if resp_path.exists():
                resp_path.unlink()
        except OSError:
            pass

        payload = dict(session_id=session_id, request_id=request_id, op=op, **args)
        tmp_path = session_dir / f'request.{request_id}.tmp'
        tmp_path.write_text(json.dumps(payload, allow_nan=False), encoding='utf-8')
        os.replace(tmp_path, req_path)

        deadline = time.monotonic() + timeout
        while True:
            if resp_path.exists():
                try:
                    raw = resp_path.read_text(encoding='utf-8')
                except OSError:
                    # Mid-replace on Windows; retry briefly.
                    time.sleep(0.02)
                    continue
                try:
                    resp_path.unlink()
                except OSError:
                    pass
                try:
                    resp = json.loads(raw)
                except Exception as ex:
                    raise BridgeError('invalid_response', f'Failed parsing bridge response: {ex}')

                if resp.get('session_id') != session_id:
                    raise BridgeError('session_mismatch', 'Bridge response session_id did not match.')
                if resp.get('request_id') != request_id:
                    # Stale response from an earlier request; keep waiting until deadline.
                    if time.monotonic() > deadline:
                        raise BridgeError('timeout', f'Timed out waiting for response to {op}.')
                    time.sleep(0.03)
                    continue

                if not resp.get('ok'):
                    code = str(resp.get('error_code') or 'bridge_error')
                    msg = str(resp.get('error') or 'Unknown bridge error')
                    raise BridgeError(code, msg)

                data = resp.get('data')
                if not isinstance(data, dict):
                    raise BridgeError('invalid_response', 'Bridge returned non-object data.')
                self._observe(op, args, data)
                return data

            if not _is_pid_alive(pid):
                raise BridgeError('not_connected', 'Bridge process exited while handling request.')
            if time.monotonic() > deadline:
                # Best-effort cleanup of unread request so it is not processed later.
                try:
                    if req_path.exists():
                        req_path.unlink()
                except OSError:
                    pass
                raise BridgeError('timeout', f'Timed out waiting for bridge response to {op}.')
            time.sleep(0.03)

    def maker_status(self) -> dict:
        resolved = self._resolve_active_session()
        if resolved[0] is None:
            return {
                'status': 'not_connected',
                'connected': False,
                'reason': resolved[2],
                'inside_maker': False,
                'inside_and_loaded': False,
                'character_handle': None,
                'revision': None,
            }

        _, session_id, _ = resolved
        try:
            data = self._call('maker_status', timeout=15.0)
        except BridgeError as ex:
            if ex.code == 'not_connected':
                return {
                    'status': 'not_connected',
                    'connected': False,
                    'reason': ex.message,
                    'inside_maker': False,
                    'inside_and_loaded': False,
                    'character_handle': None,
                    'revision': None,
                }
            raise

        return {'connected': True, 'session_id': session_id, **data}

    def character_state(self, character_handle: str | None = None) -> dict:
        args = {}
        if character_handle is not None:
            if not isinstance(character_handle, str) or not character_handle.strip():
                raise BridgeError('invalid_request', 'character_handle must be a non-empty string if provided.')
            args['character_handle'] = character_handle.strip()
        return self._call('character_state', timeout=15.0, **args)

    def render_preview(
        self,
        character_handle: str,
        revision: str | None = None,
        view: str = 'face',
        yaw: float = 0.0,
        size: int = 512,
        head_yaw: float = 0.0,
        pitch: float = 0.0,
        studio: bool = False,
        background: str | None = None,
        expression: str | None = None,
        gaze: str | None = None,
        light_yaw: float | None = None,
        light_pitch: float | None = None,
        light_color: str | None = None,
        light_intensity: float | None = None,
    ) -> tuple[dict, bytes]:
        if not isinstance(character_handle, str) or not character_handle.strip():
            raise BridgeError('invalid_request', 'character_handle is required.')
        if not isinstance(view, str):
            raise BridgeError('invalid_request', 'view must be a string.')
        vnorm = view.strip().lower()
        if vnorm not in ('face', 'body', 'eyes', 'hair', 'upper_body', 'skirt') and not re.fullmatch(r'accessory:(?:0|[1-9]\d{0,2})', vnorm):
            raise BridgeError('invalid_request', "view must be 'face', 'body', 'eyes', 'hair', 'upper_body', 'skirt', or 'accessory:<slot>'.")
        if type(yaw) not in (int, float) or not math.isfinite(yaw) or not (-180.0 <= float(yaw) <= 180.0):
            raise BridgeError('invalid_request', 'yaw must be a finite number in [-180, 180].')
        if type(pitch) not in (int, float) or not math.isfinite(pitch) or not (-45.0 <= float(pitch) <= 45.0):
            raise BridgeError('invalid_request', 'pitch must be a finite number in [-45, 45].')
        if type(head_yaw) not in (int, float) or not math.isfinite(head_yaw) or not (-45.0 <= float(head_yaw) <= 45.0):
            raise BridgeError('invalid_request', 'head_yaw must be a finite number in [-45, 45].')
        if not isinstance(size, int) or isinstance(size, bool) or not (128 <= size <= 768):
            raise BridgeError('invalid_request', 'size must be an integer in [128, 768].')
        if not isinstance(studio, bool):
            raise BridgeError('invalid_request', 'studio must be a boolean.')

        args: dict = {
            'character_handle': character_handle.strip(),
            'view': vnorm,
            'yaw': float(yaw),
            'size': size,
            'head_yaw': float(head_yaw),
        }
        if abs(float(pitch)) > 0.0:
            args['pitch'] = float(pitch)
        if studio:
            args['studio'] = True
        if background is not None:
            if not isinstance(background, str):
                raise BridgeError('invalid_request', 'background must be a string.')
            b = background.strip()
            bl = b.lower()
            if bl not in ('maker', 'neutral_gray', 'studio', 'dark_gray', 'light_gray') and not re.fullmatch(r'#[0-9a-fA-F]{6}', b):
                raise BridgeError('invalid_request', "background must be 'maker', 'neutral_gray', 'dark_gray', 'light_gray', or '#RRGGBB'.")
            args['background'] = b
        if expression is not None:
            if not isinstance(expression, str) or expression.strip().lower() not in ('keep', 'neutral', 'smile', 'happy_closed', 'open_mouth'):
                raise BridgeError('invalid_request', "expression must be 'keep', 'neutral', 'smile', 'happy_closed', or 'open_mouth'.")
            args['expression'] = expression.strip().lower()
        if gaze is not None:
            if not isinstance(gaze, str) or gaze.strip().lower() not in ('keep', 'front', 'camera'):
                raise BridgeError('invalid_request', "gaze must be 'keep', 'front', or 'camera'.")
            args['gaze'] = gaze.strip().lower()
        if light_yaw is not None:
            if type(light_yaw) not in (int, float) or not math.isfinite(light_yaw) or not (-180.0 <= float(light_yaw) <= 180.0):
                raise BridgeError('invalid_request', 'light_yaw must be a finite number in [-180, 180].')
            args['light_yaw'] = float(light_yaw)
        if light_pitch is not None:
            if type(light_pitch) not in (int, float) or not math.isfinite(light_pitch) or not (-60.0 <= float(light_pitch) <= 85.0):
                raise BridgeError('invalid_request', 'light_pitch must be a finite number in [-60, 85].')
            args['light_pitch'] = float(light_pitch)
        if light_color is not None:
            if not isinstance(light_color, str) or not re.fullmatch(r'#[0-9a-fA-F]{6}', light_color.strip()):
                raise BridgeError('invalid_request', 'light_color must be #RRGGBB.')
            args['light_color'] = light_color.strip().upper()
        if light_intensity is not None:
            if type(light_intensity) not in (int, float) or not math.isfinite(light_intensity) or not (0.1 <= float(light_intensity) <= 3.0):
                raise BridgeError('invalid_request', 'light_intensity must be a finite number in [0.1, 3.0].')
            args['light_intensity'] = float(light_intensity)

        resolved = self._resolve_active_session()
        if resolved[0] is None:
            raise BridgeError('not_connected', resolved[2])
        session_dir = resolved[0]

        if revision is not None:
            if not isinstance(revision, str) or not revision.strip():
                raise BridgeError('invalid_request', 'revision must be a non-empty string if provided.')
            args['revision'] = revision.strip()

        meta = self._call('render_preview', timeout=30.0, **args)

        capture_id = str(meta.get('capture_id') or '')
        if not CAPTURE_ID_RE.fullmatch(capture_id):
            raise BridgeError('invalid_capture', 'Bridge returned an invalid capture_id.')

        captures_root = (session_dir / 'captures').resolve()
        capture_path = (captures_root / f'{capture_id}.png').resolve()
        if not _is_within(capture_path, captures_root):
            raise BridgeError('invalid_capture', 'Capture path escaped session captures directory.')
        if not capture_path.is_file():
            raise BridgeError('missing_capture', 'Bridge did not produce the expected capture file.')

        try:
            byte_len = capture_path.stat().st_size
            if byte_len <= 0 or byte_len > MAX_PNG_BYTES:
                raise BridgeError('invalid_capture', f'Capture PNG size out of bounds ({byte_len} bytes).')
            png_bytes = capture_path.read_bytes()
            if not png_bytes.startswith(PNG_MAGIC):
                raise BridgeError('invalid_capture', 'Capture file is not a valid PNG.')
        finally:
            try:
                capture_path.unlink()
            except OSError:
                pass

        return meta, png_bytes

    def face_detail_set(self, character_handle: str, revision: str, edits: dict) -> dict:
        from face_schema import validate_details
        if not character_handle or not revision or not isinstance(edits, dict):
            raise BridgeError('invalid_request', 'Expected handle, revision and face detail fields.')
        try:
            validate_details(edits)
        except ValueError as exc:
            raise BridgeError('invalid_request', str(exc)) from exc
        return self._call('face_detail_set', timeout=30.0, character_handle=character_handle,
                          revision=revision, edits=edits)

    def face_shape_set(self, character_handle: str, revision: str, values: dict, extended: bool = False) -> dict:
        from face_schema import resolve_shapes
        state = self.character_state(character_handle)
        if state['revision'] != revision:
            raise BridgeError('stale_revision', 'Read character_state before editing.')
        try:
            edits = resolve_shapes(state['shapes']['face_names'], values)
        except ValueError as exc:
            raise BridgeError('invalid_request', str(exc)) from exc
        return self.shape_set(character_handle, revision, edits, extended=extended)

    def clothes_set(self, character_handle: str, revision: str, edits: list[dict]) -> dict:
        from clothes_schema import validate_outfit
        if not character_handle or not revision:
            raise BridgeError('invalid_request', 'Missing character handle or revision.')
        try:
            validate_outfit(edits)
        except ValueError as exc:
            raise BridgeError('invalid_request', str(exc)) from exc
        return self._call('clothes_set', timeout=40.0, character_handle=character_handle,
                          revision=revision, edits=edits)

    def head_set(self, character_handle: str, revision: str, asset_id: str) -> dict:
        if not character_handle or not revision or not isinstance(asset_id, str) or not re.fullmatch(
                r'(?:base:100|mod:100:.+):[0-9]+', asset_id):
            raise BridgeError('invalid_request', 'Expected handle, revision and a category 100 head_base asset_id.')
        return self._call('head_set', timeout=30.0, character_handle=character_handle,
                          revision=revision, asset_id=asset_id)

    def hair_set(self, character_handle: str, revision: str, edits: list[dict]) -> dict:
        import re
        if not character_handle or not revision or not isinstance(edits, list) or not 1 <= len(edits) <= 4:
            raise BridgeError('invalid_request', 'Expected handle, revision and 1..4 hair edits.')
        categories = {'back': 101, 'front': 102, 'side': 103, 'ext': 104}
        seen = set()
        for edit in edits:
            part = edit.get('part') if isinstance(edit, dict) else None
            if not isinstance(part, str) or part not in categories or part in seen or len(edit) < 2:
                raise BridgeError('invalid_request', 'Invalid, empty or duplicate hair part.')
            seen.add(part)
            for key, value in edit.items():
                if key == 'part':
                    continue
                if key == 'length':
                    if type(value) not in (int, float) or not 0 <= value <= 1:
                        raise BridgeError('invalid_request', 'Hair length must be in [0,1].')
                    continue
                if key == 'asset_id':
                    cat = categories[part]
                    pattern = rf'(?:base:{cat}|mod:{cat}:.+):[0-9]+'
                elif key in ('base_color', 'start_color', 'end_color'):
                    pattern = r'#[0-9A-Fa-f]{6}'
                else:
                    raise BridgeError('invalid_request', f'Unknown hair field: {key}')
                if not isinstance(value, str) or not re.fullmatch(pattern, value):
                    raise BridgeError('invalid_request', f'Invalid {key} for hair_{part}.')
        return self._call('hair_set', timeout=30.0, character_handle=character_handle, revision=revision, edits=edits)

    def shape_set(
        self,
        character_handle: str,
        revision: str,
        edits: list[dict],
        extended: bool = False,
    ) -> dict:
        if not isinstance(character_handle, str) or not character_handle.strip():
            raise BridgeError('invalid_request', 'character_handle is required.')
        if not isinstance(revision, str) or not revision.strip():
            raise BridgeError('invalid_request', 'revision is required.')
        if not isinstance(edits, list) or not edits:
            raise BridgeError('invalid_request', 'edits must be a non-empty list.')
        if len(edits) > 96:
            raise BridgeError('invalid_request', 'edits batch exceeds maximum length (96).')

        low, high = 0., 1.
        if extended:
            state = self.character_state(character_handle)
            if state.get('revision') != revision:
                raise BridgeError('stale_revision', 'Read character_state before editing.')
            shapes = state['shapes']
            if not shapes.get('slider_unlocker'):
                raise BridgeError('unsupported', 'Slider Unlocker unavailable. Check active bridge version.')
            low, high = shapes['extended_min'], shapes['extended_max']
        cleaned = []
        seen = set()
        for i, item in enumerate(edits):
            if not isinstance(item, dict):
                raise BridgeError('invalid_request', f'edits[{i}] must be an object.')
            target = item.get('target')
            if target not in ('face', 'body'):
                raise BridgeError('invalid_request', f"edits[{i}].target must be 'face' or 'body'.")
            index = item.get('index')
            if not isinstance(index, int) or isinstance(index, bool) or index < 0:
                raise BridgeError('invalid_request', f'edits[{i}].index must be a non-negative integer.')
            value = item.get('value')
            if not isinstance(value, (int, float)) or isinstance(value, bool) or not math.isfinite(value):
                raise BridgeError('invalid_request', f'edits[{i}].value must be a finite number.')
            if not (low <= float(value) <= high):
                raise BridgeError('invalid_request', f'edits[{i}].value must be in [{low}, {high}].')
            key = (target, index)
            if key in seen:
                raise BridgeError('invalid_request', f'Duplicate shape target in batch: {target}:{index}')
            seen.add(key)
            cleaned.append({'target': target, 'index': index, 'value': float(value)})

        # Never auto-retry mutating operations on timeout.
        return self._call(
            'shape_set',
            extended=extended,
            timeout=20.0,
            character_handle=character_handle.strip(),
            revision=revision.strip(),
            edits=cleaned,
        )

    def card_save_new(
        self,
        character_handle: str,
        revision: str,
        card_name: str,
        user_approved: bool,
        refresh_photos: bool = True,
        reload_saved: bool = False,
    ) -> dict:
        if not isinstance(character_handle, str) or not character_handle.strip():
            raise BridgeError('invalid_request', 'character_handle is required.')
        if not isinstance(revision, str) or not revision.strip():
            raise BridgeError('invalid_request', 'revision is required.')
        if user_approved is not True:
            raise BridgeError('approval_required', 'card_save_new requires explicit user_approved=True.')
        if not isinstance(card_name, str) or not card_name.strip():
            raise BridgeError('invalid_request', 'card_name is required.')
        clean_name = card_name.strip()
        if '..' in clean_name or '/' in clean_name or '\\' in clean_name or ':' in clean_name:
            raise BridgeError('invalid_request', 'card_name must not contain path separators.')
        if not CARD_NAME_RE.fullmatch(clean_name):
            raise BridgeError('invalid_request', 'card_name must match ^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$.')
        if not isinstance(refresh_photos, bool):
            raise BridgeError('invalid_request', 'refresh_photos must be a boolean.')

        if not isinstance(reload_saved, bool):
            raise BridgeError('invalid_request', 'reload_saved must be a boolean.')
        # Never auto-retry card_save_new on timeout.
        return self._call(
            'card_save_new',
            timeout=45.0,
            character_handle=character_handle.strip(),
            revision=revision.strip(),
            card_name=clean_name,
            user_approved=True,
            refresh_photos=refresh_photos,
            **({'reload_saved': True} if reload_saved else {}),
        )

    def bone_list(
        self,
        character_handle: str | None = None,
        filter: str = '',
        scope: str = 'face',
        modified_only: bool = False,
        offset: int = 0,
        limit: int = 40,
    ) -> dict:
        if scope not in ('face', 'head', 'all'):
            raise BridgeError('invalid_request', "scope must be 'face', 'head', or 'all'.")
        if not isinstance(offset, int) or isinstance(offset, bool) or offset < 0:
            raise BridgeError('invalid_request', 'offset must be a non-negative integer.')
        if not isinstance(limit, int) or isinstance(limit, bool) or not (1 <= limit <= 128):
            raise BridgeError('invalid_request', 'limit must be an integer in [1, 128].')
        args: dict = {
            'filter': str(filter or ''),
            'scope': scope,
            'modified_only': bool(modified_only),
            'offset': offset,
            'limit': limit,
        }
        if character_handle is not None:
            if not isinstance(character_handle, str) or not character_handle.strip():
                raise BridgeError('invalid_request', 'character_handle must be non-empty if provided.')
            args['character_handle'] = character_handle.strip()
        return self._call('bone_list', timeout=15.0, **args)

    def bone_edit(
        self,
        character_handle: str,
        revision: str,
        edits: list[dict],
    ) -> dict:
        if not isinstance(character_handle, str) or not character_handle.strip():
            raise BridgeError('invalid_request', 'character_handle is required.')
        if not isinstance(revision, str) or not revision.strip():
            raise BridgeError('invalid_request', 'revision is required.')
        if not isinstance(edits, list) or not edits or len(edits) > 32:
            raise BridgeError('invalid_request', 'edits must be a non-empty list (max 32).')

        cleaned = []
        seen = set()
        for i, item in enumerate(edits):
            if not isinstance(item, dict):
                raise BridgeError('invalid_request', f'edits[{i}] must be an object.')
            bn = str(item.get('bone_name') or '').strip()
            if not bn or len(bn) > 128:
                raise BridgeError('invalid_request', f'edits[{i}].bone_name is required.')
            if bn in seen:
                raise BridgeError('invalid_request', f'Duplicate bone_name in batch: {bn}')
            seen.add(bn)

            reset = bool(item.get('reset', False))
            entry: dict = {'bone_name': bn, 'reset': reset}
            if not reset:
                has_any = False
                for field, lo, hi in (('scale', 0.2, 3.0), ('position', -0.5, 0.5), ('rotation', -180.0, 180.0)):
                    if item.get(field) is not None:
                        vec = item[field]
                        if not isinstance(vec, list) or len(vec) != 3:
                            raise BridgeError('invalid_request', f'edits[{i}].{field} must be [x, y, z].')
                        out_v = []
                        for c in vec:
                            if not isinstance(c, (int, float)) or isinstance(c, bool) or not math.isfinite(c) or not (lo <= float(c) <= hi):
                                raise BridgeError('invalid_request', f'edits[{i}].{field} component out of [{lo}, {hi}].')
                            out_v.append(float(c))
                        entry[field] = out_v
                        has_any = True
                if item.get('length') is not None:
                    ln = item['length']
                    if not isinstance(ln, (int, float)) or isinstance(ln, bool) or not math.isfinite(ln) or not (0.2 <= float(ln) <= 3.0):
                        raise BridgeError('invalid_request', f'edits[{i}].length must be in [0.2, 3.0].')
                    entry['length'] = float(ln)
                    has_any = True
                if not has_any:
                    raise BridgeError('invalid_request', f'edits[{i}] must set scale/length/position/rotation or reset=True.')
            cleaned.append(entry)

        return self._call(
            'bone_edit',
            timeout=25.0,
            character_handle=character_handle.strip(),
            revision=revision.strip(),
            edits=cleaned,
        )

    def overlay_set(
        self,
        character_handle: str,
        revision: str,
        tex_type: str,
        png_base64: str | None = None,
    ) -> dict:
        if not isinstance(character_handle, str) or not character_handle.strip():
            raise BridgeError('invalid_request', 'character_handle is required.')
        if not isinstance(revision, str) or not revision.strip():
            raise BridgeError('invalid_request', 'revision is required.')
        tt = str(tex_type or '').strip().lower()
        if tt not in ALLOWED_OVERLAY_TYPES:
            raise BridgeError('invalid_request', f'Unsupported tex_type: {tex_type}')

        resolved = self._resolve_active_session()
        if resolved[0] is None:
            raise BridgeError('not_connected', resolved[2])
        session_dir = resolved[0]

        input_id = None
        staged_path: Path | None = None
        if png_base64 is not None:
            if not isinstance(png_base64, str) or not png_base64.strip():
                raise BridgeError('invalid_request', 'png_base64 must be a base64 PNG string or null to clear.')
            try:
                raw = base64.b64decode(png_base64, validate=True)
            except Exception as ex:
                raise BridgeError('invalid_request', f'Invalid base64 png_base64: {ex}')
            if not raw or len(raw) > MAX_PNG_BYTES or not raw.startswith(PNG_MAGIC):
                raise BridgeError('invalid_request', f'Overlay PNG invalid or exceeds {MAX_PNG_BYTES} bytes.')
            try:
                with Pillow.open(BytesIO(raw)) as im:
                    w, h = im.size
                    if w <= 0 or h <= 0 or w > MAX_OVERLAY_DIM or h > MAX_OVERLAY_DIM:
                        raise BridgeError('invalid_request', f'Overlay PNG dimensions {w}x{h} exceed {MAX_OVERLAY_DIM}.')
                    im.verify()
            except BridgeError:
                raise
            except Exception as ex:
                raise BridgeError('invalid_request', f'Invalid PNG image data: {ex}')

            input_id = uuid.uuid4().hex
            inputs_dir = session_dir / 'inputs'
            inputs_dir.mkdir(parents=True, exist_ok=True)
            staged_path = inputs_dir / f'{input_id}.png'
            tmp_path = inputs_dir / f'{input_id}.tmp'
            tmp_path.write_bytes(raw)
            os.replace(tmp_path, staged_path)

        try:
            args = {
                'character_handle': character_handle.strip(),
                'revision': revision.strip(),
                'tex_type': tt,
            }
            if input_id is not None:
                args['input_id'] = input_id
            return self._call('overlay_set', timeout=30.0, **args)
        finally:
            if staged_path is not None and staged_path.exists():
                try:
                    staged_path.unlink()
                except OSError:
                    pass

    def revert_edit(
        self,
        character_handle: str,
        revision: str,
        edit_id: str,
    ) -> dict:
        if not isinstance(character_handle, str) or not character_handle.strip():
            raise BridgeError('invalid_request', 'character_handle is required.')
        if not isinstance(revision, str) or not revision.strip():
            raise BridgeError('invalid_request', 'revision is required.')
        if not isinstance(edit_id, str) or not edit_id.strip():
            raise BridgeError('invalid_request', 'edit_id is required.')
        return self._call(
            'revert_edit',
            timeout=25.0,
            character_handle=character_handle.strip(),
            revision=revision.strip(),
            edit_id=edit_id.strip(),
        )

    def asset_search(
        self,
        category: str = 'all',
        query: str = '',
        source: str = 'all',
        offset: int = 0,
        limit: int = 16,
        character_handle: str | None = None,
    ) -> dict:
        if source not in ('all', 'base', 'mod'):
            raise BridgeError('invalid_request', "source must be 'all', 'base', or 'mod'.")
        if not isinstance(offset, int) or isinstance(offset, bool) or offset < 0:
            raise BridgeError('invalid_request', 'offset must be a non-negative integer.')
        if not isinstance(limit, int) or isinstance(limit, bool) or not (1 <= limit <= 24):
            raise BridgeError('invalid_request', 'limit must be an integer in [1, 24].')
        args: dict = {
            'category': str(category or 'all').strip(),
            'query': str(query or ''),
            'source': source,
            'offset': offset,
            'limit': limit,
        }
        if character_handle is not None:
            args['character_handle'] = character_handle.strip()
        return self._call('asset_search', timeout=25.0, **args)

    def asset_preview(
        self,
        asset_ids: list[str],
        character_handle: str | None = None,
    ) -> tuple[dict, bytes]:
        if not isinstance(asset_ids, list) or not (1 <= len(asset_ids) <= 16):
            raise BridgeError('invalid_request', 'asset_ids must contain 1..16 permanent asset IDs.')
        clean_ids = []
        for aid in asset_ids:
            if not isinstance(aid, str) or not (aid.startswith('base:') or aid.startswith('mod:')):
                raise BridgeError('invalid_request', f'Invalid asset_id (must start with base: or mod:): {aid}')
            clean_ids.append(aid.strip())

        resolved = self._resolve_active_session()
        if resolved[0] is None:
            raise BridgeError('not_connected', resolved[2])
        session_dir = resolved[0]

        args: dict = {'asset_ids': clean_ids}
        if character_handle is not None:
            args['character_handle'] = character_handle.strip()

        data = self._call('asset_preview', timeout=35.0, **args)
        items = data.get('items') or []
        captures_root = (session_dir / 'captures').resolve()

        cols = min(4, max(1, len(items)))
        rows = (len(items) + cols - 1) // cols
        cell_w, cell_h = 160, 166
        sheet = Pillow.new('RGB', (cols * cell_w, rows * cell_h), '#1E2433')
        draw = ImageDraw.Draw(sheet)

        legend = []
        for idx, item in enumerate(items):
            x = (idx % cols) * cell_w
            y = (idx // cols) * cell_h
            thumb_id = item.get('thumb_id')
            if thumb_id and CAPTURE_ID_RE.fullmatch(str(thumb_id)):
                p = (captures_root / f'{thumb_id}.png').resolve()
                if _is_within(p, captures_root) and p.is_file():
                    try:
                        raw = p.read_bytes()
                        if 0 < len(raw) <= MAX_PNG_BYTES and raw.startswith(PNG_MAGIC):
                            with Pillow.open(BytesIO(raw)) as im:
                                im.thumbnail((132, 132))
                                tile = im.convert('RGBA')
                                sheet.paste(tile, (x + (cell_w - tile.width) // 2, y + 4), tile)
                    finally:
                        try:
                            p.unlink()
                        except OSError:
                            pass
            tag = f"#{idx + 1:02d} {item.get('source', '')}:{item.get('original_id', '')}"
            draw.text((x + 10, y + 142), tag[:22], fill='white')
            legend.append({
                'index': idx + 1,
                'asset_id': item.get('asset_id'),
                'name': item.get('name'),
                'category': item.get('category'),
                'source': item.get('source'),
                'source_guid': item.get('source_guid'),
                'original_id': item.get('original_id'),
                'default_parent': item.get('default_parent'),
            })

        buf = BytesIO()
        sheet.save(buf, format='PNG')
        return {'count': len(legend), 'items': legend}, buf.getvalue()

    def accessory_add(
        self,
        character_handle: str,
        revision: str,
        items: list[dict],
        allow_add_slot: bool = False,
    ) -> dict:
        if not isinstance(items, list) or not (1 <= len(items) <= 20):
            raise BridgeError('invalid_request', 'items must contain 1..20 entries.')
        # Never auto-retry slot-adding operations on timeout.
        return self._call(
            'accessory_add',
            timeout=35.0,
            character_handle=character_handle.strip(),
            revision=revision.strip(),
            items=items,
            allow_add_slot=bool(allow_add_slot),
        )

    def accessory_duplicate(
        self,
        character_handle: str,
        revision: str,
        items: list[dict],
        allow_add_slot: bool = False,
    ) -> dict:
        if not isinstance(items, list) or not (1 <= len(items) <= 20):
            raise BridgeError('invalid_request', 'items must contain 1..20 entries.')
        return self._call(
            'accessory_duplicate',
            timeout=35.0,
            character_handle=character_handle.strip(),
            revision=revision.strip(),
            items=items,
            allow_add_slot=bool(allow_add_slot),
        )

    @staticmethod
    def _kitbash_slot(character_handle, revision, slot):
        if not character_handle or not revision or type(slot) is not int or slot < 0:
            raise BridgeError('invalid_request', 'Expected character handle, revision and occupied slot.')

    def accessory_group_create(self, character_handle: str, revision: str,
                               parent_slot: int, children: list[int]) -> dict:
        self._kitbash_slot(character_handle, revision, parent_slot)
        if (not isinstance(children, list) or not 1 <= len(children) <= 19
                or any(type(n) is not int or n < 0 for n in children)
                or parent_slot in children or len(set(children)) != len(children)):
            raise BridgeError('invalid_request', 'Expected 1..19 distinct child slots excluding parent.')
        return self._call('accessory_group_create', character_handle=character_handle, revision=revision,
                          parent_slot=parent_slot, children=children)

    def accessory_group_transform(self, character_handle: str, revision: str, parent_slot: int,
                                  translation=None, rotation=None, scale: float = 1.) -> dict:
        self._kitbash_slot(character_handle, revision, parent_slot)
        translation = [0., 0., 0.] if translation is None else translation
        rotation = [0., 0., 0.] if rotation is None else rotation
        for vector, bound in ((translation, 100), (rotation, 360)):
            if (not isinstance(vector, list) or len(vector) != 3
                    or any(type(n) not in (int, float) or not -bound <= n <= bound for n in vector)):
                raise BridgeError('invalid_request', 'Expected bounded XYZ deltas.')
        if type(scale) not in (int, float) or not .1 <= scale <= 10:
            raise BridgeError('invalid_request', 'Scale must be between 0.1 and 10.')
        if not any(translation + rotation) and scale == 1:
            raise BridgeError('invalid_request', 'Empty group transform.')
        return self._call('accessory_group_transform', character_handle=character_handle, revision=revision,
                          parent_slot=parent_slot, translation=translation, rotation=rotation, scale=scale)

    def hair_accessory_set(self, character_handle: str, revision: str, slot: int,
                           match_color: bool, gloss: bool) -> dict:
        self._kitbash_slot(character_handle, revision, slot)
        if type(match_color) is not bool or type(gloss) is not bool:
            raise BridgeError('invalid_request', 'match_color and gloss must be booleans.')
        return self._call('hair_accessory_set', character_handle=character_handle, revision=revision,
                          slot=slot, match_color=match_color, gloss=gloss)

    def accessory_snap_to_surface(self, character_handle: str, revision: str, slot: int,
                                  target: str = 'hair', yaw: float = 0, offset_cm: float = .1,
                                  max_move_cm: float = 5, align_axis: str = 'keep', apply: bool = False) -> dict:
        from clothes_schema import CATEGORIES
        if not character_handle or not revision or type(slot) is not int or slot < 0 or type(apply) is not bool:
            raise BridgeError('invalid_request', 'Expected handle, revision, slot and boolean apply.')
        if target not in ('hair', 'face', 'hair_front', 'hair_back', 'hair_side', 'hair_ext', *CATEGORIES):
            raise BridgeError('invalid_request', 'Unknown surface target.')
        if align_axis not in ('keep', 'x', '-x', 'y', '-y', 'z', '-z'):
            raise BridgeError('invalid_request', 'Unknown alignment axis.')
        for v, lo, hi in ((yaw, -180, 180), (offset_cm, 0, 3), (max_move_cm, .1, 30)):
            if type(v) not in (int, float) or not lo <= v <= hi:
                raise BridgeError('invalid_request', 'Invalid yaw, offset or travel limit.')
        plan = self._call('accessory_snap_plan', timeout=30, character_handle=character_handle,
                          revision=revision, slot=slot, target=target, yaw=yaw, offset_cm=offset_cm,
                          max_move_cm=max_move_cm, align_axis=align_axis)
        patch = plan.get('patch')
        if (plan.get('revision') != revision or plan.get('character_handle') != character_handle
                or not isinstance(patch, dict) or patch.get('slot') != slot
                or set(patch) != ({'slot', 'pos'} if align_axis == 'keep' else {'slot', 'pos', 'rot'})):
            raise BridgeError('invalid_response', 'Unexpected surface plan; nothing applied.')
        if not apply:
            return dict(plan, applied=False)
        # Never refresh the revision between plan and commit. A concurrent edit must reject this patch.
        result = self.accessory_transform(character_handle, revision, [patch])
        return dict(result, applied=True, snap=plan)

    def accessory_transform(
        self,
        character_handle: str,
        revision: str,
        items: list[dict],
    ) -> dict:
        if not isinstance(items, list) or not (1 <= len(items) <= 20):
            raise BridgeError('invalid_request', 'items must contain 1..20 entries.')
        return self._call(
            'accessory_transform',
            timeout=30.0,
            character_handle=character_handle.strip(),
            revision=revision.strip(),
            items=items,
        )

    def accessory_remove(
        self,
        character_handle: str,
        revision: str,
        slots: list[int],
    ) -> dict:
        if not isinstance(slots, list) or not (1 <= len(slots) <= 20):
            raise BridgeError('invalid_request', 'slots must contain 1..20 slot indices.')
        return self._call(
            'accessory_remove',
            timeout=30.0,
            character_handle=character_handle.strip(),
            revision=revision.strip(),
            slots=slots,
        )

    def _stage_png_base64(self, session_dir: Path, png_base64: str) -> tuple[str, Path]:
        if not isinstance(png_base64, str) or not png_base64.strip():
            raise BridgeError('invalid_request', 'png_base64 must be a non-empty base64 PNG string.')
        try:
            raw = base64.b64decode(png_base64, validate=True)
        except Exception as ex:
            raise BridgeError('invalid_request', f'Invalid base64 png_base64: {ex}')
        if not raw or len(raw) > MAX_PNG_BYTES or not raw.startswith(PNG_MAGIC):
            raise BridgeError('invalid_request', f'PNG invalid or exceeds {MAX_PNG_BYTES} bytes.')
        try:
            with Pillow.open(BytesIO(raw)) as im:
                w, h = im.size
                if w <= 0 or h <= 0 or w > MAX_OVERLAY_DIM or h > MAX_OVERLAY_DIM:
                    raise BridgeError('invalid_request', f'PNG dimensions {w}x{h} exceed {MAX_OVERLAY_DIM}.')
                im.verify()
        except BridgeError:
            raise
        except Exception as ex:
            raise BridgeError('invalid_request', f'Invalid PNG image data: {ex}')

        input_id = uuid.uuid4().hex
        inputs_dir = session_dir / 'inputs'
        inputs_dir.mkdir(parents=True, exist_ok=True)
        staged_path = inputs_dir / f'{input_id}.png'
        tmp_path = inputs_dir / f'{input_id}.tmp'
        tmp_path.write_bytes(raw)
        os.replace(tmp_path, staged_path)
        return input_id, staged_path

    def _read_and_delete_capture(self, session_dir: Path, capture_id: str) -> bytes:
        if not CAPTURE_ID_RE.fullmatch(str(capture_id or '')):
            raise BridgeError('invalid_capture', 'Bridge returned an invalid capture_id.')
        captures_root = (session_dir / 'captures').resolve()
        capture_path = (captures_root / f'{capture_id}.png').resolve()
        if not _is_within(capture_path, captures_root) or not capture_path.is_file():
            raise BridgeError('missing_capture', 'Expected capture file missing or out of bounds.')
        try:
            byte_len = capture_path.stat().st_size
            if byte_len <= 0 or byte_len > MAX_PNG_BYTES:
                raise BridgeError('invalid_capture', f'Capture PNG size out of bounds ({byte_len} bytes).')
            data = capture_path.read_bytes()
            if not data.startswith(PNG_MAGIC):
                raise BridgeError('invalid_capture', 'Capture file is not a valid PNG.')
            return data
        finally:
            try:
                capture_path.unlink()
            except OSError:
                pass

    def clothes_uv_export(
        self,
        clothes_id: str,
        mode: str = 'both',
        uv_size: int = 512,
        character_handle: str | None = None,
    ) -> tuple[dict, list[tuple[str, bytes]]]:
        if mode not in ('base', 'uv_guide', 'both'):
            raise BridgeError('invalid_request', "mode must be 'base', 'uv_guide', or 'both'.")
        if not isinstance(uv_size, int) or isinstance(uv_size, bool) or not (256 <= uv_size <= 1024):
            raise BridgeError('invalid_request', 'uv_size must be in [256, 1024].')

        resolved = self._resolve_active_session()
        if resolved[0] is None:
            raise BridgeError('not_connected', resolved[2])
        session_dir = resolved[0]

        args: dict = {'clothes_id': str(clothes_id or '').strip(), 'mode': mode, 'uv_size': uv_size}
        if character_handle is not None:
            args['character_handle'] = character_handle.strip()

        meta = self._call('clothes_uv_export', timeout=30.0, **args)
        images: list[tuple[str, bytes]] = []
        if meta.get('base_capture_id'):
            images.append(('base_texture', self._read_and_delete_capture(session_dir, meta['base_capture_id'])))
        if meta.get('uv_capture_id'):
            images.append(('uv_guide', self._read_and_delete_capture(session_dir, meta['uv_capture_id'])))
        return meta, images

    def clothes_overlay_set(
        self,
        character_handle: str,
        revision: str,
        clothes_id: str,
        png_base64: str | None = None,
        override_base: bool = False,
    ) -> dict:
        resolved = self._resolve_active_session()
        if resolved[0] is None:
            raise BridgeError('not_connected', resolved[2])
        session_dir = resolved[0]

        input_id = None
        staged: Path | None = None
        if png_base64 is not None:
            input_id, staged = self._stage_png_base64(session_dir, png_base64)
        try:
            args: dict = {
                'character_handle': character_handle.strip(),
                'revision': revision.strip(),
                'clothes_id': str(clothes_id or '').strip(),
                'override_base': bool(override_base),
            }
            if input_id is not None:
                args['input_id'] = input_id
            return self._call('clothes_overlay_set', timeout=30.0, **args)
        finally:
            if staged is not None and staged.exists():
                try:
                    staged.unlink()
                except OSError:
                    pass

    def material_list(
        self,
        object_type: str = 'clothing',
        slot: int | None = None,
        filter: str = '',
        character_handle: str | None = None,
    ) -> dict:
        if object_type not in ('clothing', 'accessory', 'hair', 'character', 'all'):
            raise BridgeError('invalid_request', 'Invalid object_type.')
        args: dict = {'object_type': object_type, 'filter': str(filter or '')}
        if slot is not None:
            args['slot'] = slot
        if character_handle is not None:
            args['character_handle'] = character_handle.strip()
        return self._call('material_list', timeout=20.0, **args)

    def accessory_shader_set(self, character_handle: str, revision: str, slot: int, renderer_name: str,
                             material_name: str, expected_shader: str, shader_name: str) -> dict:
        self._kitbash_slot(character_handle, revision, slot)
        allowed = {'Shader Forge/main_item', 'Shader Forge/main_opaque', 'Shader Forge/main_alpha'}
        if (not renderer_name.strip() or not material_name.strip() or expected_shader == shader_name
                or expected_shader not in allowed or shader_name not in allowed):
            raise BridgeError('invalid_request', 'Select a unique accessory material and distinct supported shaders.')
        return self._call('accessory_shader_set', character_handle=character_handle, revision=revision, slot=slot,
                          renderer_name=renderer_name, material_name=material_name,
                          expected_shader=expected_shader, shader_name=shader_name, timeout=30.0)

    def material_set(
        self,
        character_handle: str,
        revision: str,
        edits: list[dict],
    ) -> dict:
        if not isinstance(edits, list) or not (1 <= len(edits) <= 24):
            raise BridgeError('invalid_request', 'edits must contain 1..24 entries.')

        resolved = self._resolve_active_session()
        if resolved[0] is None:
            raise BridgeError('not_connected', resolved[2])
        session_dir = resolved[0]

        staged_files: list[Path] = []
        cleaned = []
        try:
            for i, item in enumerate(edits):
                if not isinstance(item, dict):
                    raise BridgeError('invalid_request', f'edits[{i}] must be an object.')
                kind = str(item.get('kind') or '').strip().lower()
                if kind == 'shader':
                    raise BridgeError('invalid_request', 'Use accessory_shader_set for isolated shader changes.')
                if kind not in ('color', 'float', 'texture'):
                    raise BridgeError('invalid_request', f"edits[{i}].kind must be 'color', 'float', or 'texture'.")
                entry = {k: v for k, v in item.items() if k != 'png_base64' and v is not None}
                entry['kind'] = kind
                if kind == 'texture' and not entry.get('reset'):
                    b64 = item.get('png_base64')
                    if b64 is None:
                        raise BridgeError('invalid_request', f'edits[{i}].png_base64 is required for kind=texture unless reset=True.')
                    iid, spath = self._stage_png_base64(session_dir, b64)
                    staged_files.append(spath)
                    entry['input_id'] = iid
                cleaned.append(entry)

            return self._call(
                'material_set',
                timeout=30.0,
                character_handle=character_handle.strip(),
                revision=revision.strip(),
                edits=cleaned,
            )
        finally:
            for p in staged_files:
                if p.exists():
                    try:
                        p.unlink()
                    except OSError:
                        pass

    def coordinate_set(
        self,
        character_handle: str,
        revision: str,
        coordinate_type: int,
    ) -> dict:
        if not isinstance(coordinate_type, int) or isinstance(coordinate_type, bool) or not (0 <= coordinate_type <= 6):
            raise BridgeError('invalid_request', 'coordinate_type must be an integer in [0, 6].')
        return self._call(
            'coordinate_set',
            timeout=30.0,
            character_handle=character_handle.strip(),
            revision=revision.strip(),
            coordinate_type=coordinate_type,
        )
