# petp-avatar-bridge

Optional read-only Editor exporter for petp-avatar-runtime. Copy PetpAvatarBridge.cs, PetpGpuBridge.cs, PetpShaderBridge.cs and PetpJson.cs with the Animator and Dynamics bridges into an Editor folder; `tools/bridge.ts sync` of the runtime loads them without copying. Select a root in the active scene and use Tools > PetPlay > Export selected avatar. Choose a private JSON file outside Assets. Automation can call PetpAvatarBridge.Export(root, absolutePath). Use a graphics device for texture readback.

Exports the current pose and material metadata, including inactive children. No SDK preprocessing, asset installation, scene saving or uploading. Start small. Mesh arrays and base textures are held in memory during serialization. Do not share exports without rights to all included data.

For a synthetic test in a disposable project with lilToon, copy Smoke.cs.example as Assets/Editor/Smoke.cs alongside the exporter. Run Unity with -batchmode -quit -projectPath PROJECT -executeMethod Smoke.Run -logFile LOG. Check the log and PROJECT/smoke.json, then run the runtime repository's integration test. Tested on Unity 2022.3.22f1 Vulkan with lilToon 2.4.1 shader files. This tests serialization and loading, not rendered fidelity.

## Planned runtime role

The bridge can also serve as a live Unity backend. Prefer executing an operation in Unity whenever the full round trip meets its interaction deadline. Candidate results include evaluated pose and material changes, rendered views with original shaders, and processed meshes. Measure warm request-to-display latency in PetPlay before implementing equivalent behavior elsewhere. The current exporter has no live request channel.

## Optional GLCore program export

PetpShaderBridge.cs exports a specific material pass separately from the geometry snapshot. Call PetpShaderBridge.Export(material, passIndex, path, "DIRECTIONAL") with appropriate lighting keywords. The combined source is private asset data. This targets Unity 2022.3 Linux GLCore passes, all five stages. Render state is exported too, through UsePass. Driver compatibility is not guaranteed.

For the matching runtime GPU test copy Reference.cs.example as Reference.cs alongside both bridge scripts in a disposable gamma project with lilToon 2.4.1. Run Reference.Run with a graphics device from the project directory. It writes emission, tiled and lit directories with reference images, geometry and shader programs. Tested with Unity 2022.3.22f1 Vulkan and the sibling runtime's tools/verify.sh.

For smaller live previews call PetpAvatarBridge.Export(root, path, maxEdge: 512, visibleOnly: true). This preserves aspect ratio and skips disabled or inactive renderers. The exporter logs and omits triangles referencing nonfinite baked positions, replacing the invalid positions with zero to keep JSON valid. The source mesh stays untouched. This does not repair other malformed attributes.

## Static appearance reference

Install PetpReferenceViews.cs with the exporter only for a dedicated, one-shot batch job with graphics. Call PetpReferenceViews.Capture(copy, outputDirectory) on a disposable preprocessed copy at the scene root with feet near local zero. It repositions the copy, disables other renderers and lights, and sets a directional key and Unity's built-in sky. Exit without saving. Do not use this helper in a persistent editor or warm worker. The 1024-square views and after.json feed petp-avatar-runtime/tools/bake.ts. Camera heights and extents target an approximately 1.6 m character. The two check views are held out. The scaled skinned attachment fix was verified in this workflow with Unity 2022.3.22f1 Vulkan.

## Avatars with their own cameras

PetpGpuBridge.cs exports what a plain mesh and base texture cannot carry: vertex buffers with all UV sets and any topology, blendshapes, float, 3D and render textures, the avatar's cameras, and the sky reflection. PetpReferenceViews.CaptureLive(copy, directory) renders the reference pictures for it, with the cameras running, also in a warm worker. The runtime repository's markdown/strand-hair.md describes the whole path and its limits.
