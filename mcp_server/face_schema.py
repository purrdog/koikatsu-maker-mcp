"""Names verified against Koikatsu ChaFileDefine.cf_headshapename. Never infer numeric indices."""
import math
import re

LABELS = {
    'face_width': '顔全体横幅',
    'upper_face_depth': '顔上部前後',
    'upper_face_height': '顔上部上下',
    'upper_face_size': '顔上部サイズ',
    'lower_face_depth': '顔下部前後',
    'lower_face_width': '顔下部横幅',
    'jaw_lower_height': '顎下部上下',
    'jaw_lower_depth': '顎下部奥行',
    'jaw_height': '顎上下',
    'jaw_width': '顎幅',
    'jaw_depth': '顎前後',
    'chin_height': '顎先上下',
    'chin_depth': '顎先前後',
    'chin_width': '顎先幅',
    'cheekbone_width': '頬骨幅',
    'cheekbone_depth': '頬骨前後',
    'cheek_width': '頬幅',
    'cheek_depth': '頬前後',
    'cheek_height': '頬上下',
    'brow_y': '眉毛上下',
    'brow_x': '眉毛横位置',
    'brow_angle': '眉毛角度Z軸',
    'brow_inner': '眉毛内側形状',
    'brow_outer': '眉毛外側形状',
    'upper_lid_1': '上まぶた形状１',
    'upper_lid_2': '上まぶた形状２',
    'upper_lid_3': '上まぶた形状３',
    'lower_lid_1': '下まぶた形状１',
    'lower_lid_2': '下まぶた形状２',
    'lower_lid_3': '下まぶた形状３',
    'eye_y': '目上下',
    'eye_x': '目横位置',
    'eye_depth': '目前後',
    'eye_angle': '目の角度',
    'eye_height': '目の縦幅',
    'eye_width': '目の横幅',
    'inner_corner_x': '目頭左右位置',
    'outer_corner_y': '目尻上下位置',
    'nose_tip_height': '鼻先高さ',
    'nose_y': '鼻上下',
    'nose_bridge_height': '鼻筋高さ',
    'mouth_y': '口上下',
    'mouth_width': '口横幅',
    'mouth_depth': '口前後',
    'upper_lip_shape': '口形状上',
    'lower_lip_shape': '口形状下',
    'mouth_corner': '口形状口角',
    'ear_size': '耳サイズ',
    'ear_angle_y': '耳角度Y軸',
    'ear_angle_z': '耳角度Z軸',
    'ear_upper': '耳上部形状',
    'ear_lower': '耳下部形状',
}

ASSETS = {
    'eyebrow': 406,
    'eyeline_up': 412,
    'eyeline_down': 413,
    'highlight_up': 410,
    'highlight_down': 411,
    'eyeshadow': 401,
    'cheek': 402,
    'lip': 403,
    'iris_left': 408,
    'iris_right': 408,
}
COLORS = set('eyebrow_color eyeline_color highlight_up_color highlight_down_color eyeshadow_color cheek_color lip_color skin_color skin_shadow iris_left_color iris_left_sub_color iris_right_color iris_right_sub_color'.split())
SCALARS = set('highlight_up_y highlight_down_y pupil_width pupil_height pupil_x pupil_y skin_gloss'.split())


def resolve_shapes(names, values):
    if not values:
        raise ValueError('No face sliders supplied.')
    result = []
    for key, value in values.items():
        label = LABELS.get(key)
        if not label or names.count(label) != 1:
            raise ValueError(f'Unknown or ambiguous face slider: {key}')
        result.append({'target': 'face', 'index': names.index(label), 'value': value})
    return result


def validate_details(edits):
    if not edits:
        raise ValueError('No face details supplied.')
    for key, val in edits.items():
        if key in ASSETS:
            cat = ASSETS[key]
            valid = isinstance(val, str) and re.fullmatch(rf'(?:base:{cat}|mod:{cat}:.+):[0-9]+', val)
        elif key in COLORS:
            valid = isinstance(val, str) and re.fullmatch(r'#[a-fA-F0-9]{6}(?:[a-fA-F0-9]{2})?', val)
        elif key in SCALARS:
            valid = type(val) in (int, float) and math.isfinite(val) and 0 <= val <= 1
        else:
            valid = False
        if not valid:
            raise ValueError(f'Invalid face detail: {key}')
