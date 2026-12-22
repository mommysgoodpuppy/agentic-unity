using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;

// Opt-in because compiled programs can contain licensed shader code.
public static class PetpShaderBridge
{
    [Serializable] public class PassState
    {
        // UnityEngine.Rendering enums, with the material's values filled in. cull: 0 off, 1 front, 2 back. ztest: CompareFunction, 0 disabled.
        public int cull = 2, zwrite = 1, ztest = 4, srcBlend = 1, dstBlend = 0, srcBlendAlpha = 1, dstBlendAlpha = 0, blendOp = 0, blendOpAlpha = 0, colorMask = 15, alphaToMask = 0;
        public float offsetFactor = 0, offsetUnits = 0;
        public int stencilRef = 0, stencilRead = 255, stencilWrite = 255, stencilComp = 8, stencilPass = 0, stencilFail = 0, stencilZFail = 0;
    }
    [Serializable] public class ProgramData
    {
        public int version = 1;
        public string unity = Application.unityVersion;
        public string shader, pass, source, lightMode, stamp;
        public string[] keywords;
        public int subshader, passIndex;
        public PassState state;
        public string[] samplers; // "texture=linear_clamp"
    }

    /// Changes when the shader or anything it includes changes.
    public static string Stamp(Shader shader)
    {
        var path = AssetDatabase.GetAssetPath(shader);
        return string.IsNullOrEmpty(path) ? "" : AssetDatabase.GetAssetDependencyHash(path).ToString();
    }

    static readonly Dictionary<string, Shader> patched = new Dictionary<string, Shader>();

    /// Avatars run on D3D11, where rows of a render texture count from the top, and shaders that place pixels by row are written for
    /// that. The renderer draws render textures the same way (glClipControl), so a shader that asks for the convention itself must
    /// get D3D's answer, which the GLCore compiler does not give. Only for shaders whose own files ask; built from their text in memory.
    static Shader RowsFromTop(Shader shader)
    {
        var path = AssetDatabase.GetAssetPath(shader); if (string.IsNullOrEmpty(path) || !File.Exists(path) || !path.EndsWith(".shader")) return shader;
        var key = path + Stamp(shader); if (patched.TryGetValue(key, out var old) && old) return old;
        var text = File.ReadAllText(path); if (!text.Contains("UNITY_UV_STARTS_AT_TOP")) return shader;
        var dir = Path.GetDirectoryName(path).Replace('\\', '/');
        text = Regex.Replace(text, "#include\\s+\"([^\"]+)\"", m => File.Exists(dir + "/" + m.Groups[1].Value) ? "#include \"" + dir + "/" + m.Groups[1].Value + "\"" : m.Value);
        text = Regex.Replace(text, @"#if([ \t]+|def[ \t]+|[ \t]+defined[ \t]*\([ \t]*)UNITY_UV_STARTS_AT_TOP\b([ \t]*\))?", "#if 1");
        text = Regex.Replace(text, "^(\\s*)Shader\\s+\"[^\"]+\"", "$1Shader \"Hidden/PetPlay/RowsFromTop/" + shader.name + "\"", RegexOptions.Multiline);
        var s = ShaderUtil.CreateShaderAsset(text, false);
        if (!s || ShaderUtil.ShaderHasError(s)) { Debug.LogWarning("PetPlay: could not rebuild " + shader.name + " with D3D row order: " + (s ? string.Join("; ", ShaderUtil.GetShaderMessages(s).Select(m => m.severity + " " + m.message + " " + m.file + ":" + m.line).Take(4)) : "no shader")); return shader; }
        return patched[key] = s;
    }

    static int Num(SerializedProperty state, string name, Material m, int fallback) => Mathf.RoundToInt(NumF(state, name, m, fallback));
    static float NumF(SerializedProperty state, string name, Material m, float fallback)
    {
        var p = state.FindPropertyRelative(name); if (p == null) return fallback;
        var prop = p.FindPropertyRelative("name")?.stringValue;
        if (!string.IsNullOrEmpty(prop) && prop != "<noninit>" && m.HasProperty(prop)) return m.GetFloat(prop);
        return p.FindPropertyRelative("val")?.floatValue ?? fallback;
    }

    /// The pass as written: "UsePass" entries (all of lilToon's variants) have no state of their own, the pass they name has it.
    static SerializedProperty PassOf(Shader shader, int subshader, int pass, int depth = 0)
    {
        var p = new SerializedObject(shader).FindProperty($"m_ParsedForm.m_SubShaders.Array.data[{subshader}].m_Passes.Array.data[{pass}]");
        var use = p?.FindPropertyRelative("m_UseName")?.stringValue;
        if (string.IsNullOrEmpty(use) || depth > 4) return p;
        int slash = use.LastIndexOf('/'); var other = slash > 0 ? Shader.Find(use.Substring(0, slash)) : null;
        if (!other) { Debug.LogWarning($"PetPlay: {shader.name} uses pass {use}, which was not found"); return null; }
        var data = ShaderUtil.GetShaderData(other); var sub = data.ActiveSubshader; var name = use.Substring(slash + 1);
        for (int i = 0; i < sub.PassCount; i++) if (string.Equals(sub.GetPass(i).Name, name, StringComparison.OrdinalIgnoreCase)) return PassOf(other, data.ActiveSubshaderIndex, i, depth + 1);
        Debug.LogWarning($"PetPlay: {shader.name} uses pass {use}, which was not found"); return null;
    }

    static PassState State(Material m, int subshader, int pass)
    {
        var s = PassOf(m.shader, subshader, pass)?.FindPropertyRelative("m_State");
        if (s == null) return null;
        int F(string n, int d) => Num(s, n, m, d);
        return new PassState
        {
            cull = F("culling", 2), zwrite = F("zWrite", 1), ztest = F("zTest", 4), srcBlend = F("rtBlend0.srcBlend", 1), dstBlend = F("rtBlend0.destBlend", 0),
            srcBlendAlpha = F("rtBlend0.srcBlendAlpha", 1), dstBlendAlpha = F("rtBlend0.destBlendAlpha", 0), blendOp = F("rtBlend0.blendOp", 0), blendOpAlpha = F("rtBlend0.blendOpAlpha", 0),
            colorMask = F("rtBlend0.colMask", 15), alphaToMask = F("alphaToMask", 0), offsetFactor = NumF(s, "offsetFactor", m, 0), offsetUnits = NumF(s, "offsetUnits", m, 0),
            stencilRef = F("stencilRef", 0), stencilRead = F("stencilReadMask", 255), stencilWrite = F("stencilWriteMask", 255), stencilComp = F("stencilOp.comp", 8),
            stencilPass = F("stencilOp.pass", 0), stencilFail = F("stencilOp.fail", 0), stencilZFail = F("stencilOp.zFail", 0)
        };
    }

    // GL joins a texture with its own filter and wrap. Where HLSL reads it through a sampler written in the shader (sampler_linear_clamp), say so.
    static string[] Samplers(ShaderData.Pass pass, string[] keywords)
    {
        var found = new Dictionary<string, string>();
        foreach (ShaderType stage in Enum.GetValues(typeof(ShaderType)))
        {
            if (stage == ShaderType.Count || !pass.HasShaderStage(stage)) continue;
            string text; try { text = pass.PreprocessVariant(stage, keywords, ShaderCompilerPlatform.D3D, BuildTarget.StandaloneWindows64, true).PreprocessedCode; } catch (Exception) { continue; }
            if (text == null) continue;
            foreach (Match m in Regex.Matches(text, @"\b(\w+)\s*\.\s*Sample(?:Level|Grad|Bias)?\s*\(\s*(sampler_\w+)"))
            {
                string t = m.Groups[1].Value, s = m.Groups[2].Value.Substring(8);
                if (Regex.IsMatch(s, "point|linear", RegexOptions.IgnoreCase) && Regex.IsMatch(s, "clamp|repeat|mirror", RegexOptions.IgnoreCase) && !found.ContainsKey(t)) found[t] = s.ToLowerInvariant();
            }
        }
        return found.Select(kv => kv.Key + "=" + kv.Value).ToArray();
    }

    /// Up to date already: same shader files and keywords. The render state is always written new, it follows the material.
    public static ProgramData Build(Material material, int passIndex, ProgramData old, params string[] lighting)
    {
        var data = ShaderUtil.GetShaderData(material.shader); var pass = data.ActiveSubshader.GetPass(passIndex); var stamp = Stamp(material.shader);
        var keywords = material.shaderKeywords.Concat(lighting).Distinct().OrderBy(x => x).ToArray();
        var o = new ProgramData
        {
            shader = material.shader.name, subshader = data.ActiveSubshaderIndex, passIndex = passIndex, pass = pass.Name, keywords = keywords, stamp = stamp,
            lightMode = pass.FindTagValue(new ShaderTagId("LightMode")).name ?? "", state = State(material, data.ActiveSubshaderIndex, passIndex)
        };
        if (old != null && stamp != "" && old.stamp == stamp && old.shader == o.shader && old.passIndex == passIndex && old.keywords.SequenceEqual(keywords)) { o.source = old.source; o.samplers = old.samplers; return o; }
        var source = ShaderUtil.GetShaderData(RowsFromTop(material.shader)).ActiveSubshader.GetPass(passIndex);
        // OpenGLCore returns a combined source in the vertex request.
        var result = source.CompileVariant(ShaderType.Vertex, keywords, ShaderCompilerPlatform.OpenGLCore, BuildTarget.StandaloneLinux64);
        if (!result.Success || result.ShaderData == null || result.ShaderData.Length == 0)
            throw new InvalidOperationException("No GLCore program for " + pass.Name + ": " + string.Join("; ", result.Messages.Select(m => m.message).Take(3)));
        o.source = Encoding.UTF8.GetString(result.ShaderData).TrimEnd('\0');
        if (!o.source.Contains("#ifdef VERTEX") || !o.source.Contains("#ifdef FRAGMENT")) throw new NotSupportedException("Expected combined vertex and fragment source");
        o.samplers = Samplers(pass, keywords);
        return o;
    }

    /// The program reads something the plain mesh path cannot give: vertex numbers, more or wider UV sets, more stages than two.
    public static bool NeedsRawMesh(ProgramData p) => Regex.IsMatch(p.source, @"#ifdef (HULL|DOMAIN|GEOMETRY)|gl_VertexID|in\s+vec[34] in_TEXCOORD[01];|in_TEXCOORD[2-7]");

    public static void Export(Material material, int passIndex, string path, params string[] lighting)
        => File.WriteAllText(path, PetpJson.ToJson(Build(material, passIndex, null, lighting)));
}
