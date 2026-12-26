import unittest
from unittest.mock import patch

from session import MakerSession, BridgeError
from clothes_schema import validate_outfit


class ClothesTest(unittest.TestCase):
    def test_outfit(self):
        batch = [
            {'part': 'top', 'asset_id': 'base:105:2',
             'sub_parts': {'a': 'base:210:0', 'b': 'base:211:15', 'c': 'base:212:1'},
             'channels': {'1': {'color': '#FFFFFF'}, '4': {'color': '#58A2AC'}}},
            {'part': 'bot', 'asset_id': 'mod:106:group:a:0',
             'channels': {'1': {'pattern': 'base:430:1', 'pattern_color': '#aabbcc', 'tile_x': 1.5}}},
        ]
        s = MakerSession()
        with patch.object(s, '_call') as call:
            s.clothes_set('ch', 'rev', batch)
            call.assert_called_once_with('clothes_set', timeout=40.0, character_handle='ch', revision='rev', edits=batch)

    def test_bad_tail_rejected_before_send(self):
        s = MakerSession()
        first = {'part': 'bot', 'asset_id': 'base:106:4'}
        with patch.object(s, '_call') as call:
            for invalid in [first, {'part': 'top'}, {'part': 'top', 'asset_id': 'base:121:0'},
                            {'part': 'top', 'sub_parts': {'a': 'base:210:0', 'b': 'base:201:0'}},
                            {'part': 'top', 'sub_parts': {'b': 'base:212:1'}},
                            {'part': 'socks', 'sub_parts': {'a': 'base:210:0'}},
                            {'part': 'shoes_inner', 'asset_id': '1234'},
                            {'part': 'top', 'channels': {'5': {'color': '#FFFFFF'}}}]:
                with self.subTest(invalid=invalid), self.assertRaises(BridgeError):
                    s.clothes_set('ch', 'rev', [first, invalid])
            call.assert_not_called()

    def test_invalid_channels(self):
        for channel in [{}, {'pattern': 'base:408:4'}, {'color': '#abcd'}, {'tile_x': True},
                        {'tile_y': float('nan')}, {'tile_y': 11}, {'rotation': 1}]:
            with self.subTest(channel=channel), self.assertRaises(ValueError):
                validate_outfit([{'part': 'top', 'channels': {'1': channel}}])

    def test_shoes_share_catalog_not_slots(self):
        validate_outfit([{'part': 'shoes_inner', 'asset_id': 'base:112:0'},
                         {'part': 'shoes_outer', 'asset_id': 'base:112:1'}])
