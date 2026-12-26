import unittest
from unittest.mock import patch
from session import MakerSession, BridgeError


class CheckpointTests(unittest.TestCase):
    def setUp(self):
        self.s = MakerSession()
        self.state = dict(character_handle='h', revision='r', shapes=dict(slider_unlocker=True, extended_min=-.75, extended_max=1.2))

    def test_head_category_and_history(self):
        with patch.object(self.s, '_call') as call:
            for invalid in ('base:122:1', 'mod:101:hair:3', '100016996', 'mod:100::1'):
                with self.assertRaises(BridgeError):
                    self.s.head_set('h', 'r', invalid)
            call.assert_not_called()
            self.s.head_set('h', 'r', 'mod:100:example:1')
            self.assertEqual(call.call_args.kwargs['asset_id'], 'mod:100:example:1')
        with patch.object(self.s, 'maker_status', return_value=self.state), patch.object(self.s, 'character_state', return_value=self.state):
            self.s.checkpoint('h', 'r', 'start', False)
            self.s._observe('head_set', {'revision': 'r'}, {'edit_id': 'head1', 'revision': 'r2'})
            self.assertEqual(self.s._history, ['head1'])
            self.s._observe('card_save_new', {'revision': 'r2'}, {'character_handle': 'new', 'revision': 'r3'})
            self.assertFalse(self.s._marks)

    def test_reload_only_on_request(self):
        with patch.object(self.s, '_call') as call:
            with self.assertRaises(BridgeError):
                self.s.card_save_new('h', 'r', 'test', True, reload_saved='yes')
            call.assert_not_called()
            self.s.card_save_new('h', 'r', 'test', True)
            self.assertNotIn('reload_saved', call.call_args.kwargs)
            self.s.card_save_new('h', 'r', 'test', True, reload_saved=True)
            self.assertIs(call.call_args.kwargs['reload_saved'], True)

    def test_slider_opt_in(self):
        edit = [{'target': 'face', 'index': 34, 'value': 1.1}]
        with patch.object(self.s, 'character_state', return_value=self.state), patch.object(self.s, '_call') as call:
            with self.assertRaises(BridgeError):
                self.s.shape_set('h', 'r', edit)
            self.s.shape_set('h', 'r', edit, extended=True)
            self.assertTrue(call.call_args.kwargs['extended'])
            for invalid in (-.8, 1.3, float('nan')):
                with self.assertRaises(BridgeError):
                    self.s.shape_set('h', 'r', [dict(edit[0], value=invalid)], extended=True)
            self.state['shapes']['slider_unlocker'] = False
            with self.assertRaises(BridgeError):
                self.s.shape_set('h', 'r', edit, extended=True)
            self.assertEqual(call.call_count, 1)

    def test_external_revision_invalidates_checkpoint(self):
        with patch.object(self.s, 'maker_status', return_value=self.state), patch.object(self.s, 'character_state', return_value=self.state):
            self.s.checkpoint('h', 'r', 'initial', False)
            self.s._observe('character_state', {}, dict(self.state, revision='external'))
            self.assertFalse(self.s._marks)
            with self.assertRaises(BridgeError):
                self.s.checkpoint('h', 'r', 'initial', True)

    def test_partial_failure_invalidates_all_marks(self):
        with patch.object(self.s, 'maker_status', return_value=self.state), patch.object(self.s, 'character_state', return_value=self.state):
            self.s.checkpoint('h', 'r', 'initial', False)
            self.s._observe('shape_set', {'revision':'r'}, {'edit_id':'shape1', 'revision':'r2'})
            self.state = dict(self.state, revision='r2')
            with patch.object(self.s, 'character_state', return_value=self.state), patch.object(self.s, 'revert_edit', side_effect=TimeoutError()):
                with self.assertRaises(BridgeError) as exc:
                    self.s.checkpoint('h','r2','initial',True)
                self.assertEqual(exc.exception.code, 'checkpoint_incomplete')
                self.assertFalse(self.s._marks)
