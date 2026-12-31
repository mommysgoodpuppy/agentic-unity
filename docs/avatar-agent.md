# Agent-driven avatar work

The core interface is a **JSON recipe run by an editor script**. It works headless, and an optional
file queue runs the same code in an open editor, so you can direct changes and watch them appear.
Install the scripts with `tools/install_helpers.py PROJECT --kind avatar`.

Generated work goes under `Assets/VRUnityGenerated/`. Reports and the queue go in
`Library/VRUnityAgent/`. Live edits, checkpoints and assembled outputs refuse scenes outside the
generated folder, so your original scene stays protected.

## Two workflows

- **Unity open, the user directing:** recipes without `--batch`. Changes appear in the Scene view, and the user
  can undo, inspect and save.
- **Headless:** with `--batch` and the `-executeMethod` tools, with Unity closed on that project. Suits a quick
  "fix X and reupload" while the user is in VRChat.

Ask which one they want if it isn't clear.

## Running a recipe

```sh
# Headless: Unity starts, runs the recipe and exits. Close the project's editor first.
uv run tools/avatar_agent.py /path/to/Project recipe.json --batch

# Live: goes to the editor you have open. Unity must have imported the helpers and not be in play mode.
uv run tools/avatar_agent.py /path/to/Project recipe.json
```

The live queue checks for pending requests on a background timer and posts work to Unity's main thread.
On Unity versions exposing the internal, thread-safe `EditorApplication.SignalTick` binding (including 2022.3),
it also wakes the editor loop without bringing Unity to the front. Callbacks are coalesced while the editor is
busy; recipes still wait during compilation, asset import and Play mode. The normal editor update hook remains
as a fallback if that internal binding is unavailable. This mitigation has been compiled against Unity 2022.3;
it has not yet been verified against a real focus-loss stall.

If a request remains **unclaimed for five seconds**, the Python driver also tries a focus fallback on
**KDE Plasma 6** (Wayland or X11, with `qdbus6`/`qdbus-qt6`). It resolves the exact project's editor
process, briefly focuses its matching main window for three seconds, then restores the previous window
and Unity's minimized state. If you switch apps during the hold, it leaves your choice alone. Retries
back off to at most once per minute; claimed requests are never replayed or nudged by this fallback.
Use `--no-focus-fallback` or `AGENTIC_UNITY_DISABLE_FOCUS_NUDGE=1` to disable it. Other desktops and
operating systems currently use the editor-side wakeup only. A successful KWin script submission does
not prove that a window matched or that Unity resumed.

**If a live request still sits unclaimed,** check for compilation, import or a modal dialog, then try bringing Unity
to the front. Newly installed helpers must first be imported by Unity; it normally notices changed scripts when
it gets focus. Try `refresh` after changing helpers if the previous queue is still responsive. Refresh/import can
itself pop up the editor window.

The launcher picks the project's recorded editor version; `--editor` or `$UNITY_EDITOR` overrides it.
Success means both a clean editor exit and an `ok` report. A live request that times out unclaimed is
withdrawn. One that was claimed is never replayed, so read its result before retrying a change.

For interactive work, open a generated draft and frame it:

```sh
Unity -projectPath /path/to/Project -force-vulkan -executeMethod AvatarAgent.OpenLive \
  -avatarScene Assets/VRUnityGenerated/Draft.unity
```

## Commands

Batch recipes include `scene`. `sourceId` (a GlobalObjectId from `list` or `inspect`) picks the
avatar; without it, the single active avatar is used, and more than one is an error.

| Command | Does |
| --- | --- |
| `list` | Scene avatars and their IDs |
| `inspect` | Hierarchy, components, transforms, skinned meshes, material slots, blendshapes |
| `import` | Import a hash-checked package after a collision and code preflight, then verify every GUID |
| `assemble` | Clone the base into a new scene, attach a Modular Avatar outfit prefab, check nothing else changed |
| `preview` | Front, side and back PNGs in an isolated scene |
| `closeup` | Renders of part of the avatar from several angles |
| `scene-view` | Live: the Scene view camera's pose, the selection, and a render of that view (`previewDirectory`). Moves nothing |
| `open`, `frame` | Live: open a generated draft (refuses to close a dirty scene); frame it in the Scene view |
| `edit` | Validated visibility, transform, blendshape or material edits as one Undo step |
| `undo`, `redo` | Live: Unity's shared Undo stack, which includes your own manual edits |
| `save` | Save the open generated draft |
| `checkpoint` | Tag the open scene as it is, unsaved edits included, in the [save snapshots](setup.md#save-snapshots) (`label` names it). The scene isn't saved or copied. With `outputScene`, it saves a scene copy instead |
| `refresh` | Refresh the asset database |
| `audit-meshes`, `swap-meshes` | Inventory real mesh subassets and sources; swap meshes after rig, bindpose and material checks |
| `inspect-accessory`, `attach-accessory`, `export-accessory` | Lift a skinned accessory and its bones from another outfit into a reusable prefab |
| `fix-accessory-bounds`, `audit-accessory-bounds` | Fix or check an accessory's culling bounds |
| `attach-prefab`, `place-prefab` | Instantiate a prefab under a guarded anchor |
| `add-toggle`, `add-fury-slider` | Add a Modular Avatar toggle, saving its target in the off state; add a VRCFury blendshape slider |
| `upload` | Live: build and upload through the SDK panel. Needs the owner's say-so |
| `invoke` | Run an already installed, trusted project editor helper on a generated draft; see below |

`invoke` lets personal scripts stay in the user's project while using the shared queue. `label` names
the fully qualified type and method; the method must be `public static string Method(GameObject avatar,
string argument)`. `previewLabel` supplies the argument. For example:

```json
{"command":"invoke","label":"MyProject.Tools.CheckDraft","previewLabel":"quick"}
```

The helper receives the selected avatar and returns a note. It owns validation, Undo, and saving;
`invoke` does not wrap it in a transaction or automatically save. Only run code you trust. Both live
and batch invocation require an avatar scene under `Assets/VRUnityGenerated/`.

`edit` takes `edits`, each with `path`, `expectedName`, and `kind`:

| Kind | Fields |
| --- | --- |
| `active` | `active` (the avatar root can't be disabled) |
| `scale`, `position`, `rotation` | `value`: local x/y/z (rotation in Euler degrees) |
| `blendshape` | `shape`, `weight` |
| `material` | `slot`, `material` (an existing asset path) |
| `remove-component` | See `AvatarAgent.cs` |

Paths are sibling-index paths from `inspect`, so duplicate names are unambiguous. They are tied to
that hierarchy, so inspect again after restructuring. `expectedName` must match. All edits are checked
before any apply, and a failed batch reverts. Edits mark the draft dirty and don't save it.

```json
{"command": "inspect", "scene": "Assets/Scenes/Main.unity"}
```

```json
{
  "command": "assemble",
  "scene": "Assets/Scenes/Main.unity",
  "outputScene": "Assets/VRUnityGenerated/NewOutfitDraft.unity",
  "outfitPrefab": "Assets/Vendor/Outfit/[MA] Outfit.prefab",
  "matchOutfitBoneScale": true,
  "disablePaths": []
}
```

`assemble` clones the whole customized avatar, then checks transforms, blendshape weights and
materials against the original and refuses missing scripts, meshes or materials.
`matchOutfitBoneScale` copies the base's bone scales onto the outfit. It doesn't guess new
proportions; positions, body masks and conflicting clothes are further explicit steps.

`preview` and `closeup` show authoring state: they do **not** run the SDK's build, so MA and VRCFury
haven't been applied. A good preview isn't a good build.

## Bundle size without uploading

`AvatarAgentSize.Run` is batch-only. With the project closed, run it with `-avatarScene` and a private
`-logFile`, using the project's Unity version and normal graphics arguments. It builds through the
SDK without uploading, measures the compressed bundle and an uncompressed recompression, then lists
the preprocessed avatar's dependency sizes in `[AvatarAgentSize]` log lines. It never saves the scene.
`-skipBuild` skips the bundle measurement and only estimates dependency sizes. Dependency memory
estimates are diagnostic; they are not the measured uncompressed bundle size or an upload validation.

## Taking in a package

```sh
uv run tools/inspect_avatar_package.py Outfit.zip /path/to/Project \
  --report /private/outfit-manifest.json \
  --stage /private/outfit-isolated.unitypackage \
  --remap-guid-collisions
```

It reads the archive without extracting arbitrary paths; rejects links, traversal, duplicates and
excessive sizes; and reports existing paths, GUID collisions and executable assets. Staging refuses
code and existing paths. Collisions get new IDs in the staged copy, because vendors do reuse GUIDs and
an import would otherwise silently replace an asset. Your download is unchanged.

Then run an `import` recipe with `scene`, `packagePath` and `packageManifest`. Treat a partial import
as a recovery job. Don't simply retry it.

## Headless checks

Each runs with `Unity -batchmode -projectPath <proj> -executeMethod <below> -logFile <log>`, with the
editor closed. Usage is at the top of each file. Lines in the log start with the class name.

| Method | Tells you |
| --- | --- |
| `AvatarAgentPerf.Stats` | Performance rank per category, as the SDK panel calculates it, for the scene and for a built copy |
| `AvatarAgentVerify.Toggle` | Which FX layers and clips animate a menu toggle's target, after a real build |
| `AvatarAgentSaved.Report` / `.Apply` | Which menu controls keep their value across worlds; mark them saved |
| `AvatarAgentDump.Run` | Plain hierarchy, components and shaders |
| `AvatarAgentBench.Run` | Runtime GPU and CPU cost in play mode; `-benchParam` also measures one bool-driven feature |
| `AvatarAgentOptimizeAudit` | Read-only geometry export, to help place mesh cutters |
| `AvatarAgentShaderCompile.Run` | Compile named shaders for Windows and fail on errors |

`AvatarAgentVerify` trusts its static layer-and-clip report. Its behavioural half always reports
"active" outside play mode, so ignore that half.

`AvatarAgentBench` paired-difference timings are stable between runs (about 0.3 ms), but it isn't the
VRChat client. Compare before and after on one machine. Don't read the numbers as absolute.

## Letting the agent see

| Tool | Shows | Editor |
| --- | --- | --- |
| `preview`, `closeup` recipes | Authoring state, from chosen angles (no build applied) | Either |
| `scene-view` recipe | Exactly what the user's Scene view shows, plus camera pose and selection | Open |
| `AvatarAgentCrossSection.Export` + `tools/plot_avatar_sections.py` | Slices anywhere through the posed meshes, with crossings marked, and depths and gaps in millimetres: proof of clipping or clearance that a render can't give. See [Check fit with cross-sections](#check-fit-with-cross-sections) | Closed |
| Tools > Avatar Agent > Cross Section | The same as a live window, with the plane drawn in the Scene view, and optional clipping. An optional "Compare with" object (say, an outfit before fitting) is sliced relative to its placement when chosen (its "home") and drawn in orange, so moving it afterwards shows as an offset ("Reset compare home" re-zeroes), and the same root-relative plane cuts both side by side, in the slice view and with Scene-view clipping (the clip shader switches to a second plane past the midpoint between them). "Align compare to avatar root" overlays them instead. One colour per target, or per mesh as an option. Scroll zooms the slice preview about the cursor, dragging pans, double-click resets. Renderer filters accept names or path prefixes. `AvatarCrossSectionWindow.OpenWith` opens it preset | Open |
| `AvatarAgentFirstPerson.Render` | Approximately what the wearer sees, on a built copy. `-back 0,2,4,6` compares view positions further back (see below) | Closed |
| Tools > Avatar Agent > Head Props | The wearer's view of the avatar in the scene, following along while you move something on the head (see below) | Open |
| `AgentNormalDebug.shader` | World normals (or tangents, with `_ShowTangent`) as colour. Assign it through a material with `closeup` to find seams and bad normals | Either |
| `optimize_avatar.py` renders and `compare_optimized.py` | Source and variant in 15 poses, with differences flagged | Closed |

Ask before taking a screenshot of the desktop: it captures everything else on screen, and these usually make
it unnecessary.

## Check fit with cross-sections

Do this without being asked whenever meshes sit on or near each other. Slice before the first change, to see the real
problem, and after each change, to see whether it helped. Look at the plot as well as the crossing counts.

With Unity closed on the project, from the agentic-unity folder:

```sh
uv run tools/unity_worker.py PROJECT run unity/avatar/AvatarAgentCrossSection.cs unity/avatar/AvatarMeshGeometry.cs \
  --call AvatarAgentCrossSection.Export -- -avatarScene Assets/VRUnityGenerated/Draft.unity -out /tmp/before.json -anchor Chest
uv run tools/plot_avatar_sections.py /tmp/before.json /tmp/before.png --pair Body:Shirt --radius 0.2 --depth Body:Shirt
```

With Unity open, write this to `Library/VRUnityAgent/CrossSections/request.json` in the project, then plot the
`before.json` that appears beside it (errors go to `error.txt`). Use a new label each time:

```json
{"command":"capture","label":"before","renderers":["Body","Shirt"],"hidden":["Coat"],"anchor":"Chest"}
```

Export (`-name` headless, or the same field in the request):

- `-anchor`: the Unity humanoid bone that coordinates are measured from (`Head` if left out). Pick the one nearest the problem.
- `-renderers`: only these meshes, by name or path. Left out, every visible mesh is taken.
- `-hidden`: also these switched-off meshes, such as clothes behind a menu toggle.

Plot. The export holds the whole meshes, so other slices need no new export:

- `--slices X=0,X=0.04,Y=-0.1`: where to cut, in metres from the anchor. X is across (a side view), Y is up, Z is forward. The
  default is X at 0 and ±4 cm, Z at 0 and ±5 cm, and Y at 5, 10 and 15 cm above the anchor.
- `--radius 0.2`: show and count only this many metres around the anchor. Without it a whole body fills the picture.
- `--pair A:B`: which meshes to check for crossings. Left out, all are checked against each other.
- `--depth A:B`: over the whole mesh, not only in the slices: how many of A's vertices are inside B, how deep and where, and the
  gap for the rest. For a body under a shirt, "inside" is right, and the vertices left outside are the ones poking through.
  Vertices nearest to an open edge of B, such as past a neck opening, are counted apart, as inside means nothing there.
- `--points hair.json`: draws, and measures with `--depth`, points or lines from a file. For things Unity has no usable mesh
  for, such as strand hair drawn by a shader. The format is in the tool's `--help`.

Limits:

- It shows the scene's current pose. A crossing that only happens in another pose won't show.
- Shader-drawn hair and other meshes that a shader moves are cut where their raw vertices are, which can be meaningless.
- No crossings isn't proof on its own: a mesh can be entirely inside another, or cross between two slices. Check the
  order of the lines in the plot, or use `--depth`.

## Things on the head, and the view position

VRChat hides the head and everything under it from the wearer. A `VRCHeadChop` entry brings single parts back.

**Tools > Avatar Agent > Head Props** (`AvatarAgentHeadProp.cs`): drop a prefab or scene object in, "Put on head", move it in the
Scene view and watch the wearer's view. Everything on the head is listed with a tick: seen by the wearer or not. All entries share
one component on "First Person Props", as VRChat allows 16 components of 32 entries. Headless, for an agent (nothing is
saved without `-save 1`):

```sh
uv run tools/unity_worker.py PROJECT run unity/avatar/AvatarAgentFirstPerson.cs unity/avatar/AvatarAgentHeadProp.cs \
  --call AvatarAgentHeadProp.Headless -- -avatarScene Assets/A.unity -prop "Assets/Bow.prefab" -position 0,1.4,0.1 -visible 1 -out /tmp/view.png
```

- A mesh skinned to the avatar's own head bone can't be kept this way; the tool warns. Modular Avatar's Visible Head Accessory
  splits such meshes.
- The preview shows the unbuilt avatar, toggles as they stand in the scene.

**View position:** in VRChat it is where the wearer's eyes are, often set at the surface of the face or in front of it. Hands near the face are
then beside or behind the camera. `AvatarAgentFirstPerson.Render ... -fovH 108 -fovV 96 -back 0,2,4,6` prints how much of a hand
on the nose, forehead, cheek, temple and so on is in view for each step back in centimetres, with the headset's total field of view, and writes a picture
of each. The price of moving it back: the avatar's face lies that much further in front of the wearer's own, so touching your own face is off by as much.
Try the result in a headset before settling on it. The Head Props window has the same as a slider.

## Upload

```sh
# A dry run builds and checks the login, then stops.
VRUNITY_UPLOAD_DRY=1 Unity -batchmode -force-vulkan -projectPath <proj> \
  -executeMethod AvatarAgentBatch.Upload -avatarScene Assets/....unity -logFile <log>
```

There is no `-quit`: it exits when finished, 0 on success. It needs graphics, since AAO refuses
`-nographics`. It runs the SDK's real export (with NDMF, MA and VRCFury) and uploads a new version of
the avatar its PipelineManager names, using the SDK's saved login. It never creates an avatar, and
leaves the name, image and settings alone. It skips the panel's own validation and size checks; the
server enforces limits.

**Headless builds aren't always 100% accurate.** If something looks or behaves wrong in VRChat, or before relying on an
important upload, build and publish from the editor's SDK panel to compare.

The first upload of an avatar has to be done in the GUI: the SDK panel has an agreement to accept. So a **new
variant must get a new slot**: clear the copied blueprint ID and publish it once yourself in the SDK panel.
Otherwise a clone overwrites the avatar it was cloned from.

## Adding operations

Implement them as editor operations against a clone, with a recipe and a report, so they work both
headless and live. Validate everything before applying, use one Undo group, and don't edit scene YAML
to guess file IDs.

## Fast headless runs

Starting Unity for each step (`-executeMethod`) costs 10 to 40 s of project loading every time, plus about 9 s of
domain reload whenever an editor script changed. Keep one editor warm instead and send it the work:

```sh
uv run tools/install_helpers.py PROJECT --kind avatar      # or --kind plain for a project without the VRChat SDK
uv run tools/unity_worker.py PROJECT run my/Check.cs my/Helper.cs --call MyCheck.Run -- -out /tmp/x -scene Assets/A.unity
```

- `run` compiles the listed files with Unity's own compiler against everything the project has (about 1 s, then
  cached) and loads the result into the warm editor. The files can live outside the project, so edits need no import
  and no domain reload. They may redefine types the project also has; theirs win.
- Before each `run` it imports what changed on disk (`sync`). Shader changes are picked up that way. Changed scripts
  inside the project still cost a domain reload; keep scripts you iterate on outside it.
- In the script: `AgentJob.Arg("-name")` reads the arguments after `--` (or Unity's command line when started the old
  way), `AgentJob.Exit(code)` ends the job (never `EditorApplication.Exit`, which ends the worker), and
  `AgentJob.Hold()` keeps the job open through play mode or async work until `Exit`. The symbol `AGENT_JOB` is defined,
  so one file can serve both ways.
- Each job starts from an empty scene with no undo history. Between stages of one job call `AgentJob.Clean()`.
- A job that a domain reload interrupts (changed scripts, or play mode with domain reload on) fails at once instead of
  hanging. Compile errors are reported, never old results.
- The worker ends itself after 45 idle minutes. `unity_worker.py PROJECT stop` ends it now; do that before the owner
  opens the project in the editor. Batch editors on other projects may run alongside.

Measured on one avatar project (2026-12-21, Linux): a render job 8 s cold, 1.5 s warm; a lab test 50 s cold,
12 s warm; build, check and play test of an avatar 69 s as one cold launch, about 45 s warm. Warm results were
pixel-identical to cold ones.

Slow runs on a busy machine: Unity may be running at a lower priority than a VR session, which is right while
the owner plays, but makes runs 3 to 7 times slower. Check `uptime` and `ps` before blaming the tools.
