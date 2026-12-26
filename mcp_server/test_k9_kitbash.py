import unittest
from unittest.mock import patch
from session import BridgeError, MakerSession


class KitbashTest(unittest.TestCase):
    def setUp(self):
        self.s = MakerSession()

    def test_group_create_guards(self):
        with patch.object(self.s, '_call') as send:
            for slots in ([], [0], [1, 1], [True], [-1], list(range(1, 21))):
                with self.subTest(slots=slots), self.assertRaises(BridgeError):
                    self.s.accessory_group_create('h', 'r', 0, slots)
            send.assert_not_called()
            self.s.accessory_group_create('h', 'r', 0, [1, 20])
            send.assert_called_once_with('accessory_group_create', character_handle='h', revision='r',
                                         parent_slot=0, children=[1, 20])

    def test_transform_guards(self):
        with patch.object(self.s, '_call') as send:
            for args in ({}, {'scale': 0}, {'scale': float('nan')}, {'rotation': [1, 0]},
                         {'translation': [101, 0, 0]}, {'rotation': [0, 361, 0]}):
                with self.subTest(args=args), self.assertRaises(BridgeError):
                    self.s.accessory_group_transform('h', 'r', 0, **args)
            send.assert_not_called()
            self.s.accessory_group_transform('h', 'r', 0, rotation=[0, 0, 45], scale=1.5)
            send.assert_called_once_with('accessory_group_transform', character_handle='h', revision='r',
                                         parent_slot=0, translation=[0, 0, 0], rotation=[0, 0, 45], scale=1.5)

    def test_hair_flags(self):
        with patch.object(self.s, '_call') as send:
            with self.assertRaises(BridgeError):
                self.s.hair_accessory_set('h', 'r', 1, 'false', True)
            self.s.hair_accessory_set('h', 'r', 1, False, True)
            send.assert_called_once_with('hair_accessory_set', character_handle='h', revision='r',
                                         slot=1, match_color=False, gloss=True)
