#!/usr/bin/env python3
"""Plot AvatarAgentCrossSection exports, marking where meshes cross. Coordinates are from its anchor bone.

    uv run tools/plot_avatar_sections.py SNAPSHOT.json OUTPUT.png [--pair Hat:Hair ...]
        [--slices X=0,X=0.04,Y=-0.1] [--radius 0.15] [--points hair.json ...] [--depth Hair:Coat ...]

The snapshot holds the whole meshes, so new --slices need no new export. Also writes OUTPUT.crossings.json with the
crossing counts and depths. Without --pair, every pair of meshes is checked, which is slow on dense meshes. A crossing
is a place one surface goes through another in that slice: clipping, unless the two are meant to intersect.

--points adds things Unity has no mesh for, such as strand hair drawn by a shader. The file is
{"label": "Hair", "space": "avatar", "lines": [[[x,y,z], [x,y,z], ...], ...]} in metres on the avatar's axes, measured
from the avatar root ("avatar", the default) or from the snapshot's anchor bone ("anchor"). A line of one point is a dot.

--depth A:B measures how far A's points (or vertices) lie from B's surface, and how many are inside it.
"""
import argparse
import itertools
import json
import math
from pathlib import Path
import numpy as np
import matplotlib
matplotlib.use('Agg')
import matplotlib.pyplot as plt
from matplotlib.collections import LineCollection
from scipy.spatial import cKDTree

PALETTE = ['#33d9ff', '#ff40a6', '#ffcc33', '#73f273', '#ff731a', '#b38cff', '#ffffff', '#99bf4d']
PLANE = [(2, 1), (0, 2), (0, 1)]  # which coordinates a slice across X, Y or Z shows


def vectors(items):
    return np.array([[p['x'], p['y'], p['z']] for p in items], dtype=float).reshape(-1, 3)


def slice_mesh(vertices, triangles, axis, offset):
    """The segments (n, 2, 2) where a plane cuts the triangles."""
    corners = vertices[triangles]
    # A corner exactly on the plane counts as above it, so a triangle is cut in two edges or none.
    side = corners[:, :, axis] - offset
    above = side >= 0
    cut = above.any(1) & ~above.all(1)
    corners, side, above = corners[cut], side[cut], above[cut]
    if not len(corners):
        return np.empty((0, 2, 2))
    ends, hit = [], []
    for i, j in ((0, 1), (1, 2), (2, 0)):
        crosses = above[:, i] != above[:, j]
        span = np.where(crosses, side[:, i] - side[:, j], 1)
        ends.append(corners[:, i] + (side[:, i] / span)[:, None] * (corners[:, j] - corners[:, i]))
        hit.append(crosses)
    ends, hit = np.stack(ends, 1), np.stack(hit, 1)
    segments = ends[hit].reshape(-1, 2, 3)[:, :, PLANE[axis]]
    return segments[np.linalg.norm(segments[:, 0] - segments[:, 1], axis=1) > 1e-7]


def slab(line, axis, offset, half):
    """The parts of a 3D line within half of the plane, as segments (n, 2, 2); a single point gives a zero-length one."""
    if len(line) == 1:
        line = np.repeat(line, 2, 0)
    a, b = line[:-1], line[1:]
    sa, sb = a[:, axis] - offset, b[:, axis] - offset
    d = sb - sa
    flat = np.abs(d) < 1e-12
    safe = np.where(flat, 1, d)
    t0, t1 = (-half - sa) / safe, (half - sa) / safe
    lo = np.where(flat, 0, np.clip(np.minimum(t0, t1), 0, 1))
    hi = np.where(flat, 1, np.clip(np.maximum(t0, t1), 0, 1))
    keep = np.where(flat, np.abs(sa) <= half, lo < hi)
    parts = np.stack([a + lo[:, None] * (b - a), a + hi[:, None] * (b - a)], 1)[keep]
    return parts[:, :, PLANE[axis]]


def crossings(a, b):
    found = []
    def cross(x, y):
        return x[..., 0] * y[..., 1] - x[..., 1] * y[..., 0]
    for edge in a:
        p, r = edge[0], edge[1] - edge[0]
        q, s = b[:, 0], b[:, 1] - b[:, 0]
        den = cross(r, s)
        valid = np.abs(den) > 1e-12
        t = np.divide(cross(q - p, s), den, out=np.zeros_like(den), where=valid)
        u = np.divide(cross(q - p, r), den, out=np.zeros_like(den), where=valid)
        for value in t[valid & (t >= 0) & (t <= 1) & (u >= 0) & (u <= 1)]:
            hit = p + value * r
            if not any(np.linalg.norm(hit - other) < 0.0001 for other in found):
                found.append(hit)
    return np.array(found).reshape(-1, 2)


def closest_on_triangles(p, a, b, c):
    """Barycentric weights of the closest point on each triangle (Ericson, Real-Time Collision Detection 5.1.5)."""
    def dot(x, y):
        return (x * y).sum(-1)
    def ratio(x, y):
        return x / np.where(np.abs(y) < 1e-30, 1, y)
    ab, ac, ap, bp, cp = b - a, c - a, p - a, p - b, p - c
    d1, d2, d3, d4, d5, d6 = dot(ab, ap), dot(ac, ap), dot(ab, bp), dot(ac, bp), dot(ab, cp), dot(ac, cp)
    va, vb, vc = d3 * d6 - d5 * d4, d5 * d2 - d1 * d6, d1 * d4 - d3 * d2
    zero, one = np.zeros_like(d1), np.ones_like(d1)
    tab, tac, tbc = ratio(d1, d1 - d3), ratio(d2, d2 - d6), ratio(d4 - d3, (d4 - d3) + (d5 - d6))
    total = va + vb + vc
    cases = [
        ((d1 <= 0) & (d2 <= 0), (one, zero, zero)),
        ((d3 >= 0) & (d4 <= d3), (zero, one, zero)),
        ((d6 >= 0) & (d5 <= d6), (zero, zero, one)),
        ((vc <= 0) & (d1 >= 0) & (d3 <= 0), (1 - tab, tab, zero)),
        ((vb <= 0) & (d2 >= 0) & (d6 <= 0), (1 - tac, zero, tac)),
        ((va <= 0) & (d4 - d3 >= 0) & (d5 - d6 >= 0), (zero, 1 - tbc, tbc)),
    ]
    inside = (ratio(va, total), ratio(vb, total), ratio(vc, total))
    return np.stack([np.select([k for k, _ in cases], [w[i] for _, w in cases], inside[i]) for i in range(3)], -1)


def signed_distance(points, vertices, triangles):
    """Distance to the surface, negative behind it, and whether the nearest place is an open edge of the mesh.

    There, as beside a neck opening, inside and outside mean nothing, so the sign is not to be used."""
    _, weld = np.unique(np.round(vertices, 6), axis=0, return_inverse=True)  # UV seams split vertices
    weld = weld.reshape(-1)
    v = np.zeros((weld.max() + 1, 3))
    v[weld] = vertices
    t = weld[triangles]
    face = np.cross(v[t[:, 1]] - v[t[:, 0]], v[t[:, 2]] - v[t[:, 0]])
    keep = np.linalg.norm(face, axis=1) > 1e-14
    t, face = t[keep], face[keep]
    unit = face / np.linalg.norm(face, axis=1)[:, None]
    # Angle-weighted vertex normals and summed edge normals give the right sign beside sharp edges too.
    corner = np.zeros_like(v)
    for i in range(3):
        x, y = v[t[:, (i + 1) % 3]] - v[t[:, i]], v[t[:, (i + 2) % 3]] - v[t[:, i]]
        angle = np.arctan2(np.linalg.norm(np.cross(x, y), axis=1), (x * y).sum(1))
        np.add.at(corner, t[:, i], unit * angle[:, None])
    edges = np.sort(np.stack([t[:, [1, 2]], t[:, [2, 0]], t[:, [0, 1]]], 1), 2)  # edge i is opposite corner i
    _, index, count = np.unique(edges.reshape(-1, 2), axis=0, return_inverse=True, return_counts=True)
    index = index.reshape(-1, 3)
    edge = np.zeros((len(count), 3))
    for i in range(3):
        np.add.at(edge, index[:, i], unit)
    open_edge = count == 1
    open_corner = np.zeros(len(v), bool)
    open_corner[edges[open_edge[index]].reshape(-1)] = True

    centre = v[t].mean(1)
    reach = np.linalg.norm(v[t] - centre[:, None], axis=2).max(1)
    order = np.argsort(reach)
    # Search triangles by size, so that a few large ones do not widen the search among the small ones.
    groups = [g for g in np.array_split(order, 8) if len(g)]
    best = np.full(len(points), np.inf)
    near = np.zeros(len(points), int)
    weight = np.zeros((len(points), 3))
    for group in groups:
        tree = cKDTree(centre[group])
        todo, k = np.arange(len(points)), min(8, len(group))
        while len(todo):
            distance, found = tree.query(points[todo], k=k)
            distance, found = distance.reshape(len(todo), -1), found.reshape(len(todo), -1)
            for start in range(0, len(todo), 4000):
                part = todo[start:start + 4000]
                tri = group[found[start:start + 4000]]
                a, b, c = (v[t[tri, i]] for i in range(3))
                w = closest_on_triangles(points[part][:, None], a, b, c)
                d = np.linalg.norm(points[part][:, None] - (w[..., :1] * a + w[..., 1:2] * b + w[..., 2:] * c), axis=2)
                j, row = d.argmin(1), np.arange(len(part))
                better = d[row, j] < best[part]
                best[part[better]] = d[row, j][better]
                near[part[better]] = tri[row, j][better]
                weight[part[better]] = w[row, j][better]
            if k == len(group):
                break
            # Nothing further away than this can still be nearer than what was found.
            todo = todo[distance[:, -1] - reach[group].max() < best[todo]]
            k = min(k * 4, len(group))

    on = weight > 1e-6
    row = np.arange(len(points))
    normal = unit[near].copy()
    opening = np.zeros(len(points), bool)
    at_corner, at_edge = on.sum(1) == 1, on.sum(1) == 2
    which = t[near, weight.argmax(1)]
    normal[at_corner], opening[at_corner] = corner[which][at_corner], open_corner[which][at_corner]
    which = index[near, weight.argmin(1)]
    normal[at_edge], opening[at_edge] = edge[which][at_edge], open_edge[which][at_edge]
    foot = (v[t[near]] * weight[..., None]).sum(1)
    behind = ((points - foot) * normal).sum(1) < 0
    return np.where(behind, -best, best), opening


def parse_slices(text):
    slices = []
    for item in text.split(','):
        name, _, value = item.partition('=')
        try:
            slices.append(('XYZ'.index(name.strip().upper()), float(value)))
        except ValueError:
            raise argparse.ArgumentTypeError(f'{item!r} is not like X=0.04') from None
    return slices


def load_points(path, origin):
    data = json.loads(Path(path).read_text())
    space = data.get('space', 'avatar')
    if space not in ('avatar', 'anchor'):
        raise SystemExit(f'{path}: space must be "avatar" or "anchor", not {space!r}')
    lines = [np.array(line, dtype=float).reshape(-1, 3) for line in data['lines']]
    return data['label'], [line - origin if space == 'avatar' else line for line in lines if len(line)]


def split_pair(text, labels):
    # Labels may hold a colon themselves, so try every one.
    for i, char in enumerate(text):
        if char == ':' and text[:i] in labels and text[i + 1:] in labels:
            return text[:i], text[i + 1:]
    raise SystemExit(f'{text!r} does not name two of: {", ".join(sorted(labels))}')


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('snapshot', type=Path)
    parser.add_argument('output', type=Path)
    parser.add_argument('--pair', action='append', default=[], metavar='A:B', help='mesh labels to check against each other')
    parser.add_argument('--slices', type=parse_slices, help='planes to cut, metres from the anchor bone (default: the nine in the export)')
    parser.add_argument('--radius', type=float, help='show, and count crossings, only this many metres around the anchor bone')
    parser.add_argument('--points', action='append', default=[], metavar='FILE', help='extra points or lines to draw')
    parser.add_argument('--thickness', type=float, default=.024, help='how thick a slab of the --points each slice shows, in metres')
    parser.add_argument('--depth', action='append', default=[], metavar='A:B', help="measure how deep A's points are inside B")
    args = parser.parse_args()
    data = json.loads(args.snapshot.read_text())
    origin = vectors([data['headOrigin']])[0]
    meshes = {}  # label: [(vertices, triangles)], as two renderers may share a name
    for mesh in data['meshes']:
        meshes.setdefault(mesh['label'], []).append((vectors(mesh['vertices']), np.array(mesh['triangles'], int).reshape(-1, 3)))
    extra = {}
    for path in args.points:
        label, lines = load_points(path, origin)
        if label in meshes or label in extra:
            raise SystemExit(f'{path}: the label {label!r} is already used')
        extra[label] = lines
    pairs = [split_pair(pair, set(meshes)) for pair in args.pair] or list(itertools.combinations(meshes, 2))
    depth_pairs = [split_pair(pair, set(meshes) | set(extra)) for pair in args.depth]
    for _, target in depth_pairs:
        if target not in meshes:
            raise SystemExit(f'--depth: {target!r} is not a mesh')
    # Colours repeat after eight, so later rounds are dashed and dotted.
    styles = {label: {'colors': [PALETTE[i % len(PALETTE)]], 'linestyles': ['-', '--', ':'][i // len(PALETTE) % 3]} for i, label in enumerate([*extra, *meshes])}
    slices = args.slices or [(section['axis'], section['offset']) for section in data['sections']]

    plt.style.use('dark_background')
    columns = min(3, len(slices))
    rows = math.ceil(len(slices) / columns)
    size = 14 / 3 if columns == 3 else 7
    fig, axes = plt.subplots(rows, columns, figsize=(size * columns, size * rows), constrained_layout=True, squeeze=False)
    for ax in axes.flat[len(slices):]:
        ax.set_visible(False)
    stats = []
    for ax, (axis, offset) in zip(axes.flat, slices):
        name = f"{'XYZ'[axis]}={offset:.3f}"
        cuts = {}
        for label, parts in meshes.items():
            cut = np.concatenate([slice_mesh(v, t, axis, offset) for v, t in parts])
            if args.radius:
                cut = cut[((cut.min(1) <= args.radius) & (cut.max(1) >= -args.radius)).all(1)]
            if len(cut):
                cuts[label] = cut
                ax.add_collection(LineCollection(cut * 1000, linewidths=1.5, label=label, **styles[label]))
        for label, lines in extra.items():
            near = [slab(line, axis, offset, args.thickness / 2) for line in lines]
            near = np.concatenate([part for part in near if len(part)] or [np.empty((0, 2, 2))])
            if len(near):
                ax.add_collection(LineCollection(near * 1000, linewidths=2.5, alpha=.7, label=label, capstyle='round', **styles[label]))
        entry = {'section': name, 'intersections': {}}
        for first, second in pairs:
            if first in cuts and second in cuts:
                hits = crossings(cuts[first], cuts[second])
                if args.radius:
                    hits = hits[(np.abs(hits) <= args.radius).all(1)]
                entry['intersections'][f'{first}/{second}'] = len(hits)
                if len(hits):
                    ax.scatter(hits[:, 0] * 1000, hits[:, 1] * 1000, s=22, marker='x', color='white', zorder=5)
        stats.append(entry)
        ax.set_aspect('equal')
        if args.radius:
            ax.set_xlim(-args.radius * 1000, args.radius * 1000)
            ax.set_ylim(-args.radius * 1000, args.radius * 1000)
        else:
            ax.autoscale()
            ax.margins(.08)
        ax.set_xlabel(['Back ← Z (mm) → Front', 'X (mm)', 'X (mm)'][axis])
        ax.set_ylabel(['Y (mm)', 'Back ← Z (mm) → Front', 'Y (mm)'][axis])
        # Only pairs that really cross fit in a title; every pair is in the .crossings.json.
        crossing = sorted(((v, k) for k, v in entry['intersections'].items() if v), reverse=True)
        shown = ', '.join(f'{k} {v}' for v, k in crossing[:3]) or 'none'
        more = f' +{len(crossing) - 3} more' if len(crossing) > 3 else ''
        ax.set_title(f"{name} m | crossings: {shown}{more}", fontsize=8)
        ax.grid(alpha=.15)
        if ax.collections:
            ax.legend(loc='best', fontsize=7, framealpha=.5)
    fig.suptitle('Posed mesh cross-sections · white crosses = surfaces crossing', fontsize=15)

    depths = []
    for label, target in depth_pairs:
        points = np.concatenate(extra[label] if label in extra else [v[np.unique(t)] for v, t in meshes[label]])
        if args.radius:
            points = points[(np.abs(points) <= args.radius).all(1)]
        if not len(points):
            raise SystemExit(f'--depth: no points of {label!r} within --radius')
        start, joined = 0, []
        for v, t in meshes[target]:
            joined.append(t + start)
            start += len(v)
        distance, opening = signed_distance(points, np.concatenate([v for v, _ in meshes[target]]), np.concatenate(joined))
        sure = ~opening
        inside = sure & (distance < 0)
        result = {'points': label, 'mesh': target, 'count': len(points), 'inside': int(inside.sum()),
                  'inside_over_1mm': int((sure & (distance < -.001)).sum()), 'nearest_an_open_edge': int(opening.sum())}
        if inside.any():
            deepest = np.where(sure, distance, np.inf).argmin()
            result['deepest_mm'] = round(-distance[deepest] * 1000, 2)
            result['deepest_at'] = points[deepest].round(4).tolist()
        outside = sure & ~inside
        if outside.any():
            result['gap_mm'] = {'smallest': round(distance[outside].min() * 1000, 2), 'median': round(float(np.median(distance[outside])) * 1000, 2)}
        depths.append(result)
    args.output.parent.mkdir(parents=True, exist_ok=True)
    fig.savefig(args.output, dpi=145)
    report = json.dumps(stats if not depths else {'sections': stats, 'depths': depths}, indent=2)
    args.output.with_suffix('.crossings.json').write_text(report)
    print(report)


if __name__ == '__main__':
    main()
