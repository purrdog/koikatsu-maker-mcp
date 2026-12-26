import unittest
from unittest.mock import patch
from face_schema import LABELS, resolve_shapes, validate_details
from session import BridgeError, MakerSession


class FaceTest(unittest.TestCase):
    def test_label_based_indices(self):
        self.assertEqual(len(set(LABELS.values())), 52)
        names = ['目横位置', '目の横幅', '目上下', '目の縦幅']
        edits = resolve_shapes(names, {'eye_width': .5, 'eye_height': .6})
        self.assertEqual([x['index'] for x in edits], [1, 3])
        for bad in ([], names + ['目の横幅']):
            with self.assertRaises(ValueError):
                resolve_shapes(bad, {'eye_width': .4})

    def test_stale_read(self):
        s = MakerSession()
        with patch.object(s, 'character_state', return_value={'revision': 'new'}), patch.object(s, '_call') as call:
            with self.assertRaises(BridgeError):
                s.face_shape_set('h', 'old', {'eye_y': .5})
            call.assert_not_called()

    def test_invalid_mix_never_sent(self):
        s = MakerSession()
        with patch.object(s, '_call') as call:
            for invalid in [{'lip': 'base:402:7'}, {'pupil_width': 2}, {'iris_left_color': '#zz1234'},
                            {'wrong': .7}, {'skin_gloss': True}, {'eyebrow': 123}]:
                with self.subTest(invalid=invalid), self.assertRaises(BridgeError):
                    s.face_detail_set('h', 'r', dict(invalid, cheek='base:402:0'))
            call.assert_not_called()

    def test_valid_mix(self):
        validate_details({'iris_left': 'mod:408:example:42', 'eyebrow': 'base:406:2',
                          'eyeline_color': '#ABCDEF', 'lip_color': '#FFaabb50', 'pupil_x': .45})
