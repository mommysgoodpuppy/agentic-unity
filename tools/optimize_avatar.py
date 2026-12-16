#!/usr/bin/env python3
"""Build a rank-targeted optimized variant of an avatar scene, compare it against the source, and report.

    uv run tools/optimize_avatar.py PROJECT SOURCE_SCENE --rank Poor|Medium \
        [--fixed-on TOGGLE=TARGET ...] [--keep-full PATH ...] [--cut PATH ...] [--no-render]

Leaves SOURCE_SCENE untouched. Creates a sibling scene under Assets/VRUnityGenerated/Optimized/
and writes JSON reports and comparison images under ~/UnityAgentReports/optimize/<variant>/.
Uses a persistent warm headless Unity worker by default (pass --cold for a one-shot Unity process).
Does not upload unless --upload and --slot-from are both given.
"""
import argparse
import datetime
import hashlib
import json
import os
import subprocess
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import compare_optimized  # noqa: E402
import unity_env  # noqa: E402
import unity_worker  # noqa: E402

LIMITS = {
    "Medium": {
        "polyCount": 70000, "skinnedMeshCount": 8, "materialCount": 8,
        "physBoneComponents": 16, "physBoneTransforms": 128, "boneCount": 256,
        "textureMegabytes": 110, "contactCount": 16,
    },
    "Poor": {
        "polyCount": 70000, "skinnedMeshCount": 16, "materialCount": 32,
        "physBoneComponents": 32, "physBoneTransforms": 256, "boneCount": 400,
        "textureMegabytes": 150, "contactCount": 256,
    },
}
TRIANGLE_MARGIN = 2000  # aim below the ceiling so meshia's slight overshoot stays inside
# AAO's FreezeGameObject removes Toggle-only objects that are fixed on, leaving the original toggle clip's
# GameObject.m_IsActive curve pointing at nothing; that is expected for removed toggles.
ALLOWED_NEW_UNRESOLVED = ()
REQUIRED_PACKAGES = [
    "com.vrchat.avatars",
    "nadena.dev.modular-avatar",
    "com.anatawa12.avatar-optimizer",
]


class Runner:
    def __init__(self, project, config_path, report_dir, use_worker=True):
        self.project, self.config_path, self.report_dir = project, config_path, report_dir
        self.editor, self.env, self.n = unity_env.find_editor(project), unity_env.display_env(), 0
        self.use_worker = use_worker

    def _run_cold(self, label, method_name, extra_args):
        if unity_env.editor_open(self.project):
            raise SystemExit(f"Unity is already open on {self.project}; close it before running batch optimization.")
        self.n += 1
        log = self.report_dir / f"{self.n:02d}-{label}.log"
        t0 = time.time()
        proc = subprocess.run(
            [str(self.editor), "-batchmode", *unity_env.graphics_args(), "-projectPath", str(self.project),
             "-executeMethod", method_name, *extra_args, "-quit", "-logFile", str(log)],
            env=self.env, capture_output=True, text=True,
        )
        lines = [line for line in log.read_text(errors="replace").splitlines()
                 if "[AvatarAgentOptimize]" in line or "[AvatarAgentBaseMesh]" in line or "[AvatarAgentBatch]" in line]
        for line in lines:
            print("    ", line.split("] ", 1)[-1], flush=True)
        print(f"     ({time.time() - t0:.1f}s cold)", flush=True)
        if proc.returncode != 0:
            raise SystemExit(f"{label} failed (exit {proc.returncode}); see {log}")

    def stages(self, stage_list):
        if not stage_list:
            return
        label = "+".join(stage_list) if len(stage_list) <= 3 else f"{stage_list[0]}-to-{stage_list[-1]}"
        print(f"[{self.n + 1:02d}] {', '.join(stage_list)} ...", flush=True)
        if self.use_worker:
            self.n += 1
            log = self.report_dir / f"{self.n:02d}-{label}.log"
            t0 = time.time()
            unity_worker.ensure_started(self.project)
            dry = os.environ.get("VRUNITY_UPLOAD_DRY") == "1"
            res = unity_worker.submit(self.project, {
                "command": "optimize",
                "configPath": str(self.config_path),
                "stages": stage_list,
                "dryRun": dry,
                "logFile": str(log),
            }, timeout=1200.0)
            for line in res.get("lines", []):
                if any(tag in line for tag in ("[AvatarAgentOptimize]", "[AvatarAgentBaseMesh]", "[AvatarAgentBatch]")):
                    print("    ", line.split("] ", 1)[-1], flush=True)
            print(f"     ({time.time() - t0:.1f}s warm worker)", flush=True)
            if not res.get("ok"):
                raise SystemExit(f"{label} failed: {res.get('error')}; see {log}")
            return
        self._run_cold(label, "AvatarAgentOptimize.Run",
                       ["-optConfig", str(self.config_path), "-optStages", ",".join(stage_list)])

    def stage(self, name):
        self.stages([name])

    def method(self, method_name, label, args):
        print(f"[{self.n + 1:02d}] {label} ...", flush=True)
        self._run_cold(label, method_name, args)

    def report(self, name):
        return json.loads((self.report_dir / f"{name}.json").read_text())


def parse_kv(value, metavar="KEY=VALUE"):
    key, sep, val = value.partition("=")
    if not sep or not key.strip():
        raise argparse.ArgumentTypeError(f"expected {metavar}, got {value!r}")
    return {"key": key.strip(), "value": val}


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("project", type=Path)
    ap.add_argument("source", help="scene path inside the project, e.g. Assets/VRUnityGenerated/MyAvatar.unity")
    ap.add_argument("--rank", choices=sorted(LIMITS), default="Poor")
    ap.add_argument("--fixed-on", action="append", default=[], metavar="TOGGLE=TARGET")
    ap.add_argument("--keep-full", action="append", default=[], metavar="PATH")
    ap.add_argument("--cut", action="append", default=[], metavar="PATH")
    ap.add_argument("--automatic-cuts", action="store_true",
                    help="opt in to experimental visibility-based triangle deletion; manual cutters do not need this")
    def cut_protection(value):
        renderer, sep, bones = value.partition("=")
        names = [name.strip() for name in bones.split(",") if name.strip()]
        if not sep or not renderer or not names:
            raise argparse.ArgumentTypeError("use RENDERER=LeftHand,RightHand")
        return {"renderer": renderer, "bones": names}
    ap.add_argument("--protect-cut-bones", action="append", default=[], type=cut_protection,
                    metavar="RENDERER=BONE,BONE")
    ap.add_argument("--base-mesh", action="append", default=[], metavar="RENDERER=ASSET")
    ap.add_argument("--spatial-cuts", type=Path, help="JSON array of MA Mesh Cutter boxes (name, renderer, center, size, cover)")
    ap.add_argument("--slot-from", default="", metavar="SCENE",
                    help="earlier optimized scene whose upload slot (blueprint ID) the new variant continues")
    ap.add_argument("--strip-sps", action="store_true",
                    help="remove VRCFury SPS sockets/plugs on the variant")
    ap.add_argument("--d4rk-nanimation", action="store_true",
                    help="enable d4rkAvatarOptimizer skinned-mesh merge with NaNimation only (no shader/material rewrite)")
    ap.add_argument("--decimator", default="stock",
                    help="decimation backend: 'stock' (upstream Meshia, default) or any registered IAvatarAgentDecimator plugin")
    ap.add_argument("--decimator-opt", action="append", default=[], type=parse_kv, metavar="KEY=VALUE",
                    help="repeatable key=value option forwarded to a registered IAvatarAgentDecimator plugin")
    ap.add_argument("--min-decimate", type=int, default=None,
                    help="minimum renderer triangle count to decimate (default: 2000 for stock, 0 for plugin decimators)")
    ap.add_argument("--inflate", action="append", default=[], metavar="RENDERER=MM",
                    help="welded smooth-normal outward inflate in mm on variant mesh before decimation (e.g. 'Jacket=2.0')")
    ap.add_argument("--bake-meshes", action="store_true",
                    help="after decimate, bake simplified meshes into BakedMeshes/ and remove the runtime simplifier")
    ap.add_argument("--no-mesh", action="store_true",
                    help="skip probe, PhysBone merging, decimation and baking: a variant for texture work only")
    ap.add_argument("--no-source-cache", action="store_true",
                    help="rebuild the source's stats; the cache is keyed by the scene file only, so it goes stale after "
                         "texture import or material changes")
    ap.add_argument("--render-fast", action="store_true",
                    help="strip heavy animator controllers on temporary render clone for fast geometry QA")
    ap.add_argument("--upload", action="store_true",
                    help="upload the variant to its existing slot (--slot-from required) in the same Unity session if rank passes")
    ap.add_argument("--cold", action="store_true",
                    help="spawn a one-shot cold Unity process instead of using the persistent warm worker")
    ap.add_argument("--no-render", action="store_true")
    ap.add_argument("--resume", type=Path, metavar="REPORT_DIR", help="continue an earlier run (its config.json)")
    ap.add_argument("--from", dest="start", default="variant", metavar="STAGE",
                    help="with --resume: first stage to run (variant, analyze, probe, autophysbones, decimate, bake-meshes, stats, render)")
    args = ap.parse_args()

    project = args.project.resolve()
    if not (project / args.source).is_file():
        raise SystemExit(f"No scene {args.source} in {project}")
    installed = unity_env.installed_packages(project)
    req = list(REQUIRED_PACKAGES)
    if args.decimator == "stock":
        req.append("com.ramtype0.meshia.mesh-simplification")
    missing = [p for p in req if p not in installed]
    if missing:
        raise SystemExit(f"The project needs {', '.join(missing)} for this pipeline. Add them with ALCOM or VCC.")

    limits = LIMITS[args.rank]
    source_hash = hashlib.sha256((project / args.source).read_bytes()).hexdigest()[:12]
    source_cache = str(Path.home() / "UnityAgentReports" / "optimize" / "_source-cache" / f"{Path(args.source).stem}-{source_hash}.json")
    if args.resume:
        report_dir = args.resume.resolve()
        config = json.loads((report_dir / "config.json").read_text())
        config["sourceStatsCache"] = source_cache
        variant = config["variant"]
        limits = LIMITS[config["rank"]]
    else:
        stem = Path(args.source).stem
        date = datetime.date.today().strftime("%Y%m%d")
        for i in range(1, 100):
            label = f"{stem}-{args.rank}-{date}" + ("" if i == 1 else f"-{i}")
            variant = f"Assets/VRUnityGenerated/Optimized/{label}.unity"
            report_dir = Path.home() / "UnityAgentReports" / "optimize" / label
            if not (project / variant).exists() and not report_dir.exists():
                break
        report_dir.mkdir(parents=True)
    config = config if args.resume else {
        "source": args.source, "variant": variant, "assetDir": variant[:-len(".unity")], "avatarName": "",
        "sourceStatsCache": source_cache,
        "reportDir": str(report_dir), "rank": args.rank,
        "fixedOn": [dict(zip(("toggle", "target"), f.split("=", 1))) for f in args.fixed_on],
        "cut": args.cut, "keepFull": args.keep_full,
        "automaticCuts": args.automatic_cuts,
        "cutBoneProtection": args.protect_cut_bones,
        "spatialCuts": json.loads(args.spatial_cuts.read_text()) if args.spatial_cuts else [],
        "slotFrom": args.slot_from,
        "stripSps": args.strip_sps,
        "d4rkNaNimation": args.d4rk_nanimation,
        "baseMeshes": [dict(zip(("renderer", "mesh"), b.split("=", 1))) for b in args.base_mesh],
        "triangleTarget": limits["polyCount"] - TRIANGLE_MARGIN, "physBoneLimit": limits["physBoneComponents"],
        "decimator": args.decimator,
        "decimatorOptions": args.decimator_opt,
        "minDecimate": args.min_decimate if args.min_decimate is not None else (2000 if args.decimator == "stock" else 0),
        "inflateMeshes": [
            {"renderer": item.split("=", 1)[0], "mm": float(item.split("=", 1)[1])}
            for item in args.inflate
        ],
        "renderFast": args.render_fast,
    }
    if args.resume and args.automatic_cuts:
        config["automaticCuts"] = True
    if args.resume and args.decimator_opt:
        config["decimatorOptions"] = list(config.get("decimatorOptions", [])) + args.decimator_opt
    if args.resume and args.inflate:
        config["inflateMeshes"] = [
            {"renderer": item.split("=", 1)[0], "mm": float(item.split("=", 1)[1])}
            for item in args.inflate
        ]
    if args.upload and not config.get("slotFrom"):
        raise SystemExit("--upload requires --slot-from (only updates an existing upload slot)")
    if args.no_source_cache:
        config["sourceStatsCache"] = ""
    config_path = report_dir / "config.json"
    config_path.write_text(json.dumps(config, indent=2))
    print(f"Variant: {variant}\nReports: {report_dir}", flush=True)
    run = Runner(project, config_path, report_dir, use_worker=not args.cold)
    order = ["variant", "analyze", "probe", "autophysbones", "decimate", "bake-meshes", "stats", "render"]
    if args.start not in order:
        raise SystemExit(f"--from must be one of {order}")
    todo = order[order.index(args.start):]
    if args.no_mesh:
        todo = [t for t in todo if t not in ("analyze", "probe", "autophysbones", "decimate", "bake-meshes")]

    batch = []
    if "variant" in todo:
        batch.append("variant")
        if config.get("baseMeshes"):
            run.stages(batch); batch = []
            for b in config["baseMeshes"]:
                run.method("AvatarAgentBaseMesh.Swap", "basemesh", ["-scene", variant, "-renderer", b["renderer"], "-mesh", b["mesh"]])
        if config.get("spatialCuts"):
            batch.append("spatial")
    if "analyze" in todo and (config.get("automaticCuts", False) or args.resume):
        batch.append("analyze")
    if "probe" in todo:
        batch.append("probe")
    if "autophysbones" in todo:
        batch.append("autophysbones" if args.start == "autophysbones" else "autophysbones-if-needed")
        if args.start == "autophysbones" and config.get("decimator", "stock") == "stock":
            batch.append("probe")
    if "decimate" in todo:
        batch.append("decimate")
    if "bake-meshes" in todo and (args.bake_meshes or args.start == "bake-meshes"):
        batch.append("bake-meshes")
    if "stats" in todo:
        batch.append("stats")
    if not args.no_render and "render" in todo:
        batch.append("render")
    if args.upload:
        batch.append("upload")
    if batch:
        run.stages(batch)

    if "stats" in todo and "decimate" in todo and not args.upload and not args.bake_meshes:
        for _ in range(2):
            stats, dec = run.report("stats"), run.report("decimate")
            if stats["polyCount"] <= limits["polyCount"]:
                break
            decimated_now = stats["polyCount"] - dec["fixedTotal"]
            wanted = config["triangleTarget"] - dec["fixedTotal"]
            if decimated_now <= 0 or wanted <= 0:
                break
            config["ratioScale"] = config.get("ratioScale", 1.0) * wanted / decimated_now
            config_path.write_text(json.dumps(config, indent=2))
            print(f"     {stats['polyCount']} triangles is over {limits['polyCount']}; ratio scale -> {config['ratioScale']:.3f}")
            run.stages(["decimate", "stats"])
    if not args.no_render and "render" in todo:
        compare_optimized.main(str(report_dir))

    stats, source = run.report("stats"), run.report("stats-source")
    over = {k: (stats[k], v) for k, v in limits.items() if stats[k] > v}
    new_unresolved = sorted(u for u in set(stats["unresolved"]) - set(source["unresolved"])
                            if not u.startswith(ALLOWED_NEW_UNRESOLVED))
    removed_params = sorted(set(source["parameters"]) - set(stats["parameters"]))
    summary = {
        "variant": variant, "rank": config["rank"], "overall": stats["overall"], "overLimit": over,
        "stats": {k: stats[k] for k in limits}, "source": {k: source[k] for k in limits},
        "newUnresolvedBindings": new_unresolved, "removedParameters": removed_params,
        "addedParameters": sorted(set(stats["parameters"]) - set(source["parameters"])),
    }
    cmp_path = report_dir / "compare" / "compare.json"
    if cmp_path.exists():
        c = json.loads(cmp_path.read_text())
        summary["visual"] = {"totals": c["totals"], "sheets": c["sheets"]}
    (report_dir / "summary.json").write_text(json.dumps(summary, indent=2))
    print(json.dumps({k: v for k, v in summary.items() if k != "visual"}, indent=1))
    print(f"Summary: {report_dir / 'summary.json'}")
    print("Within limits for", config["rank"] if not over else f"{config['rank']}: NO, over in {sorted(over)}")


if __name__ == "__main__":
    main()
