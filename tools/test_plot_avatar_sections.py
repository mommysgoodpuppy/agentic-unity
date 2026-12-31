import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

import numpy as np

import plot_avatar_sections as ps


def box(size):
    v = np.array([[x, y, z] for x in (-1, 1) for y in (-1, 1) for z in (-1, 1)], float) * size
    t = np.array([[0, 1, 3], [0, 3, 2], [4, 6, 7], [4, 7, 5], [0, 4, 5], [0, 5, 1],
                  [2, 3, 7], [2, 7, 6], [0, 2, 6], [0, 6, 4], [1, 5, 7], [1, 7, 3]])
    return v, t


class SectionTest(unittest.TestCase):
    def test_slice_is_the_outline(self):
        v, t = box(.1)
        for axis in range(3):
            cut = ps.slice_mesh(v, t, axis, .03)
            self.assertAlmostEqual(np.linalg.norm(cut[:, 0] - cut[:, 1], axis=1).sum(), .8)
        self.assertEqual(len(ps.slice_mesh(v, t, 0, .2)), 0)

    def test_slice_through_corners(self):
        v = np.array([[-1, 0, 0], [0, 1, 0], [1, 0, 0], [0, -1, 0]], float)
        cut = ps.slice_mesh(v, np.array([[0, 1, 3], [1, 2, 3]]), 0, 0)
        self.assertAlmostEqual(np.linalg.norm(cut[:, 0] - cut[:, 1], axis=1).sum(), 2)

    def test_slab_clips_lines_and_keeps_points(self):
        part = ps.slab(np.array([[0, 0, 0], [1, 1, 0]], float), 0, .5, .1)
        np.testing.assert_allclose(np.sort(part[0, :, 1]), [.4, .6])
        self.assertEqual(len(ps.slab(np.array([[.5, 0, 0]]), 0, .5, .1)), 1)
        self.assertEqual(len(ps.slab(np.array([[.7, 0, 0]]), 0, .5, .1)), 0)

    def test_crossings(self):
        a = np.array([[[0, 0], [1, 1]]], float)
        self.assertEqual(len(ps.crossings(a, np.array([[[0, 1], [1, 0]]], float))), 1)
        self.assertEqual(len(ps.crossings(a, np.array([[[2, 0], [3, 0]]], float))), 0)

    def test_signed_distance_of_a_closed_box(self):
        v, t = box(1)
        p = np.random.default_rng(1).uniform(-2, 2, (3000, 3))
        q = np.abs(p) - 1
        want = np.linalg.norm(np.maximum(q, 0), axis=1) + np.minimum(q.max(1), 0)
        got, opening = ps.signed_distance(p, v, t)
        np.testing.assert_allclose(got, want, atol=1e-9)
        self.assertFalse(opening.any())
        # Split vertices, as at UV seams, change nothing.
        split, _ = ps.signed_distance(p, v[t].reshape(-1, 3), np.arange(len(t) * 3).reshape(-1, 3))
        np.testing.assert_allclose(split, want, atol=1e-9)

    def test_signed_distance_with_mixed_triangle_sizes(self):
        rng = np.random.default_rng(2)
        v = np.concatenate([rng.uniform(-1, 1, (300, 1, 3)) + rng.uniform(-s, s, (300, 3, 3)) for s in (.01, .1, 2)]).reshape(-1, 3)
        t = np.arange(len(v)).reshape(-1, 3)
        p = rng.uniform(-2, 2, (200, 3))
        a, b, c = (v[t[:, i]][None] for i in range(3))
        w = ps.closest_on_triangles(p[:, None], a, b, c)
        want = np.linalg.norm(p[:, None] - (w[..., :1] * a + w[..., 1:2] * b + w[..., 2:] * c), axis=2).min(1)
        np.testing.assert_allclose(np.abs(ps.signed_distance(p, v, t)[0]), want, atol=1e-6)

    def test_above_an_opening_is_not_inside(self):
        v, t = box(1)
        top = (v[t][:, :, 1] > 0).all(1)
        got, opening = ps.signed_distance(np.array([[0, 3, 0], [.9, 0, 0]], float), v, t[~top])
        self.assertEqual(opening.tolist(), [True, False])
        self.assertAlmostEqual(got[1], -.1)

    def test_command(self):
        def xyz(points):
            return [dict(zip('xyz', map(float, p))) for p in points]
        colour = {'r': 1, 'g': 1, 'b': 1, 'a': 1}
        v, t = box(.1)
        meshes = [{'label': n, 'vertices': xyz(v * s), 'triangles': t.ravel().tolist(), 'color': colour} for n, s in (('Body', 1), ('Coat', 1.2))]
        with tempfile.TemporaryDirectory() as tmp:
            tmp = Path(tmp)
            (tmp / 's.json').write_text(json.dumps({'headOrigin': {'x': 0, 'y': 1, 'z': 0}, 'meshes': meshes, 'sections': [{'axis': 0, 'offset': 0, 'layers': []}]}))
            (tmp / 'h.json').write_text(json.dumps({'label': 'Hair', 'lines': [[[0, 1.3, 0], [0, 1.09, 0]], [[0, 1.11, 0]]]}))
            def run(*args):
                return subprocess.run([sys.executable, ps.__file__, tmp / 's.json', tmp / 'o.png', *args], capture_output=True, text=True)
            done = run('--slices', 'X=0,Y=0.05', '--points', tmp / 'h.json', '--depth', 'Hair:Coat', '--depth', 'Body:Coat')
            self.assertEqual(done.returncode, 0, done.stderr)
            report = json.loads((tmp / 'o.crossings.json').read_text())
            self.assertEqual([s['section'] for s in report['sections']], ['X=0.000', 'Y=0.050'])
            self.assertEqual(report['sections'][0]['intersections'], {'Body/Coat': 0})
            self.assertEqual((report['depths'][0]['inside'], report['depths'][0]['deepest_mm']), (2, 30.0))
            self.assertEqual((report['depths'][1]['inside'], report['depths'][1]['deepest_mm']), (8, 20.0))
            self.assertIsInstance(json.loads(run().stdout), list)
            self.assertNotEqual(run('--pair', 'Body:Cota').returncode, 0)


if __name__ == '__main__':
    unittest.main()
