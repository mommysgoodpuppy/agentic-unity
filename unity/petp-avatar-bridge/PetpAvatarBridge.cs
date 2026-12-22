using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

// Editor-only. Export evaluated geometry without changing import settings or saving the scene.
public static class PetpAvatarBridge
{
    [Serializable] class Snapshot {
        public int version = 1;
        public string unity = Application.unityVersion;
        public string blueprintId = "";
        public float[] ambientSH;
        public List<Bone> bones = new List<Bone>();
        public List<PhysBoneData> physBones = new List<PhysBoneData>();
        public List<PhysBoneColliderData> physBoneColliders = new List<PhysBoneColliderData>();
        public List<PetpDynamicsBridge.ConstraintData> constraints = new List<PetpDynamicsBridge.ConstraintData>();
        public List<PetpDynamicsBridge.ContactSenderData> contactSenders = new List<PetpDynamicsBridge.ContactSenderData>();
        public List<PetpDynamicsBridge.ContactReceiverData> contactReceivers = new List<PetpDynamicsBridge.ContactReceiverData>();
        public PetpAnimatorBridge.AnimatorIR animator;
        public List<Part> parts = new List<Part>();
        public List<Surface> materials = new List<Surface>();
        public List<Image> images = new List<Image>();
        // Beyond the plain preview, see PetpGpuBridge
        public List<PetpGpuBridge.RawMesh> rawMeshes;
        public List<PetpGpuBridge.RawTexture> rawTextures;
        public List<PetpGpuBridge.CameraData> cameras;
        public PetpGpuBridge.EnvironmentData environment;
    }
    [Serializable] class PhysBoneData {
        public string name, path; // of the bone it starts from
        public string component; // path of the object it sits on, which animations address
        public bool enabled = true;
        public int rootBone = -1;
        public int[] ignoreBones;
        public int[] colliders;
        public float[] endpointPosition;
        public float pull, spring, stiffness, gravity, gravityFalloff, immobile, radius;
        public int limitType;
        public float maxAngleX, maxAngleZ;
        public float[] limitRotation;
        public bool allowGrabbing;
    }
    [Serializable] class PhysBoneColliderData {
        public string name, path;
        public int bone = -1;
        public int shapeType;
        public float radius, height;
        public float[] position, rotation;
        public bool insideBounds;
    }
    [Serializable] class Bone {
        public string name, path, humanoid;
        public int parent = -1;
        public float[] position, rotation, scale;
    }
    [Serializable] class BlendShapeData {
        public string name;
        public float weight, frameWeight;
        public string indicesB64, deltaPosB64, deltaNormB64;
    }
    [Serializable] class SkinData {
        public int[] bones;
        public float[] bindposes;
        public string restPosB64, restNormB64, boneIdxB64, boneWtB64;
        public List<BlendShapeData> blendshapes = new List<BlendShapeData>();
    }
    [Serializable] class Part {
        public string path;
        public bool visible;
        public bool active = true;
        public bool enabled = true;
        public int bone = -1;
        public float[] matrix, positions, normals, uv, tangents, uv2;
        public SkinData skin;
        public int raw = -1, layer; // index into rawMeshes: the drawn mesh. positions and slots are then a coarse stand-in to pick and outline
        public float[] bounds;      // centre and size, object space, for camera culling
        public List<Slot> slots = new List<Slot>();
    }
    [Serializable] class Slot { public int material; public int[] indices; }
    [Serializable] class Surface {
        public string name, shader;
        public int queue;
        public string[] keywords;
        public List<Property> properties = new List<Property>();
    }
    [Serializable] class Property {
        public string name, type, texture;
        public bool gamma; // Unity hands it to the shader converted from sRGB to linear: colours without [HDR], and whatever is marked [Gamma]
        public float[] value;
        public string defaultTexture; public int image = -1, raw = -1; // raw: index into rawTextures
    }
    [Serializable] class Image { public int width, height, filter = 2, wrapU, wrapV, aniso = 1; public bool srgb = true, mips = true; public string rgba; }

    [MenuItem("Tools/PetPlay/Export selected avatar")]
    static void Selected() {
        var root = Selection.activeGameObject;
        if (!root) throw new InvalidOperationException("Select the avatar root");
        var path = EditorUtility.SaveFilePanel("Export preview", "", "avatar", "json");
        if (path.Length > 0) Export(root, path);
    }

    static float[] PackAmbientSH(SphericalHarmonicsL2 sh) {
        // Matches Unity's built-in unity_SHAr..SHC packing (7 x float4 = 28 floats).
        var a = new float[28];
        for (int c = 0; c < 3; c++) {
            a[c * 4 + 0] = sh[c, 3];
            a[c * 4 + 1] = sh[c, 1];
            a[c * 4 + 2] = sh[c, 2];
            a[c * 4 + 3] = sh[c, 0] - sh[c, 6];
            a[12 + c * 4 + 0] = sh[c, 4];
            a[12 + c * 4 + 1] = sh[c, 5];
            a[12 + c * 4 + 2] = sh[c, 6] * 3f;
            a[12 + c * 4 + 3] = sh[c, 7];
        }
        a[24] = sh[0, 8]; a[25] = sh[1, 8]; a[26] = sh[2, 8]; a[27] = 1f;
        return a;
    }

    static Image Capture(Texture2D source, int maxEdge) {
        var old = RenderTexture.active;
        bool srgb = source.isDataSRGB;
        // Only pictures shrink: those have mip levels. A texture without them may be data that a shader reads texel by texel.
        float scale = maxEdge > 0 && source.mipmapCount > 1 ? Mathf.Min(1f, (float)maxEdge / Mathf.Max(source.width,source.height)) : 1f;
        var rt = RenderTexture.GetTemporary(Mathf.Max(1,Mathf.RoundToInt(source.width*scale)),
            Mathf.Max(1,Mathf.RoundToInt(source.height*scale)), 0,
            RenderTextureFormat.ARGB32, srgb ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear);
        Texture2D copy = null;
        try {
            Graphics.Blit(source, rt);
            RenderTexture.active = rt;
            copy = new Texture2D(rt.width, rt.height, TextureFormat.RGBA32, false, !srgb);
            copy.ReadPixels(new Rect(0,0,rt.width,rt.height),0,0,false);
            return new Image { width = rt.width, height = rt.height, srgb = srgb, filter = (int)source.filterMode, wrapU = (int)source.wrapModeU,
                wrapV = (int)source.wrapModeV, aniso = source.anisoLevel, mips = source.mipmapCount > 1,
                rgba = Convert.ToBase64String(copy.GetRawTextureData()) };
        } finally {
            RenderTexture.active = old;
            RenderTexture.ReleaseTemporary(rt);
            if (copy) UnityEngine.Object.DestroyImmediate(copy);
        }
    }

    static string ToB64Float(float[] data) {
        var bytes = new byte[data.Length * 4];
        Buffer.BlockCopy(data, 0, bytes, 0, bytes.Length);
        return Convert.ToBase64String(bytes);
    }

    static string ToB64UShort(ushort[] data) {
        var bytes = new byte[data.Length * 2];
        Buffer.BlockCopy(data, 0, bytes, 0, bytes.Length);
        return Convert.ToBase64String(bytes);
    }

    static string ToB64Int(int[] data) {
        var bytes = new byte[data.Length * 4];
        Buffer.BlockCopy(data, 0, bytes, 0, bytes.Length);
        return Convert.ToBase64String(bytes);
    }

    static string ReadBlueprintId(GameObject root) {
        var pm = root.GetComponent("PipelineManager");
        if (!pm) return "";
        var f = pm.GetType().GetField("blueprintId");
        return (f?.GetValue(pm) as string) ?? "";
    }

    static bool IsEditorOnlyHierarchy(Transform t, Transform root) {
        while (t) {
            if (t.CompareTag("EditorOnly")) return true;
            if (t == root) break;
            t = t.parent;
        }
        return false;
    }

    public static void Export(GameObject root, string path, int maxEdge = 0, bool visibleOnly = false, bool programs = false, bool reuseShaders = false, Action<PetpGpuBridge.EnvironmentData> light = null) {
        var data = new Snapshot {
            blueprintId = ReadBlueprintId(root),
            ambientSH = PackAmbientSH(RenderSettings.ambientProbe),
        };
        var gpu = programs ? new PetpGpuBridge(path) : null;
        var rawMaterials = new HashSet<Material>();
        var materials = new Dictionary<Material,int>();
        var images = new Dictionary<Texture2D,int>();
        var boneMap = new Dictionary<Transform,int>();
        var humanoidMap = new Dictionary<Transform,string>();
        var anim = root.GetComponent<Animator>();
        if (anim && anim.isHuman) {
            foreach (HumanBodyBones hb in Enum.GetValues(typeof(HumanBodyBones))) {
                if (hb == HumanBodyBones.LastBone) continue;
                var bt = anim.GetBoneTransform(hb);
                if (bt && !humanoidMap.ContainsKey(bt)) humanoidMap[bt] = hb.ToString();
            }
        }
        int RegisterBone(Transform t) {
            if (!t) return -1;
            if (boneMap.TryGetValue(t, out int idx)) return idx;
            int parentIdx = (t == root.transform || !t.parent) ? -1 : RegisterBone(t.parent);
            idx = data.bones.Count;
            boneMap[t] = idx;
            var lp = t == root.transform ? Vector3.zero : t.localPosition;
            var lr = t == root.transform ? Quaternion.identity : t.localRotation;
            var ls = t == root.transform ? Vector3.one : t.localScale;
            humanoidMap.TryGetValue(t, out string hbName);
            data.bones.Add(new Bone {
                name = t.name,
                path = t == root.transform ? "" : AnimationUtility.CalculateTransformPath(t, root.transform),
                humanoid = hbName ?? "",
                parent = parentIdx,
                position = new[]{lp.x, lp.y, lp.z},
                rotation = new[]{lr.x, lr.y, lr.z, lr.w},
                scale = new[]{ls.x, ls.y, ls.z},
            });
            return idx;
        }
        RegisterBone(root.transform);
        foreach (var kv in humanoidMap) RegisterBone(kv.Key);
        int Register(Material mat) {
            if (!mat || !mat.shader) return -1;
            if (materials.TryGetValue(mat, out int index)) return index;
            index = materials.Count;
            materials.Add(mat,index);
            var shader = mat.shader;
            var surface = new Surface { name = mat.name, shader = shader.name,
                keywords = mat.shaderKeywords, queue = mat.renderQueue };
            data.materials.Add(surface);
            for (int i=0; i<shader.GetPropertyCount(); i++) {
                string key = shader.GetPropertyName(i);
                var type = shader.GetPropertyType(i);
                var flags = shader.GetPropertyFlags(i);
                var p = new Property { name = key, type = type.ToString(), gamma = QualitySettings.activeColorSpace == ColorSpace.Linear && ((flags & ShaderPropertyFlags.Gamma) != 0 || type == ShaderPropertyType.Color && (flags & ShaderPropertyFlags.HDR) == 0) };
                surface.properties.Add(p);
                switch(type) {
                    case ShaderPropertyType.Texture:
                        var tex = mat.GetTexture(key);
                        p.texture = tex ? tex.name : "";
                        var s = mat.GetTextureScale(key);
                        var o = mat.GetTextureOffset(key);
                        p.value = new[]{s.x,s.y,o.x,o.y};
                        p.defaultTexture = shader.GetPropertyTextureDefaultName(i);
                        if (programs && tex && !PetpGpuBridge.IsPlain(tex)) p.raw = gpu.Texture(tex);
                        else if ((programs || key == "_MainTex") && tex is Texture2D t) {
                            if (!images.TryGetValue(t,out int id)) {
                                id = images.Count;
                                data.images.Add(Capture(t,maxEdge));
                                images.Add(t,id);
                            }
                            p.image = id;
                        }
                        break;
                    case ShaderPropertyType.Color:
                    case ShaderPropertyType.Vector:
                        Vector4 v = type == ShaderPropertyType.Color ? (Vector4)mat.GetColor(key) : mat.GetVector(key);
                        p.value = new[]{v.x,v.y,v.z,v.w};
                        break;
                    case ShaderPropertyType.Int: p.value = new[]{(float)mat.GetInteger(key)}; break;
                    default: p.value = new[]{mat.GetFloat(key)}; break;
                }
            }
            if (programs) {
                var passes = ShaderUtil.GetShaderData(shader).ActiveSubshader;
                var lmTag = new ShaderTagId("LightMode");
                for(int j=0;j<passes.PassCount;j++){
                    var glPath = path+"."+index+"."+j+".gl.json";
                    var pass = passes.GetPass(j);
                    var lm = pass.FindTagValue(lmTag).name ?? "";
                    // Which passes a camera draws goes by LightMode alone. ForwardAdd, shadows, deferred and baking are not replayed.
                    bool forward = lm.Equals("ForwardBase", StringComparison.OrdinalIgnoreCase);
                    bool always = lm.Length == 0 || lm.Equals("Always", StringComparison.OrdinalIgnoreCase) || lm.Equals("Vertex", StringComparison.OrdinalIgnoreCase);
                    if (pass.IsGrabPass || !forward && !always) { File.Delete(glPath); continue; }
                    try {
                        PetpShaderBridge.ProgramData old = null;
                        if (reuseShaders && File.Exists(glPath)) try { old = JsonUtility.FromJson<PetpShaderBridge.ProgramData>(File.ReadAllText(glPath)); } catch (Exception) { }
                        var built = PetpShaderBridge.Build(mat, j, old, "DIRECTIONAL", "LIGHTPROBE_SH");
                        if (PetpShaderBridge.NeedsRawMesh(built)) rawMaterials.Add(mat);
                        File.WriteAllText(glPath, PetpJson.ToJson(built));
                    } catch(Exception e){ File.Delete(glPath); Debug.LogWarning("PetPlay pass unavailable "+index+" "+mat.name+" "+pass.Name+": "+e.Message);}
                }
                for (int j=passes.PassCount;File.Exists(path+"."+index+"."+j+".gl.json");j++) File.Delete(path+"."+index+"."+j+".gl.json");
            }
            return index;
        }
        float[] F16(Matrix4x4 x) => Enumerable.Range(0,16).Select(i=>x[i]).ToArray();
        // A mesh drawn from its own buffers. A rigid one follows its transform like any part. A skinned one is posed by its "probes": four points a bone
        // (origin and the ends of the axes) that the ordinary skinning moves; the renderer reads each bone's matrix off them. The last four are the object matrix.
        // One more point per blendshape sits at the object's origin and is moved along x by its shape: how far is the shape's weight.
        Part RawPart(Renderer r, Mesh mesh) {
            var sk = r as SkinnedMeshRenderer; bool skinned = sk && sk.bones.Length > 0 && mesh.bindposes.Length == sk.bones.Length && mesh.boneWeights.Length == mesh.vertexCount;
            var toRoot = root.transform.worldToLocalMatrix; var b = sk ? sk.localBounds : mesh.bounds;
            var part = new Part { path = AnimationUtility.CalculateTransformPath(r.transform, root.transform), visible = r.enabled && r.gameObject.activeInHierarchy, active = r.gameObject.activeInHierarchy,
                enabled = r.enabled, layer = r.gameObject.layer, bone = RegisterBone(r.transform), raw = gpu.Mesh(mesh, skinned), bounds = new[]{b.center.x,b.center.y,b.center.z,b.size.x,b.size.y,b.size.z},
                normals = new float[0], uv = new float[0], uv2 = new float[0], tangents = new float[0] };
            var v = mesh.vertices; var pos = new List<Vector3>(); var bones = new List<int>(); var bind = new List<Matrix4x4>(); var weights = new List<BoneWeight>(); var objNow = Matrix4x4.identity; var shapes = gpu.meshes[part.raw].shapes; float W(int i) => sk.GetBlendShapeWeight(mesh.GetBlendShapeIndex(shapes[i].name));
            if (skinned) {
                // Unity's object matrix of a skinned renderer: the root bone without its scale
                var rb = sk.rootBone ? sk.rootBone : sk.transform; var obj = Matrix4x4.TRS(rb.position, rb.rotation, Vector3.one); objNow = obj; // (sk.localToWorldMatrix is still the renderer's own transform in the editor)
                for (int i=0;i<sk.bones.Length;i++) { bones.Add(sk.bones[i] ? RegisterBone(sk.bones[i]) : 0); bind.Add(sk.bones[i] ? mesh.bindposes[i] : Matrix4x4.zero); }
                bones.Add(RegisterBone(rb)); bind.Add(rb.worldToLocalMatrix * obj);
                for (int i=0;i<bones.Count;i++) foreach (var q in new[]{Vector3.zero,Vector3.right,Vector3.up,Vector3.forward}) { pos.Add(q); weights.Add(new BoneWeight{boneIndex0=i,weight0=1}); }
                foreach (var s in shapes) { pos.Add(Vector3.zero); weights.Add(new BoneWeight{boneIndex0=bones.Count-1,weight0=1}); }
            }
            // stand-in triangles, thinned to about a thousand
            var perSlot = new List<int[]>(); var remap = new Dictionary<int,int>(); var w = skinned ? mesh.boneWeights : null; bool screen = mesh.bounds.size.sqrMagnitude < 1e-10f;
            for (int s=0;s<mesh.subMeshCount;s++) {
                var ix = mesh.GetIndices(s); int per = mesh.GetTopology(s) == MeshTopology.Quads ? 4 : mesh.GetTopology(s) == MeshTopology.Triangles ? 3 : 0; var o = new List<int>();
                int V(int i) { if (!remap.TryGetValue(i, out int k)) { k = remap[i] = pos.Count; pos.Add(v[i]); weights.Add(w != null ? w[i] : new BoneWeight()); } return k; }
                if (s == 0 && per > 0 && !screen) { int step = Mathf.Max(1, ix.Length / per / 1000); for (int f=0; f+per<=ix.Length; f+=per*step) { o.AddRange(new[]{V(ix[f]),V(ix[f+1]),V(ix[f+2])}); if (per==4) o.AddRange(new[]{V(ix[f]),V(ix[f+2]),V(ix[f+3])}); } }
                if (o.Count == 0) { int k = pos.Count == 0 ? V(0) : 0; o.AddRange(new[]{k,k,k}); } // every slot needs a triangle to exist in the scene
                perSlot.Add(o.ToArray());
            }
            if (skinned) {
                part.skin = new SkinData { bones = bones.ToArray(), bindposes = bind.SelectMany(F16).ToArray(), restPosB64 = ToB64Float(pos.SelectMany(x=>new[]{x.x,x.y,x.z}).ToArray()), restNormB64 = "",
                    boneIdxB64 = ToB64UShort(weights.SelectMany(x=>new[]{(ushort)x.boneIndex0,(ushort)x.boneIndex1,(ushort)x.boneIndex2,(ushort)x.boneIndex3}).ToArray()),
                    boneWtB64 = ToB64Float(weights.SelectMany(x=>new[]{x.weight0,x.weight1,x.weight2,x.weight3}).ToArray()) };
                int shapeAt = bones.Count * 4;
                for (int i=0;i<shapes.Count;i++) part.skin.blendshapes.Add(new BlendShapeData { name = shapes[i].name, weight = W(i), frameWeight = shapes[i].frameWeight, indicesB64 = ToB64Int(new[]{shapeAt+i}), deltaPosB64 = ToB64Float(new[]{1f,0,0}), deltaNormB64 = ToB64Float(new float[3]) });
                var now = new Matrix4x4[bones.Count]; for (int i=0;i<now.Length;i++) now[i] = toRoot * (i < sk.bones.Length ? (sk.bones[i] ? sk.bones[i].localToWorldMatrix * bind[i] : Matrix4x4.zero) : objNow);
                part.matrix = F16(Matrix4x4.identity);
                part.positions = pos.SelectMany((x,i) => { if (i >= shapeAt && i < shapeAt + shapes.Count) x.x = W(i - shapeAt) / shapes[i - shapeAt].frameWeight; var y = Vector3.zero; var q = weights[i]; void A(int bi, float bw) { if (bw > 0) y += now[bi].MultiplyPoint3x4(x) * bw; } A(q.boneIndex0,q.weight0); A(q.boneIndex1,q.weight1); A(q.boneIndex2,q.weight2); A(q.boneIndex3,q.weight3); return new[]{y.x,y.y,y.z}; }).ToArray();
            } else { part.matrix = F16(toRoot * r.transform.localToWorldMatrix); part.positions = pos.SelectMany(x=>new[]{x.x,x.y,x.z}).ToArray(); }
            for (int i=0;i<perSlot.Count;i++) part.slots.Add(new Slot { material = i<r.sharedMaterials.Length ? Register(r.sharedMaterials[i]) : -1, indices = perSlot[i] });
            return part;
        }
        foreach (var r in root.GetComponentsInChildren<Renderer>(true)) {
            if (IsEditorOnlyHierarchy(r.transform, root.transform)) continue;
            if (visibleOnly && (!r.enabled || !r.gameObject.activeInHierarchy)) continue;
            Mesh baked = null;
            try {
                Mesh mesh;
                if (r is SkinnedMeshRenderer sk && sk.sharedMesh) {
                    baked = mesh = new Mesh();
                    sk.BakeMesh(mesh,false);
                } else if (r is MeshRenderer) mesh = r.GetComponent<MeshFilter>()?.sharedMesh;
                else continue;
                if (!mesh) continue;
                var shown = r is SkinnedMeshRenderer sr0 ? sr0.sharedMesh : mesh;
                if (programs) {
                    foreach (var mt in r.sharedMaterials) Register(mt);
                    if (PetpGpuBridge.NeedsRaw(r, shown, rawMaterials.Contains)) { data.parts.Add(RawPart(r, shown)); continue; }
                }
                // BakeMesh(false) returns scale-compensated skinned geometry in
                // world units. Applying the renderer scale again displaces accessories.
                var localToWorld = baked
                    ? Matrix4x4.TRS(r.transform.position, r.transform.rotation, Vector3.one)
                    : r.transform.localToWorldMatrix;
                var m = root.transform.worldToLocalMatrix * localToWorld;
                // Some optimized skinned meshes bake collapsed vertices to NaN.
                // Keep indices stable but exclude faces that cannot be rasterized.
                var vertices = mesh.vertices;
                var invalid = new HashSet<int>();
                for (int i=0; i<vertices.Length; i++) {
                    var v = vertices[i];
                    if (float.IsFinite(v.x) && float.IsFinite(v.y) && float.IsFinite(v.z)) continue;
                    invalid.Add(i);
                    vertices[i] = Vector3.zero;
                }
                var part = new Part {
                    path = AnimationUtility.CalculateTransformPath(r.transform,root.transform),
                    visible = r.enabled && r.gameObject.activeInHierarchy,
                    active = r.gameObject.activeInHierarchy,
                    enabled = r.enabled,
                    layer = r.gameObject.layer,
                    bone = RegisterBone(r.transform),
                    matrix = Enumerable.Range(0,16).Select(i=>m[i]).ToArray(),
                    positions = vertices.SelectMany(v=>new[]{v.x,v.y,v.z}).ToArray(),
                    normals = mesh.normals.SelectMany(v=>new[]{v.x,v.y,v.z}).ToArray(),
                    tangents = mesh.tangents.SelectMany(v=>new[]{v.x,v.y,v.z,v.w}).ToArray(),
                    uv2 = mesh.uv2.SelectMany(v=>new[]{v.x,v.y}).ToArray(),
                    uv = mesh.uv.SelectMany(v=>new[]{v.x,v.y}).ToArray()
                };
                if (r is SkinnedMeshRenderer skRig && skRig.sharedMesh) {
                    var sm = skRig.sharedMesh;
                    var sBones = skRig.bones;
                    var bp = sm.bindposes;
                    var bw = sm.boneWeights;
                    int vc = sm.vertexCount;
                    if (sBones != null && sBones.Length > 0 && bp.Length == sBones.Length && bw.Length == vc) {
                        var rv = sm.vertices;
                        var rn = sm.normals;
                        var rpArr = new float[vc * 3];
                        var rnArr = new float[vc * 3];
                        var biArr = new ushort[vc * 4];
                        var bwArr = new float[vc * 4];
                        for (int vi = 0; vi < vc; vi++) {
                            rpArr[vi*3] = rv[vi].x; rpArr[vi*3+1] = rv[vi].y; rpArr[vi*3+2] = rv[vi].z;
                            if (rn.Length == vc) {
                                rnArr[vi*3] = rn[vi].x; rnArr[vi*3+1] = rn[vi].y; rnArr[vi*3+2] = rn[vi].z;
                            }
                            biArr[vi*4] = (ushort)bw[vi].boneIndex0; biArr[vi*4+1] = (ushort)bw[vi].boneIndex1;
                            biArr[vi*4+2] = (ushort)bw[vi].boneIndex2; biArr[vi*4+3] = (ushort)bw[vi].boneIndex3;
                            bwArr[vi*4] = bw[vi].weight0; bwArr[vi*4+1] = bw[vi].weight1;
                            bwArr[vi*4+2] = bw[vi].weight2; bwArr[vi*4+3] = bw[vi].weight3;
                        }
                        var skin = new SkinData {
                            bones = sBones.Select(RegisterBone).ToArray(),
                            bindposes = bp.SelectMany(bm => Enumerable.Range(0, 16).Select(k => bm[k])).ToArray(),
                            restPosB64 = ToB64Float(rpArr),
                            restNormB64 = ToB64Float(rnArr),
                            boneIdxB64 = ToB64UShort(biArr),
                            boneWtB64 = ToB64Float(bwArr),
                        };
                        var dv = new Vector3[vc];
                        var dn = new Vector3[vc];
                        for (int si = 0; si < sm.blendShapeCount; si++) {
                            int fc = sm.GetBlendShapeFrameCount(si);
                            if (fc <= 0) continue;
                            float fw = sm.GetBlendShapeFrameWeight(si, fc - 1);
                            sm.GetBlendShapeFrameVertices(si, fc - 1, dv, dn, null);
                            var idxs = new List<int>();
                            var dpos = new List<float>();
                            var dnorm = new List<float>();
                            for (int vi = 0; vi < vc; vi++) {
                                if (dv[vi].sqrMagnitude > 1e-12f || dn[vi].sqrMagnitude > 1e-12f) {
                                    idxs.Add(vi);
                                    dpos.Add(dv[vi].x); dpos.Add(dv[vi].y); dpos.Add(dv[vi].z);
                                    dnorm.Add(dn[vi].x); dnorm.Add(dn[vi].y); dnorm.Add(dn[vi].z);
                                }
                            }
                            if (idxs.Count == 0) continue;
                            skin.blendshapes.Add(new BlendShapeData {
                                name = sm.GetBlendShapeName(si),
                                weight = skRig.GetBlendShapeWeight(si),
                                frameWeight = fw != 0f ? fw : 100f,
                                indicesB64 = ToB64Int(idxs.ToArray()),
                                deltaPosB64 = ToB64Float(dpos.ToArray()),
                                deltaNormB64 = ToB64Float(dnorm.ToArray()),
                            });
                        }
                        part.skin = skin;
                    }
                }
                var mats = r.sharedMaterials;
                for (int i=0;i<mesh.subMeshCount;i++) {
                    if (mesh.GetTopology(i)!=MeshTopology.Triangles) throw new NotSupportedException(part.path);
                    var indices = mesh.GetTriangles(i);
                    if (invalid.Count != 0) {
                        int count = 0;
                        for (int j=0; j<indices.Length; j+=3) {
                            if (invalid.Contains(indices[j]) || invalid.Contains(indices[j+1]) || invalid.Contains(indices[j+2])) continue;
                            for (int k=0;k<3;k++) indices[count++] = indices[j+k];
                        }
                        if (count != indices.Length) Debug.LogWarning("PetPlay omitted " + (indices.Length-count)/3 + " invalid triangles from " + part.path);
                        Array.Resize(ref indices,count);
                    }
                    part.slots.Add(new Slot { material = i<mats.Length ? Register(mats[i]) : -1,
                        indices = indices });
                }
                data.parts.Add(part);
            } finally { if (baked) UnityEngine.Object.DestroyImmediate(baked); }
        }
        if (data.parts.Count==0) throw new InvalidOperationException("No meshes");
        // Export VRCPhysBoneCollider and VRCPhysBone via reflection (no hard VRC Dynamics compile dep).
        var colliderMap = new Dictionary<Component, int>();
        foreach (var comp in root.GetComponentsInChildren<Component>(true)) {
            if (!comp) continue;
            var tn = comp.GetType().Name;
            if (tn != "VRCPhysBoneCollider") continue;
            if (visibleOnly && !comp.gameObject.activeInHierarchy) continue;
            var t = comp.GetType();
            object Field(string n) => t.GetField(n)?.GetValue(comp);
            var rootTr = Field("rootTransform") as Transform ?? comp.transform;
            int idx = data.physBoneColliders.Count;
            colliderMap[comp] = idx;
            var pos = Field("position") is Vector3 vp ? vp : Vector3.zero;
            var rot = Field("rotation") is Quaternion vq ? vq : Quaternion.identity;
            data.physBoneColliders.Add(new PhysBoneColliderData {
                name = comp.gameObject.name,
                path = AnimationUtility.CalculateTransformPath(comp.transform, root.transform),
                bone = RegisterBone(rootTr),
                shapeType = Field("shapeType") != null ? Convert.ToInt32(Field("shapeType")) : 0,
                radius = Field("radius") is float rf ? rf : 0.05f,
                height = Field("height") is float hf ? hf : 0f,
                position = new[]{pos.x, pos.y, pos.z},
                rotation = new[]{rot.x, rot.y, rot.z, rot.w},
                insideBounds = Field("insideBounds") is bool ib && ib,
            });
        }
        foreach (var comp in root.GetComponentsInChildren<Component>(true)) {
            if (!comp) continue;
            if (comp.GetType().Name != "VRCPhysBone") continue;
            if (visibleOnly && (!comp.gameObject.activeInHierarchy || (comp is Behaviour bh && !bh.enabled))) continue;
            var t = comp.GetType();
            object Field(string n) => t.GetField(n)?.GetValue(comp);
            var rootTr = Field("rootTransform") as Transform ?? comp.transform;
            // Ensure all child transforms under rootTr are registered in data.bones so chains are complete.
            void RegisterSubtree(Transform tr) {
                RegisterBone(tr);
                for (int ci = 0; ci < tr.childCount; ci++) RegisterSubtree(tr.GetChild(ci));
            }
            RegisterSubtree(rootTr);
            var ignores = new List<int>();
            if (Field("ignoreTransforms") is System.Collections.IEnumerable igList) {
                foreach (var item in igList) if (item is Transform it) ignores.Add(RegisterBone(it));
            }
            var cols = new List<int>();
            if (Field("colliders") is System.Collections.IEnumerable colList) {
                foreach (var item in colList) if (item is Component cc && colliderMap.TryGetValue(cc, out int ci)) cols.Add(ci);
            }
            var ep = Field("endpointPosition") is Vector3 epv ? epv : Vector3.zero;
            var lr = Field("limitRotation") is Vector3 lrv ? lrv : Vector3.zero;
            var allowGrabObj = Field("allowGrabbing");
            bool allowGrab = allowGrabObj is bool ab ? ab : (allowGrabObj != null && Convert.ToInt32(allowGrabObj) != 0);
            data.physBones.Add(new PhysBoneData {
                name = rootTr.name,
                path = AnimationUtility.CalculateTransformPath(rootTr, root.transform),
                component = AnimationUtility.CalculateTransformPath(comp.transform, root.transform),
                enabled = !(comp is Behaviour own) || own.enabled,
                rootBone = RegisterBone(rootTr),
                ignoreBones = ignores.ToArray(),
                colliders = cols.ToArray(),
                endpointPosition = new[]{ep.x, ep.y, ep.z},
                pull = Field("pull") is float pf ? pf : 0.2f,
                spring = Field("spring") is float spf ? spf : 0.2f,
                stiffness = Field("stiffness") is float stf ? stf : 0.2f,
                gravity = Field("gravity") is float gf ? gf : 0f,
                gravityFalloff = Field("gravityFalloff") is float gff ? gff : 0f,
                immobile = Field("immobile") is float imf ? imf : 0f,
                radius = Field("radius") is float radf ? radf : 0f,
                limitType = Field("limitType") != null ? Convert.ToInt32(Field("limitType")) : 0,
                maxAngleX = Field("maxAngleX") is float ax ? ax : 45f,
                maxAngleZ = Field("maxAngleZ") is float az ? az : 45f,
                limitRotation = new[]{lr.x, lr.y, lr.z},
                allowGrabbing = allowGrab,
            });
        }
        if (gpu != null) {
            data.cameras = gpu.Cameras(root, RegisterBone); data.environment = gpu.Environment(); light?.Invoke(data.environment);
            data.rawMeshes = gpu.meshes; data.rawTextures = gpu.textures;
        }
        PetpDynamicsBridge.Export(root, RegisterBone, data.constraints, data.contactSenders, data.contactReceivers);
        data.animator = PetpAnimatorBridge.Export(root);
        string temp = path+"."+Guid.NewGuid()+".tmp";
        try {
            File.WriteAllText(temp,PetpJson.ToJson(data));
            if (File.Exists(path)) File.Replace(temp,path,null);
            else File.Move(temp,path);
        } finally { File.Delete(temp); }
    }
}
