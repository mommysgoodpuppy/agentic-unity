# Optimized avatar variants

Make a Poor or Medium variant of an avatar in one command, and keep it up to date as you edit the avatar. All of
the optimization is build-time NDMF components, so the variant scene's meshes and your source scene stay as they
were.

Tool versions and the rank limits were checked in October 2026. Check them again: see VRChat's
[PC rank table](https://creators.vrchat.com/avatars/avatar-performance-ranking-system/).

## The pipeline

```sh
uv run tools/optimize_avatar.py /path/to/Project Assets/VRUnityGenerated/MyAvatar.unity --rank Poor \
    --fixed-on "Jacket=Outfit/Jacket"     # big overlaid clothing, kept always on
# Settings (saved, see below): --fixed-on, --keep-full PATH, --cut PATH, --base-mesh RENDERER=ASSET,
#          --spatial-cuts FILE, --inflate RENDERER=MM, --bake-meshes, --decimator NAME, --decimator-opt KEY=VALUE,
#          --min-decimate N, --strip-sps, --d4rk-nanimation, --automatic-cuts, --no-mesh (each --no-X turns one off)
# This run: --upload, --slot-from SCENE, --force, --no-cache, --render-fast, --no-render, --cold, --from STAGE
```

After an edit to the avatar, run it again with just the project, scene and rank.

### One variant per avatar, regenerated

The variant lives at `Assets/VRUnityGenerated/Optimized/<scene>-<Rank>.unity`. Each run regenerates it from the
current source scene in place, so no dated copies pile up, and it keeps its upload slot (blueprint ID) from one run
to the next. Earlier versions are in the [save snapshots](setup.md#save-snapshots), not in the project. Dated
variants from before this change can be cleared with `tools/prune_generated.py`.

Its settings live beside it in `<scene>-<Rank>.optimize.json`: fixed-on toggles, cuts, decimation and the rest.
Flags you pass are saved there, and later runs read them, so the file is the variant's definition. Edit it directly
if you like. It also keeps the tuned decimation ratio from the last run, so the next one usually needs no retry,
and a fingerprint of the variant as generated.

**Don't edit the variant scene by hand.** The next run would overwrite it, so the driver refuses when the scene
changed since it was generated. Put the change in the source or the settings instead, or pass `--force`.

To move an older dated variant's upload slot to the new one, pass `--slot-from` once with that scene. After that the
variant keeps the slot by itself. `--upload` only ever updates a slot the variant already has.

### Re-runs reuse what didn't change

The source's stats and the probe build are cached under `~/UnityAgentReports/optimize/_cache/<project>/`. The key
covers the source scene, every asset it depends on (size, date and `.meta`, so texture import and material changes
count), the settings, and the installed optimizer helper. While those are unchanged, a re-run skips both builds.
`--no-cache` rebuilds them anyway.

Decimation is cached when it's baked. Baking is on by default for plugin decimators, which can take minutes, and off
for stock Meshia, which takes a fraction of a second (0.13 s for 8 meshes on a 69k-triangle avatar). A plugin's result
for one mesh can depend on the others (clipping between layers), so the key covers the whole avatar as `decimate`
sees it: every object and component value, and the assets they use (meshes, bones, blendshapes, toggles, animations),
plus the decimation settings and the installed Meshia packages. Materials, textures and shaders are left out, so look
changes keep the cached result; anything else, such as a new accessory or a moved bone, decimates again. The three
latest results per variant are kept in the cache folder, so going back to a recent state is free too. Each run writes
what the key covered to `decimation-key-input.txt` in the report folder: diff two runs' copies to see why one
decimated again.

### Running it

Needs AAO and Meshia ([full list](dependencies.md#the-optimizer-has-the-most-dependencies)), and the interactive
Unity editor closed. By default the driver uses a persistent warm headless Unity worker (`tools/unity_worker.py`) and
batches stages into one invocation (`--cold` falls back to one-shot headless launches).

Reports, renders and contact sheets go to `~/UnityAgentReports/optimize/<scene>-<Rank>/`, replaced on each run.
Read `summary.json` first. A new variant has no blueprint ID, so its first upload is by hand in the SDK panel.

| Stage | What it does |
| --- | --- |
| variant | Regenerate the variant from the source, keeping its blueprint ID (none for a new one), and rename it. Fix `--fixed-on` clothing on. Add root MA Mesh Settings (so merged meshes light alike) and AAO Trace and Optimize |
| analyze | Optional hidden-surface cuts, **off unless you pass `--automatic-cuts`** |
| probe | On a built copy, count triangles per renderer, PhysBones, animation bindings, parameters. Cached while the source and settings are unchanged |
| autophysbones | If over the limit, AAO Merge PhysBone for sibling chains with identical settings (skipping chains with nested child PhysBones) |
| decimate | Apply optional `--inflate` offsets, then add a cascading simplifier (stock Meshia by default, or any registered `IAvatarAgentDecimator` plugin). Rescaled and rebuilt if still over |
| bake-meshes | On by default for plugin decimators (`--bake-meshes` / `--no-bake-meshes`): bake simplified meshes under `BakedMeshes/` with blendshapes intact and remove the runtime simplifier so builds and uploads skip decimation. The result is cached; while the inputs are unchanged, `decimate` puts the cached meshes back instead |
| stats | SDK stats of the built variant and source (the source's are cached) |
| render | Source and variant in 15 poses and 16 views (`--render-fast` strips heavy animators on the temporary render clone). `compare_optimized.py` flags new back faces, lost silhouette and bad normals |

`summary.json` should show no new unresolved animation bindings, and only the fixed-on toggles'
parameters removed.

**Automatic cuts are opt-in for a reason.** On the avatar this came from they deleted things that
mattered, and hand-placed cutters did better. `--spatial-cuts` takes a JSON list of MA Mesh Cutter
boxes. `AvatarAgentOptimizeAudit` exports geometry to help place them.

## Custom decimator plugins

By default `optimize_avatar.py` uses upstream Meshia (`--decimator stock`). You can also plug in
another decimation backend without modifying this repo.

### Installing a plugin

1. Install the base avatar helpers first:
   ```sh
   uv run tools/install_helpers.py /path/to/Project --kind avatar
   ```
2. Install the backend's Unity package (via ALCOM/VCC, a local `Packages/<pkg>` folder, or a
   `file:` entry in `Packages/manifest.json`) and copy its editor adapter `.cs` file into
   `Assets/VRUnityAgent/Editor/`:
   - **From a folder of extra `.cs` plugins:**
     ```sh
     uv run tools/install_helpers.py /path/to/Project --kind avatar --extra-dir /path/to/plugins
     ```
     You can also set `AGENTIC_UNITY_EXTRA_DIRS` (path-separated, like `PATH`) so future
     `install_helpers.py` runs pick up the same plugin folder automatically.
   - **From a self-contained addon archive:** unzip it and run its included `install.py`
     (`python3 install.py /path/to/Project`), which installs both the Unity package and the
     adapter script into `Assets/VRUnityAgent/Editor/`.
3. If the warm headless worker is already running, restart it so Unity loads the new package and
   compiles the adapter:
   ```sh
   uv run tools/unity_worker.py /path/to/Project stop
   uv run tools/unity_worker.py /path/to/Project start
   ```
4. Pass `--decimator <name>` (and any repeatable `--decimator-opt KEY=VALUE` flags supported by
   that plugin) to `optimize_avatar.py`:
   ```sh
   uv run tools/optimize_avatar.py /path/to/Project Assets/VRUnityGenerated/MyAvatar.unity \
       --rank Poor --decimator <name> --decimator-opt key=value --bake-meshes
   ```

To update later, re-run the same `install_helpers.py --extra-dir ...` or `install.py` command and
restart the warm worker; existing `.meta` files are preserved.

### Writing a plugin

Implement `AvatarAgentOptimize.IAvatarAgentDecimator` (`ApiVersion => 1`, `Name`,
`IsSimplifierComponent`, `ApplyDecimate`) in a single Editor `.cs` file and register it from a
static constructor marked `[InitializeOnLoad]` via `AvatarAgentOptimize.RegisterDecimator(plugin)`.
Read plugin options from `cfg.GetDecimatorOpt(key, fallback)` / `cfg.GetDecimatorOpts(key)`.
Because `BakeMeshes` discovers simplifiers through `IsSimplifierComponent`, `--bake-meshes` works
automatically with any registered plugin.

## Choosing tools

| Tool | Role |
| --- | --- |
| **Meshia Mesh Simplification** | Decimation, as an NDMF pass with an avatar-wide target and per-renderer entries. Source meshes aren't changed |
| **AAO: Avatar Optimizer** | Hidden-mesh cuts (box, mask, blendshape, UV tile), Trace and Optimize, merging of skinned meshes, PhysBones and materials, Max Texture Size |
| **MA Shape Changer, Delete mode** | Deletes vertices a body blendshape moves while a garment is on. The toggle-aware way to cut, if the body has suitable shapes |
| **d4rkAvatarOptimizer** | Overlaps heavily with AAO. Its main extra is merging separately toggled meshes |
| TexTransTool | Non-destructive atlasing, if AAO Merge Material isn't enough for Medium. Not tried here |
| Thry's Avatar Performance Tools | VRAM breakdown including meshes. Not tried here |
| lilNDMFMeshSimplifier | Archived in April 2026; its author points to Meshia |

### AAO or d4rk

| | AAO | d4rk |
| --- | --- | --- |
| Build hook | NDMF Optimizing phase, with MA and Meshia | VRC preprocess callback, after NDMF and VRCFury |
| Stance | Trace and Optimize must not change appearance or behaviour; the rest is opt-in | Standard preset keeps behaviour; shader toggles and Aggressive trade correctness for counts |
| Hidden-mesh cuts | Yes | No |
| Skinned mesh merge | Automatic where safe, plus a manual component | Same-animation merge, plus separately toggled meshes via NaNimation or shader toggles |
| Material merge | Manual packing with lilToon support | Identical slots; rewriting shaders refuses lilToon |
| PhysBones | Merges non-grabbable ones | Disable-when-unused only |
| Quest | Usable | Not supported (custom shaders) |

**Recommendation:** AAO as the optimizer. Reach for d4rk only when just over a limit, and then use its
mesh merge with NaNimation rather than shader toggles. Both can technically run, with d4rk last, but
neither documents combined use, so treat it as untested.

If an avatar already has a d4rk component you don't want, turn off **Apply On Upload** rather than
removing it: its global "always optimize" setting could add a new one at build time. Likewise
Meshia scans inactive cascade components and doesn't check the enabled flag, so remove it rather than
deactivating its object.

### Build order

Read from the installed sources (Meshia 3.2.0, AAO 1.9.20): MA and VRCFury, then Meshia decimation,
then AAO's cuts and merges, then d4rk if enabled. MA Shape Changer runs before all of them.

So AAO's mesh cuts run **after** decimation, and part of the decimation budget goes on triangles that
are later deleted. Raise a cut renderer's Meshia target by its cut fraction, then check the built
count.

## Going further: reducing a base mesh in Blender

Generic decimation can spoil a face or hands. `tools/blender/loop_reduce.py` removes edge loops from
the body, checking against the higher-resolution source (`--game`, `--quad`), and
`AvatarAgentBaseMesh.Build` makes a Unity mesh from the result, copying UVs, weights, bindposes and
blendshapes. `tools/audit_base_mesh_uv.py` compares the UVs independently. Pass the result to the
pipeline with `--base-mesh`. This is advanced, and was built around one avatar's mesh: read the usage
at the top of each file, and expect to tune it.

## What's easy to get wrong in the code

- `AvatarPerformanceStats.Initialize()` must run before calculating stats in batch mode.
- AAO renames merged objects in built copies (`Outfit$Jacket$22`). Map them back through the source
  path.
- Materials created at runtime render as error magenta in this headless path; save them as assets.
- An enabled Animator resets the bones when a preview scene renders, so every render comes out as a
  T-pose. Cache the bones and disable it.
- `HumanPoseHandler` poses came out differently on AAO-built and source copies, so use direct bone
  rotations and check they moved the skeleton.
- Merging PhysBones can change how things can be grabbed or posed. Test in the client.
