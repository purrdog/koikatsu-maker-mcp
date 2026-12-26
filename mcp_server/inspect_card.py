"""Pure-Python Koikatsu PNG card & KKEx binary inspector/comparator (zero extra deps).

Parses:
  - File SHA-256 and byte size
  - Outer card PNG (pngData) validity & dimensions
  - Embedded face PNG (facePngData) validity & dimensions
  - BlockHeader list (Custom, Coordinate, Parameter, Status, KKEx, ...)
  - Custom face/body shapeValue arrays (52 face, 44 body)
  - Parameter fullname/sex
  - KKEx plugin entries with version + deep decoded property summaries (not just key names)

Usage:
  python inspect_card.py <card.png>
  python inspect_card.py --compare <before.png> <after.png>
"""
from __future__ import annotations

import argparse
import hashlib
from io import BytesIO
import json
from pathlib import Path
import struct
import sys

from PIL import Image

PNG_MAGIC = b'\x89PNG\r\n\x1a\n'


class MsgPackReader:
    """Minimal RFC-compliant MessagePack reader for Koikatsu card blocks."""

    def __init__(self, data: bytes):
        self.data = data
        self.pos = 0

    def read_u8(self) -> int:
        v = self.data[self.pos]
        self.pos += 1
        return v

    def read_bytes(self, n: int) -> bytes:
        out = self.data[self.pos:self.pos + n]
        if len(out) != n:
            raise EOFError(f'Unexpected EOF reading {n} bytes at {self.pos}')
        self.pos += n
        return out

    def unpack(self):
        b = self.read_u8()
        if b <= 0x7F:
            return b
        if 0x80 <= b <= 0x8F:
            return self._read_map(b & 0x0F)
        if 0x90 <= b <= 0x9F:
            return self._read_array(b & 0x0F)
        if 0xA0 <= b <= 0xBF:
            return self.read_bytes(b & 0x1F).decode('utf-8', errors='replace')
        if b >= 0xE0:
            return b - 256

        if b == 0xC0:
            return None
        if b == 0xC2:
            return False
        if b == 0xC3:
            return True
        if b == 0xC4:
            return self.read_bytes(self.read_u8())
        if b == 0xC5:
            return self.read_bytes(struct.unpack('>H', self.read_bytes(2))[0])
        if b == 0xC6:
            return self.read_bytes(struct.unpack('>I', self.read_bytes(4))[0])
        if b == 0xC7:
            n = self.read_u8()
            ext_type = struct.unpack('>b', self.read_bytes(1))[0]
            return {'__ext__': ext_type, 'bytes': self.read_bytes(n)}
        if b == 0xC8:
            n = struct.unpack('>H', self.read_bytes(2))[0]
            ext_type = struct.unpack('>b', self.read_bytes(1))[0]
            return {'__ext__': ext_type, 'bytes': self.read_bytes(n)}
        if b == 0xC9:
            n = struct.unpack('>I', self.read_bytes(4))[0]
            ext_type = struct.unpack('>b', self.read_bytes(1))[0]
            return {'__ext__': ext_type, 'bytes': self.read_bytes(n)}
        if b == 0xCA:
            return struct.unpack('>f', self.read_bytes(4))[0]
        if b == 0xCB:
            return struct.unpack('>d', self.read_bytes(8))[0]
        if b == 0xCC:
            return self.read_u8()
        if b == 0xCD:
            return struct.unpack('>H', self.read_bytes(2))[0]
        if b == 0xCE:
            return struct.unpack('>I', self.read_bytes(4))[0]
        if b == 0xCF:
            return struct.unpack('>Q', self.read_bytes(8))[0]
        if b == 0xD0:
            return struct.unpack('>b', self.read_bytes(1))[0]
        if b == 0xD1:
            return struct.unpack('>h', self.read_bytes(2))[0]
        if b == 0xD2:
            return struct.unpack('>i', self.read_bytes(4))[0]
        if b == 0xD3:
            return struct.unpack('>q', self.read_bytes(8))[0]
        if b == 0xD4:
            ext_type = struct.unpack('>b', self.read_bytes(1))[0]
            return {'__ext__': ext_type, 'bytes': self.read_bytes(1)}
        if b == 0xD5:
            ext_type = struct.unpack('>b', self.read_bytes(1))[0]
            return {'__ext__': ext_type, 'bytes': self.read_bytes(2)}
        if b == 0xD6:
            ext_type = struct.unpack('>b', self.read_bytes(1))[0]
            return {'__ext__': ext_type, 'bytes': self.read_bytes(4)}
        if b == 0xD7:
            ext_type = struct.unpack('>b', self.read_bytes(1))[0]
            return {'__ext__': ext_type, 'bytes': self.read_bytes(8)}
        if b == 0xD8:
            ext_type = struct.unpack('>b', self.read_bytes(1))[0]
            return {'__ext__': ext_type, 'bytes': self.read_bytes(16)}
        if b == 0xD9:
            return self.read_bytes(self.read_u8()).decode('utf-8', errors='replace')
        if b == 0xDA:
            return self.read_bytes(struct.unpack('>H', self.read_bytes(2))[0]).decode('utf-8', errors='replace')
        if b == 0xDB:
            return self.read_bytes(struct.unpack('>I', self.read_bytes(4))[0]).decode('utf-8', errors='replace')
        if b == 0xDC:
            return self._read_array(struct.unpack('>H', self.read_bytes(2))[0])
        if b == 0xDD:
            return self._read_array(struct.unpack('>I', self.read_bytes(4))[0])
        if b == 0xDE:
            return self._read_map(struct.unpack('>H', self.read_bytes(2))[0])
        if b == 0xDF:
            return self._read_map(struct.unpack('>I', self.read_bytes(4))[0])
        raise ValueError(f'Unknown MessagePack byte 0x{b:02x} at {self.pos - 1}')

    def _read_array(self, n: int) -> list:
        return [self.unpack() for _ in range(n)]

    def _read_map(self, n: int) -> dict:
        out = {}
        for _ in range(n):
            k = self.unpack()
            v = self.unpack()
            if isinstance(k, bytes):
                k = k.decode('utf-8', errors='replace')
            out[str(k)] = v
        return out


def find_png_end(data: bytes) -> int:
    if not data.startswith(PNG_MAGIC):
        raise ValueError('Not a valid PNG file')
    pos = 8
    while pos + 12 <= len(data):
        length = struct.unpack('>I', data[pos:pos + 4])[0]
        ctype = data[pos + 4:pos + 8]
        pos += 12 + length
        if ctype == b'IEND':
            return pos
    raise ValueError('PNG IEND chunk not found')


def read_csharp_string(data: bytes, pos: int) -> tuple[str, int]:
    length = 0
    shift = 0
    while True:
        b = data[pos]
        pos += 1
        length |= (b & 0x7F) << shift
        if (b & 0x80) == 0:
            break
        shift += 7
    s = data[pos:pos + length].decode('utf-8', errors='replace')
    return s, pos + length


def verify_png_bytes(png_bytes: bytes) -> dict:
    if not png_bytes or not png_bytes.startswith(PNG_MAGIC):
        return {'valid': False, 'bytes': len(png_bytes or b'')}
    try:
        with Image.open(BytesIO(png_bytes)) as im:
            size = list(im.size)
            mode = im.mode
            im.verify()
        return {'valid': True, 'width': size[0], 'height': size[1], 'mode': mode, 'bytes': len(png_bytes)}
    except Exception as ex:
        return {'valid': False, 'error': str(ex), 'bytes': len(png_bytes)}


def _digest_value(val) -> dict:
    """Produce a deterministic, human-readable summary of a KKEx property value."""
    if val is None or isinstance(val, (bool, int)):
        return {'type': type(val).__name__, 'value': val}
    if isinstance(val, float):
        return {'type': 'float', 'value': round(val, 6)}
    if isinstance(val, str):
        return {'type': 'str', 'len': len(val), 'sha256_12': hashlib.sha256(val.encode('utf-8')).hexdigest()[:12],
                'preview': val[:80]}
    if isinstance(val, bytes):
        info = {'type': 'bytes', 'len': len(val), 'sha256_12': hashlib.sha256(val).hexdigest()[:12]}
        if val.startswith(PNG_MAGIC):
            info['png'] = verify_png_bytes(val)
        return info
    if isinstance(val, list):
        h = hashlib.sha256(json.dumps(_canonical(val), sort_keys=True).encode('utf-8')).hexdigest()[:12]
        return {'type': 'list', 'len': len(val), 'sha256_12': h}
    if isinstance(val, dict):
        h = hashlib.sha256(json.dumps(_canonical(val), sort_keys=True).encode('utf-8')).hexdigest()[:12]
        return {'type': 'dict', 'len': len(val), 'keys': sorted(val.keys())[:20], 'sha256_12': h}
    return {'type': type(val).__name__, 'repr': repr(val)[:80]}


def _canonical(v):
    if isinstance(v, bytes):
        return {'__b__': hashlib.sha256(v).hexdigest()[:16], 'n': len(v)}
    if isinstance(v, float):
        return round(v, 5)
    if isinstance(v, list):
        return [_canonical(x) for x in v]
    if isinstance(v, dict):
        return {str(k): _canonical(val) for k, val in sorted(v.items(), key=lambda kv: str(kv[0]))}
    return v


def summarize_kkex(kkex_raw: dict) -> dict:
    summary = {}
    if not isinstance(kkex_raw, dict):
        return summary
    for plugin_id, entry in sorted(kkex_raw.items()):
        version = None
        data_dict = None
        if isinstance(entry, list) and len(entry) >= 2:
            version = entry[0]
            data_dict = entry[1]
        elif isinstance(entry, dict):
            version = entry.get('version')
            data_dict = entry.get('data')

        props = {}
        if isinstance(data_dict, dict):
            for k, v in sorted(data_dict.items()):
                props[k] = _digest_value(v)

        summary[plugin_id] = {
            'version': version,
            'property_count': len(props),
            'properties': props,
        }
    return summary


def inspect_card(path: Path) -> dict:
    raw = path.read_bytes()
    sha256 = hashlib.sha256(raw).hexdigest()
    png_end = find_png_end(raw)
    card_png = verify_png_bytes(raw[:png_end])

    pos = png_end
    load_product_no = struct.unpack('<i', raw[pos:pos + 4])[0]
    pos += 4
    marker, pos = read_csharp_string(raw, pos)
    version, pos = read_csharp_string(raw, pos)
    face_len = struct.unpack('<i', raw[pos:pos + 4])[0]
    pos += 4
    face_bytes = raw[pos:pos + face_len]
    pos += face_len
    face_png = verify_png_bytes(face_bytes)

    hdr_len = struct.unpack('<i', raw[pos:pos + 4])[0]
    pos += 4
    hdr = MsgPackReader(raw[pos:pos + hdr_len]).unpack()
    pos += hdr_len
    data_size = struct.unpack('<q', raw[pos:pos + 8])[0]
    pos += 8
    block_start = pos

    blocks = {}
    block_names = []
    for info in hdr.get('lstInfo', []):
        name = info['name']
        block_names.append(name)
        b_pos = block_start + int(info['pos'])
        b_size = int(info['size'])
        blocks[name] = raw[b_pos:b_pos + b_size]

    face_shapes = []
    body_shapes = []
    head_id = None
    if 'Custom' in blocks:
        cb = blocks['Custom']
        cp = 0
        f_len = struct.unpack('<i', cb[cp:cp + 4])[0]
        cp += 4
        face_obj = MsgPackReader(cb[cp:cp + f_len]).unpack()
        cp += f_len
        b_len = struct.unpack('<i', cb[cp:cp + 4])[0]
        cp += 4
        body_obj = MsgPackReader(cb[cp:cp + b_len]).unpack()
        face_shapes = [float(x) for x in face_obj.get('shapeValueFace', [])]
        body_shapes = [float(x) for x in body_obj.get('shapeValueBody', [])]
        head_id = face_obj.get('headId')

    param_summary = {}
    if 'Parameter' in blocks:
        p_obj = MsgPackReader(blocks['Parameter']).unpack()
        param_summary = {
            'sex': p_obj.get('sex'),
            'lastname': p_obj.get('lastname', ''),
            'firstname': p_obj.get('firstname', ''),
            'nickname': p_obj.get('nickname', ''),
        }

    kkex_summary = {}
    if 'KKEx' in blocks:
        kkex_obj = MsgPackReader(blocks['KKEx']).unpack()
        kkex_summary = summarize_kkex(kkex_obj)

    return {
        'path': str(path),
        'byte_size': len(raw),
        'sha256': sha256,
        'load_product_no': load_product_no,
        'marker': marker,
        'version': version,
        'card_png': card_png,
        'face_png': face_png,
        'blocks': block_names,
        'data_size': data_size,
        'parameter': param_summary,
        'head_id': head_id,
        'face_count': len(face_shapes),
        'body_count': len(body_shapes),
        'face_shapes': face_shapes,
        'body_shapes': body_shapes,
        'kkex_keys': sorted(kkex_summary.keys()),
        'kkex': kkex_summary,
    }


def compare_cards(before_path: Path, after_path: Path) -> dict:
    a = inspect_card(before_path)
    b = inspect_card(after_path)

    face_diffs = []
    for i, (av, bv) in enumerate(zip(a['face_shapes'], b['face_shapes'])):
        if abs(av - bv) > 1e-5:
            face_diffs.append({'index': i, 'before': round(av, 5), 'after': round(bv, 5)})

    body_diffs = []
    for i, (av, bv) in enumerate(zip(a['body_shapes'], b['body_shapes'])):
        if abs(av - bv) > 1e-5:
            body_diffs.append({'index': i, 'before': round(av, 5), 'after': round(bv, 5)})

    keys_a = set(a['kkex_keys'])
    keys_b = set(b['kkex_keys'])
    common_keys = sorted(keys_a & keys_b)
    kkex_prop_diffs = {}
    kkex_identical_keys = []
    for k in common_keys:
        if a['kkex'][k] == b['kkex'][k]:
            kkex_identical_keys.append(k)
        else:
            pa = a['kkex'][k]['properties']
            pb = b['kkex'][k]['properties']
            changed_props = {}
            for pk in sorted(set(pa.keys()) | set(pb.keys())):
                if pa.get(pk) != pb.get(pk):
                    changed_props[pk] = {'before': pa.get(pk), 'after': pb.get(pk)}
            kkex_prop_diffs[k] = {
                'version_before': a['kkex'][k]['version'],
                'version_after': b['kkex'][k]['version'],
                'changed_properties': changed_props,
            }

    return {
        'before_sha256': a['sha256'],
        'after_sha256': b['sha256'],
        'before_card_png': a['card_png'],
        'after_card_png': b['card_png'],
        'before_face_png': a['face_png'],
        'after_face_png': b['face_png'],
        'face_diffs': face_diffs,
        'body_diffs': body_diffs,
        'kkex_only_in_before': sorted(keys_a - keys_b),
        'kkex_only_in_after': sorted(keys_b - keys_a),
        'kkex_identical_keys': kkex_identical_keys,
        'kkex_property_diffs': kkex_prop_diffs,
    }


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--compare', nargs=2, metavar=('BEFORE', 'AFTER'))
    ap.add_argument('card', nargs='?')
    args = ap.parse_args()

    if args.compare:
        out = compare_cards(Path(args.compare[0]), Path(args.compare[1]))
    elif args.card:
        info = inspect_card(Path(args.card))
        info.pop('face_shapes', None)
        info.pop('body_shapes', None)
        out = info
    else:
        ap.error('Provide a card path or --compare BEFORE AFTER')
        return

    print(json.dumps(out, ensure_ascii=False, indent=2))


if __name__ == '__main__':
    main()
