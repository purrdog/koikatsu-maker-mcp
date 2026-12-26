import unittest
from unittest.mock import patch
from session import BridgeError, MakerSession


class HairTest(unittest.TestCase):
    def setUp(self):
        self.session = MakerSession()

    def test_valid_batch(self):
        edits = [
            {'part': 'back', 'asset_id': 'base:101:5', 'base_color': '#FFeecc', 'end_color': '#ff8090'},
            {'part': 'front', 'asset_id': 'mod:102:example:pack:4'},
            {'part': 'side', 'start_color': '#FFFFFF', 'length': 0.75},
            {'part': 'ext', 'asset_id': 'base:104:0'},
        ]
        with patch.object(self.session, '_call', return_value={'edit_id': 'ok'}) as call:
            self.assertEqual(self.session.hair_set('h', 'r', edits)['edit_id'], 'ok')
            call.assert_called_once_with('hair_set', timeout=30.0, character_handle='h', revision='r', edits=edits)

    def test_invalid_batch_never_sent(self):
        valid = {'part': 'back', 'asset_id': 'base:101:5'}
        with patch.object(self.session, '_call') as call:
            for edits in ([], [valid, valid], [{'part': 'back', 'length': 1.2}], [{'part': 'front', 'length': True}], [{'part': 'front'}], [{'part': 'back', 'asset_id': 'base:121:7'}],
                          [{'part': 'side', 'asset_id': 'mod:101:abc:2'}], [valid, {'part': 'front', 'base_color': '#ghijkl'}],
                          [{'part': 'ext', 'id': 1}], [{'part': 'ext', 'asset_id': '125'}]):
                with self.subTest(edits=edits), self.assertRaises(BridgeError):
                    self.session.hair_set('h', 'r', edits)
            call.assert_not_called()
