#!/usr/bin/env python3
"""Build a rank-targeted optimized variant of an avatar scene, compare it against the source, and report.

    uv run tools/optimize_avatar.py PROJECT SOURCE_SCENE --rank Poor|Medium \
        [--fixed-on TOGGLE=TARGET ...] [--keep-full PATH ...] [--cut PATH ...] [--no-render]

Leaves SOURCE_SCENE untouched. Keeps one variant per source and rank,
Assets/VRUnityGenerated/Optimized/<source>-<Rank>.unity, regenerated in place on each run (it keeps its
upload slot), with its settings in <source>-<Rank>.optimize.json beside it. Flags given on the command line
update those settings; later runs need only PROJECT SOURCE --rank. Unchanged source and settings reuse the
cached source stats and probe. Reports and comparison images go to ~/UnityAgentReports/optimize/<label>/.
Uses a persistent warm headless Unity worker by default (pass --cold for a one-shot Unity process).
Uploads only with --upload, and only to a slot the variant already has.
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
import updates  # noqa: E402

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


# Declarative settings, kept per avatar and rank in Assets/VRUnityGenerated/Optimized/<source>-<Rank>.optimize.json
# next to the variant they produce. A command-line flag updates the file; everything else comes from it.
SETTING_DEFAULTS = {
    "fixedOn": [], "cut": [], "keepFull": [], "automaticCuts": False, "cutBoneProtection": [], "spatialCuts": [],
    "stripSps": False, "d4rkNaNimation": False, "baseMeshes": [], "decimator": "stock", "decimatorOptions": [],
    "minDecimate": None, "inflateMeshes": [], "bakeMeshes": None, "noMesh": False,
}


def variant_paths(source, rank):
    label = f"{Path(source).stem}-{rank}"
    base = f"Assets/VRUnityGenerated/Optimized/{label}"
    return label, base + ".unity", base + ".optimize.json"


def merge_settings(profile, overrides):
    """Settings from the profile, then any given on the command line. Returns (settings, changed keys)."""
    settings = {**SETTING_DEFAULTS, **profile.get("settings", {})}
    changed = sorted(k for k, v in overrides.items() if settings.get(k) != v)
    settings.update(overrides)
    return settings, changed


def profile_key(settings, rank, helper_source):
    """Hash of everything that decides the variant before decimation, for the probe cache."""
    blob = json.dumps({"settings": settings, "rank": rank}, sort_keys=True) + "\n" + helper_source
    return hashlib.sha256(blob.encode()).hexdigest()[:16]


def file_sha(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest() if Path(path).exists() else None


def check_not_hand_edited(variant_file, profile, force):
    """The variant is derived from source + profile. Refuse to regenerate over changes made since."""
    current, recorded = file_sha(variant_file), profile.get("generated", {}).get("variantSha256")
    if current is None or current == recorded or force:
        return None
    return (f"{variant_file} changed since this tool generated it (hand edits?). Variants are regenerated from the source "
            "and the .optimize.json settings, so edits there would be lost. Move them into the source or the settings, "
            "or pass --force to overwrite (the snapshot history keeps the old version).")


def existing_blueprint(variant_file):
    import re
    if not Path(variant_file).exists():
        return None
    m = re.search(r"blueprintId: (\S+)", Path(variant_file).read_text(errors="replace"))
    return m.group(1) if m and m.group(1) not in ('""', "''") else None


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("project", type=Path)
    ap.add_argument("source", help="scene path inside the project, e.g. Assets/VRUnityGenerated/MyAvatar.unity")
    ap.add_argument("--rank", choices=sorted(LIMITS), default="Poor")
    g = ap.add_argument_group("settings", "saved to the variant's .optimize.json; given flags replace the saved value")
    g.add_argument("--fixed-on", action="append", metavar="TOGGLE=TARGET")
    g.add_argument("--keep-full", action="append", metavar="PATH")
    g.add_argument("--cut", action="append", metavar="PATH")
    g.add_argument("--automatic-cuts", action=argparse.BooleanOptionalAction,
                   help="opt in to experimental visibility-based triangle deletion; manual cutters do not need this")
    def cut_protection(value):
        renderer, sep, bones = value.partition("=")
        names = [name.strip() for name in bones.split(",") if name.strip()]
        if not sep or not renderer or not names:
            raise argparse.ArgumentTypeError("use RENDERER=LeftHand,RightHand")
        return {"renderer": renderer, "bones": names}
    g.add_argument("--protect-cut-bones", action="append", type=cut_protection, metavar="RENDERER=BONE,BONE")
    g.add_argument("--base-mesh", action="append", metavar="RENDERER=ASSET")
    g.add_argument("--spatial-cuts", type=Path, help="JSON array of MA Mesh Cutter boxes (name, renderer, center, size, cover)")
    g.add_argument("--strip-sps", action=argparse.BooleanOptionalAction, help="remove VRCFury SPS sockets/plugs on the variant")
    g.add_argument("--d4rk-nanimation", action=argparse.BooleanOptionalAction,
                   help="enable d4rkAvatarOptimizer skinned-mesh merge with NaNimation only (no shader/material rewrite)")
    g.add_argument("--decimator",
                   help="decimation backend: 'stock' (upstream Meshia, default) or any registered IAvatarAgentDecimator plugin")
    g.add_argument("--decimator-opt", action="append", type=parse_kv, metavar="KEY=VALUE",
                   help="repeatable key=value option forwarded to a registered IAvatarAgentDecimator plugin")
    g.add_argument("--min-decimate", type=int,
                   help="minimum renderer triangle count to decimate (default: 2000 for stock, 0 for plugin decimators)")
    g.add_argument("--inflate", action="append", metavar="RENDERER=MM",
                   help="welded smooth-normal outward inflate in mm on variant mesh before decimation (e.g. 'Jacket=2.0')")
    g.add_argument("--bake-meshes", action=argparse.BooleanOptionalAction,
                   help="after decimate, bake simplified meshes into BakedMeshes/ and remove the runtime simplifier; "
                        "the result is cached and reused while the avatar's meshes and settings are unchanged "
                        "(default: on for plugin decimators, which are slow, off for stock Meshia)")
    # not BooleanOptionalAction: Python 3.14 refuses names that start with --no-
    g.add_argument("--mesh", dest="no_mesh", action="store_false", default=None, help="undo a saved --no-mesh")
    g.add_argument("--no-mesh", dest="no_mesh", action="store_true", default=None,
                   help="skip probe, PhysBone merging, decimation and baking: a variant for texture work only")
    ap.add_argument("--slot-from", default="", metavar="SCENE",
                    help="once, to move an older variant's upload slot (blueprint ID) to this one; later runs keep it")
    ap.add_argument("--force", action="store_true", help="regenerate even though the variant was edited since it was generated")
    ap.add_argument("--no-cache", "--no-source-cache", dest="no_cache", action="store_true",
                    help="rebuild source stats and the probe instead of reusing results for an unchanged source and settings")
    ap.add_argument("--render-fast", action="store_true",
                    help="strip heavy animator controllers on temporary render clone for fast geometry QA")
    ap.add_argument("--upload", action="store_true",
                    help="upload the variant to its existing slot in the same Unity session if rank passes")
    ap.add_argument("--cold", action="store_true",
                    help="spawn a one-shot cold Unity process instead of using the persistent warm worker")
    ap.add_argument("--no-render", action="store_true")
    ap.add_argument("--resume", type=Path, metavar="REPORT_DIR", help="continue an earlier run from its config.json")
    ap.add_argument("--from", dest="start", default="variant", metavar="STAGE",
                    help="first stage to run (variant, analyze, probe, autophysbones, decimate, bake-meshes, stats, render)")
    args = ap.parse_args()

    project = args.project.resolve()
    updates.print_notices(project)
    if not (project / args.source).is_file():
        raise SystemExit(f"No scene {args.source} in {project}")

    label, variant, profile_rel = variant_paths(args.source, args.rank)
    profile_file = project / profile_rel
    profile = json.loads(profile_file.read_text()) if profile_file.exists() else {}
    if profile and profile.get("source") != args.source:
        raise SystemExit(f"{profile_rel} belongs to {profile.get('source')}, not {args.source}")
    overrides = {}
    if args.fixed_on is not None:
        overrides["fixedOn"] = [dict(zip(("toggle", "target"), f.split("=", 1))) for f in args.fixed_on]
    for key, value in (("cut", args.cut), ("keepFull", args.keep_full), ("automaticCuts", args.automatic_cuts),
                       ("cutBoneProtection", args.protect_cut_bones), ("stripSps", args.strip_sps),
                       ("d4rkNaNimation", args.d4rk_nanimation), ("decimator", args.decimator),
                       ("decimatorOptions", args.decimator_opt), ("minDecimate", args.min_decimate),
                       ("bakeMeshes", args.bake_meshes), ("noMesh", args.no_mesh)):
        if value is not None:
            overrides[key] = value
    if args.base_mesh is not None:
        overrides["baseMeshes"] = [dict(zip(("renderer", "mesh"), b.split("=", 1))) for b in args.base_mesh]
    if args.spatial_cuts is not None:
        overrides["spatialCuts"] = json.loads(args.spatial_cuts.read_text())
    if args.inflate is not None:
        overrides["inflateMeshes"] = [{"renderer": i.split("=", 1)[0], "mm": float(i.split("=", 1)[1])} for i in args.inflate]
    settings, changed = merge_settings(profile, overrides)
    if profile and changed:
        print(f"Settings changed: {', '.join(changed)}", flush=True)
    args.bake_meshes = settings["bakeMeshes"] if settings["bakeMeshes"] is not None else settings["decimator"] != "stock"
    args.no_mesh = settings["noMesh"]

    installed = unity_env.installed_packages(project)
    req = list(REQUIRED_PACKAGES)
    if settings["decimator"] == "stock" and not settings["noMesh"]:
        req.append("com.ramtype0.meshia.mesh-simplification")
    missing = [p for p in req if p not in installed]
    if missing:
        raise SystemExit(f"The project needs {', '.join(missing)} for this pipeline. Add them with ALCOM or VCC.")

    limits = LIMITS[args.rank]
    helper = project / "Assets/VRUnityAgent/Editor/AvatarAgentOptimize.cs"
    cache_dir = "" if args.no_cache else str(Path.home() / "UnityAgentReports" / "optimize" / "_cache" / project.name)
    if args.resume:
        report_dir = args.resume.resolve()
        config = json.loads((report_dir / "config.json").read_text())
        variant, limits = config["variant"], LIMITS[config["rank"]]
    else:
        report_dir = Path.home() / "UnityAgentReports" / "optimize" / label
        report_dir.mkdir(parents=True, exist_ok=True)
        if args.start == "variant":  # a fresh run: drop the previous run's reports so none is mistaken for this one's
            for old in list(report_dir.glob("*.json")) + list(report_dir.glob("[0-9][0-9]-*.log")):
                old.unlink()
        config = {
            "source": args.source, "variant": variant, "assetDir": variant[:-len(".unity")], "avatarName": "",
            "reportDir": str(report_dir), "rank": args.rank, "slotFrom": args.slot_from,
            **{k: v for k, v in settings.items() if k not in ("minDecimate", "bakeMeshes", "noMesh")},
            "minDecimate": settings["minDecimate"] if settings["minDecimate"] is not None
            else (2000 if settings["decimator"] == "stock" else 0),
            "triangleTarget": limits["polyCount"] - TRIANGLE_MARGIN, "physBoneLimit": limits["physBoneComponents"],
            "ratioScale": profile.get("tuned", {}).get("ratioScale", 1.0),
            "renderFast": args.render_fast, "bakeMeshes": args.bake_meshes,
        }
    config["cacheDir"] = cache_dir
    config["profileKey"] = profile_key(settings, args.rank, helper.read_text() if helper.exists() else "")
    problem = check_not_hand_edited(project / variant, profile, args.force)  # every stage after variant saves it too
    if problem:
        raise SystemExit(problem)
    if args.upload and not (existing_blueprint(project / variant) or config.get("slotFrom")):
        raise SystemExit("--upload only updates an existing upload slot; upload this variant by hand once, "
                         "or pass --slot-from with an older variant that has one")
    config_path = report_dir / "config.json"
    config_path.write_text(json.dumps(config, indent=2))

    def save_profile(ran_unity):
        """Record the settings, the tuned ratio and the variant as generated, so the next run can start from them.
        The variant is only recorded as generated when this run actually ran Unity stages on it."""
        data = {"source": args.source, "rank": args.rank, "settings": settings,
                "tuned": {"ratioScale": json.loads(config_path.read_text()).get("ratioScale", 1.0)}}
        if not ran_unity and "generated" in profile:
            data["generated"] = profile["generated"]
        elif ran_unity and (project / variant).exists():
            data["generated"] = {"variantSha256": file_sha(project / variant),
                                 "at": datetime.datetime.now().isoformat(timespec="seconds")}
        profile_file.parent.mkdir(parents=True, exist_ok=True)
        profile_file.write_text(json.dumps(data, indent=2) + "\n")

    print(f"Variant: {variant}\nSettings: {profile_rel}\nReports: {report_dir}", flush=True)
    run = Runner(project, config_path, report_dir, use_worker=not args.cold)
    try:
        run_pipeline(args, run, config, config_path, report_dir, limits, variant)
    finally:
        save_profile(run.n > 0)


def run_pipeline(args, run, config, config_path, report_dir, limits, variant):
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
