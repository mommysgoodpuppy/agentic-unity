using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

// What the plain snapshot cannot carry: meshes that are not lists of triangles with two UV sets, textures that are
// not 8-bit colour, render textures, and the avatar's own cameras. Binary data goes beside the snapshot, in
// <snapshot>.raw/, one file per mesh or texture. Read by petp-avatar-runtime/tools/programs.ts.
public class PetpGpuBridge
{
    [Serializable] public class Stream { public string name; public int dim, offset; }
    [Serializable] public class Submesh { public int topology, first, count; } // MeshTopology
    [Serializable] public class Shape { public string name; public float frameWeight; public int first, count; } // blendshape: count vertices from entry `first`
    [Serializable] public class RawMesh
    {
        public string name, file, shapeFile; // shapeFile: every shape's vertex numbers, then position, normal and tangent offsets, 3 floats each
        public List<Shape> shapes = new List<Shape>();
        public int vertexCount, indexOffset;
        public List<Stream> streams = new List<Stream>();
        public List<Submesh> submeshes = new List<Submesh>();
        public int bones; // skinning matrices, 0 for a rigid mesh. One more probe follows for the object matrix.
    }
    [Serializable] public class RawTexture
    {
        public string name, dim, format, file; // dim: 2D, 3D, Cube, RT. format: GraphicsFormat
        public int width, height, depth = 1, mips = 1, filter, wrapU, wrapV, wrapW, aniso, depthBits, msaa = 1;
        public bool srgb, autoMips;
        public string defaultName = "";
    }
    [Serializable] public class CameraData
    {
        public string path;
        public int bone = -1, target = -1, clearFlags, cullingMask, renderingPath, order;
        public bool active; public bool enabled, orthographic, forceIntoTexture;
        public float depth, orthographicSize, fieldOfView, near, far, aspect;
        public float[] matrix, background, rect; // background is linear
    }
    [Serializable] public class EnvironmentData
    {
        public int specCube = -1;
        public float[] specHDR, lightDirection, lightColor; // set by callers that export a lit scene
        public string colorSpace;
    }

    readonly string dir;
    readonly Dictionary<Texture, int> textureIds = new Dictionary<Texture, int>();
    public readonly List<RawTexture> textures = new List<RawTexture>();
    public readonly List<RawMesh> meshes = new List<RawMesh>();

    public PetpGpuBridge(string snapshotPath)
    {
        dir = snapshotPath + ".raw";
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.CreateDirectory(dir);
    }

    static byte[] Bytes<T>(T[] a) where T : struct
    {
        var h = System.Runtime.InteropServices.GCHandle.Alloc(a, System.Runtime.InteropServices.GCHandleType.Pinned);
        try
        {
            var o = new byte[a.Length * System.Runtime.InteropServices.Marshal.SizeOf(typeof(T))];
            System.Runtime.InteropServices.Marshal.Copy(h.AddrOfPinnedObject(), o, 0, o.Length);
            return o;
        }
        finally { h.Free(); }
    }

    // ---- textures

    public static bool IsPlain(Texture t) // the snapshot's own 8-bit capture is good enough
    {
        if (!(t is Texture2D t2)) return false;
        if (GraphicsFormatUtility.IsCompressedFormat(t2.graphicsFormat)) return true;
        return GraphicsFormatUtility.GetComponentCount(t2.graphicsFormat) >= 3 && GraphicsFormatUtility.IsNormFormat(t2.graphicsFormat)
            && GraphicsFormatUtility.GetBlockSize(t2.graphicsFormat) <= 4;
    }

    public int Texture(Texture t)
    {
        if (!t) return -1;
        if (textureIds.TryGetValue(t, out int id)) return id;
        var r = new RawTexture
        {
            name = t.name, width = t.width, height = t.height, format = t.graphicsFormat.ToString(), srgb = t.isDataSRGB, filter = (int)t.filterMode,
            wrapU = (int)t.wrapModeU, wrapV = (int)t.wrapModeV, wrapW = (int)t.wrapModeW, aniso = t.anisoLevel, autoMips = t.mipmapCount > 1
        };
        if (t is RenderTexture rt)
        {
            r.dim = "RT"; r.depthBits = rt.depth; r.msaa = Mathf.Max(1, rt.antiAliasing); r.autoMips = rt.useMipMap; r.srgb = rt.sRGB; r.depth = rt.volumeDepth;
            if (rt.dimension != TextureDimension.Tex2D) { Debug.LogWarning("PetPlay: only 2D render textures are replayed: " + t.name); return textureIds[t] = -1; }
        }
        else
        {
            byte[] data;
            if (t is Texture2D t2) { r.dim = "2D"; data = Read(t2, ref r); }
            else if (t is Texture3D t3) { r.dim = "3D"; r.depth = t3.depth; data = t3.isReadable ? t3.GetPixelData<byte>(0).ToArray() : Readback(t, 0, 0, t3.depth, null); }
            else if (t is Cubemap || t.dimension == TextureDimension.Cube)
            {
                r.dim = "Cube"; r.format = GraphicsFormat.R16G16B16A16_SFloat.ToString(); r.mips = t.mipmapCount; r.srgb = false; r.autoMips = false;
                data = ReadCube(t, r.mips);
            }
            else { Debug.LogWarning("PetPlay: texture kind not exported: " + t.name + " " + t.dimension); return textureIds[t] = -1; }
            if (data == null) { Debug.LogWarning("PetPlay: could not read texture " + t.name + " " + t.graphicsFormat); return textureIds[t] = -1; }
            r.file = "t" + textures.Count + ".bin";
            File.WriteAllBytes(Path.Combine(dir, r.file), data);
        }
        textures.Add(r);
        return textureIds[t] = textures.Count - 1;
    }

    static byte[] Readback(Texture t, int mip, int z, int depth, TextureFormat? to)
    {
        int w = Mathf.Max(1, t.width >> mip), h = Mathf.Max(1, t.height >> mip);
        var q = to.HasValue ? AsyncGPUReadback.Request(t, mip, 0, w, 0, h, z, depth, to.Value) : AsyncGPUReadback.Request(t, mip, 0, w, 0, h, z, depth, t.graphicsFormat);
        q.WaitForCompletion();
        if (q.hasError) return null;
        return Enumerable.Range(0, q.layerCount).SelectMany(l => q.GetData<byte>(l).ToArray()).ToArray();
    }

    static byte[] Read(Texture2D t, ref RawTexture r)
    {
        if (!GraphicsFormatUtility.IsCompressedFormat(t.graphicsFormat))
        {
            if (t.isReadable) return t.GetPixelData<byte>(0).ToArray();
            var raw = Readback(t, 0, 0, 1, null);
            if (raw != null) return raw;
        }
        // compressed: decoded by the GPU, in half floats when the format has more than 8 bits
        bool wide = GraphicsFormatUtility.IsHDRFormat(t.graphicsFormat);
        var old = RenderTexture.active;
        var rt = RenderTexture.GetTemporary(t.width, t.height, 0, wide ? RenderTextureFormat.ARGBHalf : RenderTextureFormat.ARGB32, t.isDataSRGB && !wide ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear);
        try { Graphics.Blit(t, rt); r.format = rt.graphicsFormat.ToString(); r.srgb = t.isDataSRGB && !wide; return Readback(rt, 0, 0, 1, null); }
        finally { RenderTexture.active = old; RenderTexture.ReleaseTemporary(rt); }
    }

    static byte[] ReadCube(Texture t, int mips)
    {
        var o = new MemoryStream();
        for (int m = 0; m < mips; m++) for (int f = 0; f < 6; f++)
        {
            byte[] b = null;
            if (t is Cubemap c && c.isReadable)
            {
                var px = c.GetPixels((CubemapFace)f, m); // linear or encoded as stored; the HDR decode values say how to read it
                var h = new ushort[px.Length * 4];
                for (int i = 0; i < px.Length; i++)
                {
                    var p = t.isDataSRGB ? px[i].linear : px[i];
                    h[4 * i] = Mathf.FloatToHalf(p.r); h[4 * i + 1] = Mathf.FloatToHalf(p.g); h[4 * i + 2] = Mathf.FloatToHalf(p.b); h[4 * i + 3] = Mathf.FloatToHalf(p.a);
                }
                b = Bytes(h);
            }
            else b = Readback(t, m, f, 1, TextureFormat.RGBAHalf);
            if (b == null) return null;
            o.Write(b, 0, b.Length);
        }
        return o.ToArray();
    }

    // ---- meshes

    /// Does the plain path (triangles, 16-bit indices, two 2D UV sets, no vertex numbers) lose something this renderer's shaders read?
    public static bool NeedsRaw(Renderer r, Mesh mesh, Func<Material, bool> materialNeedsRaw)
    {
        for (int i = 0; i < mesh.subMeshCount; i++) if (mesh.GetTopology(i) != MeshTopology.Triangles) return true;
        return mesh.vertexCount > 65535 || r.sharedMaterials.Any(m => m && materialNeedsRaw(m));
    }

    static Matrix4x4 Blend(Matrix4x4[] ms, BoneWeight w)
    {
        var o = new Matrix4x4();
        for (int i = 0; i < 16; i++) o[i] = ms[w.boneIndex0][i] * w.weight0 + ms[w.boneIndex1][i] * w.weight1 + ms[w.boneIndex2][i] * w.weight2 + ms[w.boneIndex3][i] * w.weight3;
        return o;
    }

    /// The last frame of each blendshape, vertices that move only.
    void Shapes(Mesh mesh, RawMesh r)
    {
        int n = mesh.vertexCount; var dp = new Vector3[n]; var dn = new Vector3[n]; var dt = new Vector3[n];
        var at = new List<int>(); var offsets = new[] { new List<float>(), new List<float>(), new List<float>() };
        for (int s = 0; s < mesh.blendShapeCount; s++)
        {
            int f = mesh.GetBlendShapeFrameCount(s) - 1; if (f < 0) continue;
            mesh.GetBlendShapeFrameVertices(s, f, dp, dn, dt); int first = at.Count; float full = mesh.GetBlendShapeFrameWeight(s, f);
            for (int i = 0; i < n; i++)
            {
                if (dp[i].sqrMagnitude <= 1e-12f && dn[i].sqrMagnitude <= 1e-12f) continue;
                at.Add(i);
                for (int k = 0; k < 3; k++) { var v = k == 0 ? dp[i] : k == 1 ? dn[i] : dt[i]; offsets[k].Add(v.x); offsets[k].Add(v.y); offsets[k].Add(v.z); }
            }
            if (at.Count > first) r.shapes.Add(new Shape { name = mesh.GetBlendShapeName(s), frameWeight = full != 0 ? full : 100, first = first, count = at.Count - first });
        }
        if (at.Count == 0) return;
        r.shapeFile = r.file.Replace(".bin", ".shapes.bin");
        File.WriteAllBytes(Path.Combine(dir, r.shapeFile), new[] { Bytes(at.ToArray()) }.Concat(offsets.Select(o => Bytes(o.ToArray()))).SelectMany(b => b).ToArray());
    }

    /// Vertices as the vertex shader wants them for a rigid mesh; for a skinned one as authored, with bones and weights, for skinning on the GPU.
    public int Mesh(Mesh mesh, bool skinned)
    {
        var r = new RawMesh { name = mesh.name, vertexCount = mesh.vertexCount, file = "m" + meshes.Count + ".bin" };
        var o = new MemoryStream();
        int n = mesh.vertexCount;
        void Add(string name, int dim, float[] v)
        {
            r.streams.Add(new Stream { name = name, dim = dim, offset = (int)o.Length });
            var b = Bytes(v); o.Write(b, 0, b.Length);
        }
        Add("POSITION0", 3, mesh.vertices.SelectMany(v => new[] { v.x, v.y, v.z }).ToArray());
        if (mesh.normals.Length == n) Add("NORMAL0", 3, mesh.normals.SelectMany(v => new[] { v.x, v.y, v.z }).ToArray());
        if (mesh.tangents.Length == n) Add("TANGENT0", 4, mesh.tangents.SelectMany(v => new[] { v.x, v.y, v.z, v.w }).ToArray());
        if (mesh.colors.Length == n) Add("COLOR0", 4, mesh.colors.SelectMany(v => new[] { v.r, v.g, v.b, v.a }).ToArray());
        for (int c = 0; c < 8; c++)
        {
            var at = VertexAttribute.TexCoord0 + c;
            if (!mesh.HasVertexAttribute(at)) continue;
            int dim = mesh.GetVertexAttributeDimension(at); var uv = new List<Vector4>(); mesh.GetUVs(c, uv);
            Add("TEXCOORD" + c, dim, uv.SelectMany(v => Enumerable.Range(0, dim).Select(k => v[k])).ToArray());
        }
        if (skinned)
        {
            var w = mesh.boneWeights;
            Add("BLENDWEIGHT0", 4, w.SelectMany(b => new[] { b.weight0, b.weight1, b.weight2, b.weight3 }).ToArray());
            Add("BLENDINDICES0", 4, w.SelectMany(b => new float[] { b.boneIndex0, b.boneIndex1, b.boneIndex2, b.boneIndex3 }).ToArray());
            r.bones = mesh.bindposes.Length;
            Shapes(mesh, r);
        }
        r.indexOffset = (int)o.Length; int at0 = 0;
        for (int s = 0; s < mesh.subMeshCount; s++)
        {
            var ix = mesh.GetIndices(s, true); var b = Bytes(ix); o.Write(b, 0, b.Length);
            r.submeshes.Add(new Submesh { topology = (int)mesh.GetTopology(s), first = at0, count = ix.Length }); at0 += ix.Length;
        }
        File.WriteAllBytes(Path.Combine(dir, r.file), o.ToArray());
        meshes.Add(r);
        return meshes.Count - 1;
    }

    // ---- cameras

    public List<CameraData> Cameras(GameObject root, Func<Transform, int> bone)
    {
        // Unity draws by depth; equal depths in the order the cameras were enabled, which nobody can read back: hierarchy order here
        return root.GetComponentsInChildren<Camera>(true).Where(c => c.targetTexture is RenderTexture).Select((c, i) => (c, i)).OrderBy(x => x.c.depth).ThenBy(x => x.i).Select((x, k) =>
        {
            var c = x.c; var bg = QualitySettings.activeColorSpace == ColorSpace.Linear ? c.backgroundColor.linear : c.backgroundColor;
            var m = root.transform.worldToLocalMatrix * c.transform.localToWorldMatrix;
            return new CameraData
            {
                path = AnimationUtility.CalculateTransformPath(c.transform, root.transform), bone = bone(c.transform), target = Texture(c.targetTexture), clearFlags = (int)c.clearFlags,
                cullingMask = c.cullingMask, renderingPath = (int)c.actualRenderingPath, order = k, enabled = c.enabled, active = c.gameObject.activeInHierarchy, orthographic = c.orthographic,
                depth = c.depth, orthographicSize = c.orthographicSize, fieldOfView = c.fieldOfView, near = c.nearClipPlane, far = c.farClipPlane, aspect = c.aspect,
                matrix = Enumerable.Range(0, 16).Select(j => m[j]).ToArray(), background = new[] { bg.r, bg.g, bg.b, bg.a }, rect = new[] { c.rect.x, c.rect.y, c.rect.width, c.rect.height }
            };
        }).ToList();
    }

    public EnvironmentData Environment()
    {
        var e = new EnvironmentData { colorSpace = QualitySettings.activeColorSpace.ToString() };
        var cube = SkyReflection();
        if (cube) { e.specCube = Texture(cube); e.specHDR = new float[] { 1, 1, 0, 0 }; }
        return e;
    }

    const string ReflectionShader = @"Shader ""Hidden/PetPlay/ReadReflection"" { SubShader { Pass { Tags { ""LightMode""=""ForwardBase"" } ZTest Always Cull Off CGPROGRAM
#pragma vertex v
#pragma fragment f
#include ""UnityCG.cginc""
float4 _Forward, _Right, _Up; float _Lod;
struct o { float4 p : SV_POSITION; float2 uv : TEXCOORD0; };
o v(appdata_base i) { o r; r.p = UnityObjectToClipPos(i.vertex); r.uv = i.texcoord.xy * 2 - 1; return r; }
float4 f(o i) : SV_Target { float3 d = _Forward.xyz + _Right.xyz * i.uv.x + _Up.xyz * i.uv.y; float4 c = UNITY_SAMPLE_TEXCUBE_LOD(unity_SpecCube0, d, _Lod); return float4(DecodeHDR(c, unity_SpecCube0_HDR), 1); }
ENDCG } } }";

    /// What unity_SpecCube0 holds for a renderer that no reflection probe reaches, decoded. ReflectionProbe.defaultTexture answers with a
    /// black cube in batch mode while renderers do get the sky, so it is read by drawing with it.
    static Cubemap SkyReflection()
    {
        const int size = 128, layer = 31; var shader = ShaderUtil.CreateShaderAsset(ReflectionShader, false); var made = new List<UnityEngine.Object> { shader };
        var quad = GameObject.CreatePrimitive(PrimitiveType.Quad); made.Add(quad); quad.layer = layer; quad.transform.position = new Vector3(0, -5000, 0);
        var material = new Material(shader); made.Add(material); quad.GetComponent<Renderer>().sharedMaterial = material;
        var host = new GameObject("PetPlay environment"); made.Add(host); var cam = host.AddComponent<Camera>(); host.transform.position = new Vector3(0, -5000, -1);
        cam.orthographic = true; cam.orthographicSize = .5f; cam.nearClipPlane = .1f; cam.farClipPlane = 2; cam.cullingMask = 1 << layer; cam.clearFlags = CameraClearFlags.SolidColor; cam.renderingPath = RenderingPath.Forward; cam.allowMSAA = false; cam.allowHDR = true;
        var o = new Cubemap(size, TextureFormat.RGBAHalf, true) { name = "PetPlay sky reflection" }; var old = RenderTexture.active; bool any = false;
        // face by face as D3D lays a cube out: forward, right, and up in the picture
        var faces = new[] { (Vector3.right, Vector3.back, Vector3.up), (Vector3.left, Vector3.forward, Vector3.up), (Vector3.up, Vector3.right, Vector3.back), (Vector3.down, Vector3.right, Vector3.forward), (Vector3.forward, Vector3.right, Vector3.up), (Vector3.back, Vector3.left, Vector3.up) };
        try
        {
            DynamicGI.UpdateEnvironment();
            for (int mip = 0, n = size; n > 0; mip++, n >>= 1)
            {
                var rt = new RenderTexture(n, n, 16, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear); var t = new Texture2D(n, n, TextureFormat.RGBAHalf, false, true); made.Add(t); made.Add(rt); cam.targetTexture = rt;
                if (mip == 0) cam.Render(); // the first frame may still be drawn with the old one
                for (int f = 0; f < 6; f++)
                {
                    material.SetVector("_Forward", faces[f].Item1); material.SetVector("_Right", faces[f].Item2); material.SetVector("_Up", faces[f].Item3); material.SetFloat("_Lod", mip);
                    cam.Render(); RenderTexture.active = rt; t.ReadPixels(new Rect(0, 0, n, n), 0, 0); RenderTexture.active = null;
                    // a cube's faces start with the top row, a picture read back with the bottom one
                    var px = t.GetPixels(); var up = new Color[px.Length]; for (int y = 0; y < n; y++) Array.Copy(px, y * n, up, (n - 1 - y) * n, n);
                    any |= px.Any(c => c.maxColorComponent > 0); o.SetPixels(up, (CubemapFace)f, mip);
                }
                cam.targetTexture = null;
            }
            o.Apply(false);
        }
        finally { RenderTexture.active = old; foreach (var m in made) UnityEngine.Object.DestroyImmediate(m); }
        if (!any) Debug.LogWarning("PetPlay: the scene's sky reflection reads black");
        return o;
    }
}
