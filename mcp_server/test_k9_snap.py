import unittest
from unittest.mock import patch
from session import BridgeError, MakerSession


class SnapTest(unittest.TestCase):
    def setUp(self):
        self.s = MakerSession()
        self.plan = dict(character_handle='h', revision='r', patch=dict(slot=2, pos=[1., 2., 3.]))

    def test_default_is_read_only(self):
        with patch.object(self.s, '_call', return_value=self.plan) as send:
            result = self.s.accessory_snap_to_surface('h', 'r', 2)
            self.assertFalse(result['applied'])
            self.assertEqual(send.call_count, 1)
            self.assertEqual(send.call_args.args[0], 'accessory_snap_plan')

    def test_commit_via_normal_transform(self):
        self.plan['patch']['rot'] = [0, 30, 0]
        with patch.object(self.s, '_call', side_effect=[self.plan, dict(revision='new', edit_id='acc_1')]) as send:
            result = self.s.accessory_snap_to_surface('h','r',2,'hair_front',align_axis='-z',apply=True)
            self.assertEqual(result['edit_id'], 'acc_1')
            self.assertEqual(send.call_args.args[0], 'accessory_transform')
            self.assertEqual(send.call_args.kwargs['revision'], 'r')
            self.assertEqual(send.call_args.kwargs['items'], [self.plan['patch']])

    def test_reject_unexpected_plan(self):
        for bad in [dict(self.plan,revision='other'), dict(self.plan,patch=dict(slot=3,pos=[0]*3)),
                    dict(self.plan,patch=dict(slot=2,pos=[0]*3,parent_key='bad'))]:
            with patch.object(self.s, '_call', return_value=bad) as send:
                with self.assertRaises(BridgeError):
                    self.s.accessory_snap_to_surface('h','r',2,apply=True)
                self.assertEqual(send.call_count, 1)

    def test_invalid_requests(self):
        with patch.object(self.s, '_call') as send:
            for kw in [dict(offset_cm=-1),dict(max_move_cm=45),dict(target='unknown'),
                       dict(yaw=float('nan')),dict(align_axis='unknown'),dict(apply='false')]:
                with self.assertRaises(BridgeError):
                    self.s.accessory_snap_to_surface('h','r',2,**kw)
            send.assert_not_called()
