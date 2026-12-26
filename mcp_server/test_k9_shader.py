import asyncio
import unittest
from unittest.mock import patch
import server
from session import MakerSession, BridgeError


class ShaderTest(unittest.TestCase):
    def setUp(self):
        self.s = MakerSession()
        self.args = dict(character_handle='h', revision='r', slot=1, renderer_name='pin',
                         material_name='metal', expected_shader='Shader Forge/main_item',
                         shader_name='Shader Forge/main_opaque')

    def test_single_target(self):
        with patch.object(self.s, '_call') as send:
            self.s.accessory_shader_set(**self.args)
            send.assert_called_once_with('accessory_shader_set', timeout=30., **self.args)

    def test_reject_unknown_or_ambiguous_target(self):
        with patch.object(self.s, '_call') as send:
            for invalid in [dict(slot=-1), dict(slot=True), dict(renderer_name='  '),
                            dict(material_name=''), dict(expected_shader='Shader Forge/main_skin'),
                            dict(shader_name='Shader Forge/main_item'), dict(shader_name='unknown'),
                            dict(revision='')]:
                with self.subTest(invalid=invalid), self.assertRaises(BridgeError):
                    self.s.accessory_shader_set(**{**self.args, **invalid})
            send.assert_not_called()

    def test_mcp_tool_exposed_and_forwards(self):
        names = [t.name for t in asyncio.run(server.mcp.list_tools())]
        self.assertIn('accessory_shader_set', names)
        with patch.object(server.session, 'accessory_shader_set', return_value={'edit_id': 'shader_1'}) as fn:
            res = asyncio.run(server.accessory_shader_set(**self.args))
            self.assertEqual(res, {'edit_id': 'shader_1'})
            fn.assert_called_once_with(
                self.args['character_handle'], self.args['revision'], self.args['slot'],
                self.args['renderer_name'], self.args['material_name'],
                self.args['expected_shader'], self.args['shader_name'],
            )
