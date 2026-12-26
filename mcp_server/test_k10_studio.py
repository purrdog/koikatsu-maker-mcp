import asyncio
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
import server
from session import BridgeError, PNG_MAGIC, MakerSession


class StudioPreviewTest(unittest.TestCase):
    def setUp(self):
        self.s = MakerSession()

    def _run_ok(self, **kwargs):
        with tempfile.TemporaryDirectory() as tmp:
            sdir = Path(tmp)
            cid = 'a' * 32
            cap_dir = sdir / 'captures'
            cap_dir.mkdir(parents=True, exist_ok=True)
            (cap_dir / f'{cid}.png').write_bytes(PNG_MAGIC + b'stub')
            with patch.object(self.s, '_resolve_active_session', return_value=(sdir, 'b' * 32, 'ok')), \
                 patch.object(self.s, '_call', return_value={'capture_id': cid}) as send:
                meta, png = self.s.render_preview('h', **kwargs)
                self.assertEqual(meta['capture_id'], cid)
                self.assertTrue(png.startswith(PNG_MAGIC))
                return send.call_args

    def test_valid_closeup_views_and_studio(self):
        for view in ('face', 'body', 'eyes', 'hair', 'upper_body', 'skirt', 'accessory:0', 'accessory:24'):
            with self.subTest(view=view):
                call = self._run_ok(view=view, studio=True, pitch=12.5, background='dark_gray',
                                    expression='smile', gaze='camera', light_yaw=-30, light_pitch=25,
                                    light_color='#fff1e0', light_intensity=1.2)
                self.assertEqual(call.args[0], 'render_preview')
                kw = call.kwargs
                self.assertEqual(kw['view'], view)
                self.assertTrue(kw['studio'])
                self.assertEqual(kw['pitch'], 12.5)
                self.assertEqual(kw['background'], 'dark_gray')
                self.assertEqual(kw['expression'], 'smile')
                self.assertEqual(kw['gaze'], 'camera')
                self.assertEqual(kw['light_yaw'], -30.0)
                self.assertEqual(kw['light_pitch'], 25.0)
                self.assertEqual(kw['light_color'], '#FFF1E0')
                self.assertEqual(kw['light_intensity'], 1.2)

    def test_hex_background(self):
        call = self._run_ok(view='eyes', background='#7F8081')
        self.assertEqual(call.kwargs['background'], '#7F8081')

    def test_reject_invalid_options(self):
        bad_cases = [
            dict(view='unknown'),
            dict(view='accessory:-1'),
            dict(view='accessory:abc'),
            dict(view='accessory:01'),
            dict(pitch=50),
            dict(pitch=float('nan')),
            dict(pitch=True),
            dict(studio='yes'),
            dict(background='blue'),
            dict(background='#12345'),
            dict(expression='angry'),
            dict(gaze='left'),
            dict(light_yaw=200),
            dict(light_pitch=-70),
            dict(light_color='white'),
            dict(light_intensity=0.0),
            dict(light_intensity=4.0),
        ]
        with patch.object(self.s, '_call') as send:
            for bad in bad_cases:
                with self.subTest(bad=bad), self.assertRaises(BridgeError):
                    self.s.render_preview('h', **bad)
            send.assert_not_called()

    def test_mcp_render_preview_forwards_studio_params(self):
        with patch.object(server.session, 'render_preview', return_value=({'view': 'eyes', 'studio': True}, PNG_MAGIC + b'x')) as fn:
            res = asyncio.run(server.render_preview(
                character_handle='h', view='eyes', studio=True, pitch=5.0,
                background='neutral_gray', expression='neutral', gaze='front',
                light_yaw=20.0, light_pitch=15.0, light_color='#FFFFFF', light_intensity=1.0,
            ))
            self.assertEqual(len(res), 2)
            fn.assert_called_once()
            self.assertEqual(fn.call_args.kwargs['view'], 'eyes')
            self.assertTrue(fn.call_args.kwargs['studio'])
            self.assertEqual(fn.call_args.kwargs['pitch'], 5.0)
