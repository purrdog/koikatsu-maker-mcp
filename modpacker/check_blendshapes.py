"""Integration test: python check_blendshapes.py <ModPacker.exe> <bo_head_00.unity3d>. Requires UnityPy."""
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import zipfile

import UnityPy


def check(exe, template, folder):
    def run(*args, invalid=False):
        result = subprocess.run([exe, *args], cwd=folder, capture_output=True)
        if invalid:
            assert result.returncode and b'InvalidDataException' in result.stderr, result.stderr
        elif result.returncode:
            raise RuntimeError(result.stderr.decode(errors='replace'))

    spec = dict(TemplatePath=str(template), Mode='reshape', MeshJson='input.json', Guid='koikatsu.test.shapes',
                ModName='Offline shape test', BundleRelPath='chara/test.unity3d', CsvRelPath='test.csv',
                CsvContent='', OutputZipmod='test.zipmod')
    source = UnityPy.load(str(template))
    for name in ('cf_O_face', 'cf_O_noseline'):
        obj = next(o for o in source.objects if o.type.name == 'Mesh' and o.read().m_Name == name)
        spec['TargetMesh'] = str(obj.path_id)
        (folder / 'spec.json').write_text(json.dumps(spec))
        run('extract', template, 'input.json', spec['TargetMesh'])
        run('pack', 'spec.json')
        with zipfile.ZipFile(folder / 'test.zipmod') as archive:
            packed = UnityPy.load(archive.read('abdata/chara/test.unity3d'))
        output = next(o for o in packed.objects if o.path_id == obj.path_id)
        shapes = obj.read_typetree()['m_Shapes']
        assert shapes['channels'] and shapes == output.read_typetree()['m_Shapes'], name
        print(name, len(shapes['channels']), 'channels OK')

    mesh = json.loads((folder / 'input.json').read_text())
    frames = [dict(weight=w, indices=[0, 4], positions=[w * .001, 0, 0, 0, 0, 0],
                   normals=[0, 0, 0, 0, .01, 0], tangents=[0, 0, .01, 0, 0, 0]) for w in (50, 100)]
    mesh['blendshapes'].append(dict(name='test_01', frames=frames))
    (folder / 'input.json').write_text(json.dumps(mesh))
    run('pack', 'spec.json')
    run('extract', 'test.zipmod', 'out.json', spec['TargetMesh'])
    assert json.loads((folder / 'out.json').read_text())['blendshapes'] == mesh['blendshapes']
    with zipfile.ZipFile(folder / 'test.zipmod') as archive:
        packed = UnityPy.load(archive.read('abdata/chara/test.unity3d'))
    renderers = [o.read() for o in packed.objects if o.type.name == 'SkinnedMeshRenderer']
    weights = [r.m_BlendShapeWeights for r in renderers if r.m_Mesh.path_id == obj.path_id]
    assert weights and all(len(v) == len(mesh['blendshapes']) and v[-1] == 0 for v in weights)
    for key, invalid in [('indices', [0, 99999]), ('weight', 150), ('positions', [0])]:
        original = frames[0][key]
        frames[0][key] = invalid
        (folder / 'input.json').write_text(json.dumps(mesh))
        run('pack', 'spec.json', invalid=True)
        frames[0][key] = original
    print('Multi-frame, renderer defaults and invalid input OK')


if __name__ == '__main__':
    with tempfile.TemporaryDirectory() as tmp:
        check(Path(sys.argv[1]).resolve(), Path(sys.argv[2]).resolve(), Path(tmp))
