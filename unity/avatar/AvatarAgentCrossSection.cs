// Slice the avatar's actual posed meshes, to see clipping and fit that a render hides. Read-only.
// Headless, with the project closed, from the agentic-unity folder (then plot it with tools/plot_avatar_sections.py):
//   uv run tools/unity_worker.py <proj> run unity/avatar/AvatarAgentCrossSection.cs unity/avatar/AvatarMeshGeometry.cs \
//     --call AvatarAgentCrossSection.Export -- -avatarScene Assets/....unity -out <file.json> \
//     [-renderers Hat,Hair,Body] [-hidden Coat] [-anchor Head]
// It also runs in a fresh Unity with -executeMethod AvatarAgentCrossSection.Export and the same arguments.
// Renderers are matched by name or by path from the avatar root; without -renderers, every active mesh is taken.
// -hidden adds renderers that are switched off, such as clothes behind a menu toggle.
// Coordinates are metres from the -anchor humanoid bone, on the avatar's axes.
// Live: Tools > Avatar Agent > Cross Section, or write Library/VRUnityAgent/CrossSections/request.json:
//   {"command":"capture","label":"name","renderers":["Hat"],"hidden":["Coat"],"anchor":"Head"}   a snapshot to <label>.json
//   {"command":"open"}                                                         also opens the window
//   {"command":"capture-view","label":"name","axis":0,"planeOffset":0,"clip":true}   a render to <label>-render.png
// Results and errors go to that folder (last-result.txt, error.txt).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using VRC.SDK3.Avatars.Components;

[InitializeOnLoad]
public static class AvatarAgentCrossSection
{
    [Serializable] public class Sample { public string label,path; public Color color; public bool compare; public Vector3[] vertices; public int[] triangles; }
    [Serializable] public class Segment { public Vector2 a,b; }
    [Serializable] public class Layer { public string label; public Color color; public bool compare; public Segment[] segments; }
    [Serializable] public class Section { public string label; public int axis; public float offset; public Layer[] layers; }
    [Serializable] public class Snapshot { public Vector3 headOrigin; public Sample[] meshes; public Section[] sections; }
    [Serializable] class Request { public string command,label; public int axis; public float planeOffset; public bool clip; public string anchor; public string[] renderers,hidden; }
    public static string Work => Path.GetFullPath(Path.Combine(Application.dataPath,"../Library/VRUnityAgent/CrossSections"));
    static AvatarAgentCrossSection() { if(!Application.isBatchMode)EditorApplication.update += Poll; }
    static void Poll()
    {
        if(EditorApplication.isCompiling||EditorApplication.isUpdating||EditorApplication.isPlaying)return;
        string request=Path.Combine(Work,"request.json");if(!File.Exists(request))return;
        var input=JsonUtility.FromJson<Request>(File.ReadAllText(request));File.Delete(request);
        try
        {
            if(input.command=="capture-view")AvatarCrossSectionWindow.CaptureView(input.label,input.axis,input.planeOffset,input.clip);
            else
            {
                Directory.CreateDirectory(Work);
                var avatar=Avatar();CheckNames(avatar,input.renderers,input.hidden);
                var data=Capture(avatar,input.renderers,input.anchor,hidden:input.hidden);
                string label=string.IsNullOrEmpty(input.label)?"sections":input.label;
                if(label.IndexOfAny(Path.GetInvalidFileNameChars())>=0||label.Contains(".."))throw new Exception("Invalid label");
                string output=Path.Combine(Work,label+".json");
                if(File.Exists(output))throw new IOException("Snapshot exists: "+output);
                File.WriteAllText(output,ToJson(data));
                if(input.command=="open")AvatarCrossSectionWindow.Open();
                File.WriteAllText(Path.Combine(Work,"last-result.txt"),output);
            }
        }
        catch(Exception e){File.WriteAllText(Path.Combine(Work,"error.txt"),e.ToString());}
    }
    public static GameObject Avatar()
    {
        var selected=Selection.activeGameObject?Selection.activeGameObject.GetComponentInParent<VRCAvatarDescriptor>():null;
        if(selected&&selected.gameObject.scene.IsValid())return selected.gameObject;
        return SceneManager.GetActiveScene().GetRootGameObjects().SelectMany(g=>g.GetComponentsInChildren<VRCAvatarDescriptor>(true)).Single().gameObject;
    }
    // By hand: JsonUtility silently leaves out these types when the worker has compiled this file outside the project.
    public static string ToJson(Snapshot data)
    {
        var text=new System.Text.StringBuilder();var culture=System.Globalization.CultureInfo.InvariantCulture;
        string N(float v)=>float.IsNaN(v)||float.IsInfinity(v)?throw new Exception("A mesh has a position that is not a number"):v.ToString("R",culture);
        string S(string v)=>"\""+string.Concat((v??"").Select(c=>c=='"'||c=='\\'?"\\"+c:c<' '?"\\u"+((int)c).ToString("x4"):c.ToString()))+"\"";
        string V3(Vector3 v)=>"{\"x\":"+N(v.x)+",\"y\":"+N(v.y)+",\"z\":"+N(v.z)+"}";
        string V2(Vector2 v)=>"{\"x\":"+N(v.x)+",\"y\":"+N(v.y)+"}";
        string C(Color c)=>"{\"r\":"+N(c.r)+",\"g\":"+N(c.g)+",\"b\":"+N(c.b)+",\"a\":"+N(c.a)+"}";
        string B(bool v)=>v?"true":"false";
        void List<T>(IEnumerable<T> items,Action<T> write){text.Append('[');bool first=true;foreach(var item in items){if(!first)text.Append(',');first=false;write(item);}text.Append(']');}
        text.Append("{\"headOrigin\":").Append(V3(data.headOrigin)).Append(",\"meshes\":");
        List(data.meshes,m=>
        {
            text.Append("{\"label\":").Append(S(m.label)).Append(",\"path\":").Append(S(m.path)).Append(",\"color\":").Append(C(m.color)).Append(",\"compare\":").Append(B(m.compare)).Append(",\"vertices\":");
            List(m.vertices,v=>text.Append(V3(v)));text.Append(",\"triangles\":");List(m.triangles,i=>text.Append(i));text.Append('}');
        });
        text.Append(",\"sections\":");
        List(data.sections,s=>
        {
            text.Append("{\"label\":").Append(S(s.label)).Append(",\"axis\":").Append(s.axis).Append(",\"offset\":").Append(N(s.offset)).Append(",\"layers\":");
            List(s.layers,l=>
            {
                text.Append("{\"label\":").Append(S(l.label)).Append(",\"color\":").Append(C(l.color)).Append(",\"compare\":").Append(B(l.compare)).Append(",\"segments\":");
                List(l.segments,e=>text.Append("{\"a\":").Append(V2(e.a)).Append(",\"b\":").Append(V2(e.b)).Append('}'));text.Append('}');
            });
            text.Append('}');
        });
        return text.Append('}').ToString();
    }
    static string[] Names(string[] names) => (names??new string[0]).Select(n=>n.Trim()).Where(n=>n.Length>0).ToArray();
    static bool Matches(Renderer renderer,string path,string[] names) => names.Contains(renderer.name)||names.Any(n=>path==n||path.StartsWith(n+"/"));
    static bool Visible(Renderer renderer) => renderer.enabled&&renderer.gameObject.activeInHierarchy;
    static Mesh MeshOf(Renderer renderer) => renderer is SkinnedMeshRenderer s?s.sharedMesh:renderer is MeshRenderer&&renderer.TryGetComponent<MeshFilter>(out var filter)?filter.sharedMesh:null;
    // A misspelt or switched-off renderer would otherwise just be missing from the picture.
    static void CheckNames(GameObject avatar,string[] renderers,string[] hidden)
    {
        var all=avatar.GetComponentsInChildren<Renderer>(true).Where(r=>MeshOf(r)).Select(r=>(r,path:AnimationUtility.CalculateTransformPath(r.transform,avatar.transform))).ToArray();
        var off=Names(hidden);
        foreach(var name in Names(renderers).Concat(off).Distinct())
        {
            var found=all.Where(x=>Matches(x.r,x.path,new[]{name})).ToArray();
            if(found.Length==0)throw new Exception("No mesh renderer named "+name+". There are: "+string.Join(", ",all.Select(x=>x.path)));
            if(!off.Contains(name)&&!found.Any(x=>Visible(x.r)))throw new Exception(name+" is switched off. Name it in hidden to include it.");
        }
    }
    static int[] Triangles(Mesh mesh) => Enumerable.Range(0,mesh.subMeshCount).Where(i=>mesh.GetTopology(i)==MeshTopology.Triangles).SelectMany(i=>mesh.GetIndices(i)).ToArray();
    public static void Export()
    {
        int code=0;
        try
        {
            string output=AgentJob.Arg("-out")??throw new ArgumentException("Pass -out file.json");
            var scene=EditorSceneManager.OpenScene(AgentJob.Arg("-avatarScene")??throw new ArgumentException("Pass -avatarScene"),OpenSceneMode.Single);
            var avatar=scene.GetRootGameObjects().SelectMany(g=>g.GetComponentsInChildren<VRCAvatarDescriptor>(true)).Single().gameObject;
            var renderers=AgentJob.Arg("-renderers")?.Split(',');var hidden=AgentJob.Arg("-hidden")?.Split(',');
            CheckNames(avatar,renderers,hidden);
            var data=Capture(avatar,renderers,AgentJob.Arg("-anchor"),hidden:hidden);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output)));
            File.WriteAllText(output,ToJson(data));
            Debug.Log($"[AvatarAgentCrossSection] wrote {output}: {string.Join(", ",data.meshes.Select(m=>m.label))}");
        }
        catch(Exception e){Debug.LogException(e);code=1;}
        AgentJob.Exit(code);
    }
    static readonly Color[] Palette={new Color(.2f,.85f,1),new Color(1,.25f,.65f),new Color(1,.8f,.2f),new Color(.45f,.95f,.45f),new Color(1,.45f,.1f),new Color(.7f,.55f,1),new Color(1,1,1),new Color(.6f,.75f,.3f)};
    public static readonly Color AvatarColor=new Color(.2f,.85f,1),CompareColor=new Color(1,.55f,.1f);
    // compare: optional second object (e.g. an unfitted outfit). It is sliced in compareHome (a world frame, normally
    // its position/rotation when chosen), so the same root-relative plane cuts both wherever they stand, and moving
    // the compare object afterwards shows up as an offset. One colour per target unless colourPerMesh.
    // Objects without a humanoid Animator use their renderer bounds centre as the origin.
    public static Snapshot Capture(GameObject avatar,string[] renderers=null,string anchor=null,GameObject compare=null,bool colourPerMesh=false,Matrix4x4? compareHome=null,string[] hidden=null)
    {
        var boneName=string.IsNullOrEmpty(anchor)?HumanBodyBones.Head:(HumanBodyBones)Enum.Parse(typeof(HumanBodyBones),anchor);
        var animator=avatar.GetComponent<Animator>();
        var bone=animator&&animator.isHuman?animator.GetBoneTransform(boneName):null;
        if(!bone&&!string.IsNullOrEmpty(anchor))throw new Exception("Avatar has no humanoid "+boneName);
        Vector3 origin;
        if(bone)origin=avatar.transform.InverseTransformPoint(bone.position);
        else{var rs=avatar.GetComponentsInChildren<Renderer>();if(rs.Length==0)throw new Exception("No renderers under "+avatar.name);var b=rs[0].bounds;foreach(var r in rs)b.Encapsulate(r.bounds);origin=avatar.transform.InverseTransformPoint(b.center);}
        var wanted=Names(renderers);if(wanted.Length==0)wanted=null;
        var off=Names(hidden);
        var samples=new List<Sample>();
        void Add(GameObject root,bool isCompare)
        {
            var inverse=isCompare?(compareHome??Matrix4x4.TRS(root.transform.position,root.transform.rotation,Vector3.one)).inverse:avatar.transform.worldToLocalMatrix;
            foreach(var renderer in root.GetComponentsInChildren<Renderer>(true))
            {
                var mesh=MeshOf(renderer);if(!mesh)continue;
                string path=AnimationUtility.CalculateTransformPath(renderer.transform,root.transform);
                bool named=!isCompare&&Matches(renderer,path,off);
                if(!named&&(!Visible(renderer)||!isCompare&&wanted!=null&&!Matches(renderer,path,wanted)))continue;
                var triangles=Triangles(mesh);if(triangles.Length==0)continue;
                var world=renderer is SkinnedMeshRenderer skin?AvatarMeshGeometry.WorldVertices(skin):mesh.vertices.Select(renderer.transform.TransformPoint).ToArray();
                if(!(renderer is SkinnedMeshRenderer)&&renderer.transform.localToWorldMatrix.determinant<0)Array.Reverse(triangles); // mirrored: keep the outside out
                if(world.Length==0){Debug.LogWarning("Mesh can't be read, left out: "+path);continue;}
                samples.Add(new Sample{label=(isCompare?"[compare] ":"")+renderer.name,path=path,compare=isCompare,color=colourPerMesh?Palette[samples.Count%Palette.Length]:isCompare?CompareColor:AvatarColor,vertices=world.Select(v=>inverse.MultiplyPoint3x4(v)-origin).ToArray(),triangles=triangles});
            }
        }
        Add(avatar,false);if(compare&&compare!=avatar)Add(compare,true);
        if(samples.Count==0)throw new Exception(wanted==null?"No active meshes":"No active mesh matches: "+string.Join(", ",wanted));
        var specs=new[]{(0,0f),(0,-.04f),(0,.04f),(2,0f),(2,-.05f),(2,.05f),(1,.05f),(1,.10f),(1,.15f)};
        return new Snapshot{headOrigin=origin,meshes=samples.ToArray(),sections=specs.Select(s=>MakeSection(samples.ToArray(),s.Item1,s.Item2)).ToArray()};
    }
    public static Section MakeSection(Sample[] samples,int axis,float offset)
    {
        return new Section{label="XYZ"[axis]+"="+offset.ToString("F3"),axis=axis,offset=offset,layers=samples.Select(m=>new Layer{label=m.label,color=m.color,compare=m.compare,segments=Slice(m,axis,offset).ToArray()}).ToArray()};
    }
    public static Vector2 Project(Vector3 point,int axis) => axis==0?new Vector2(point.z,point.y):axis==1?new Vector2(point.x,point.z):new Vector2(point.x,point.y);
    public static IEnumerable<Segment> Slice(Sample sample,int axis,float offset)
    {
        const float epsilon=1e-7f;
        var points=new List<Vector3>(3);
        for(int i=0;i<sample.triangles.Length;i+=3)
        {
            var a=sample.vertices[sample.triangles[i]];var b=sample.vertices[sample.triangles[i+1]];var c=sample.vertices[sample.triangles[i+2]];
            if(Mathf.Abs(a[axis]-offset)<epsilon&&Mathf.Abs(b[axis]-offset)<epsilon&&Mathf.Abs(c[axis]-offset)<epsilon)continue;
            points.Clear();Edge(a,b);Edge(b,c);Edge(c,a);
            if(points.Count==2&&(points[0]-points[1]).sqrMagnitude>epsilon*epsilon)yield return new Segment{a=Project(points[0],axis),b=Project(points[1],axis)};
            void Add(Vector3 p){if(!points.Any(q=>(p-q).sqrMagnitude<epsilon*epsilon))points.Add(p);}
            void Edge(Vector3 p,Vector3 q)
            {
                float dp=p[axis]-offset,dq=q[axis]-offset;
                if(Mathf.Abs(dp)<epsilon)Add(p);
                if(Mathf.Abs(dq)<epsilon)Add(q);
                if((dp< -epsilon&&dq>epsilon)||(dp>epsilon&&dq< -epsilon))Add(Vector3.LerpUnclamped(p,q,dp/(dp-dq)));
            }
        }
    }
}

public class AvatarCrossSectionWindow:EditorWindow
{
    GameObject avatar;
    AvatarAgentCrossSection.Snapshot snapshot;
    AvatarAgentCrossSection.Section section;
    GameObject compare;
    float zoom=1;Vector2 pan;
    bool showLegend,colourPerMesh;Vector2 legendScroll;Vector3 homePos;Quaternion homeRot=Quaternion.identity;
    void ResetHome(){if(compare){homePos=compare.transform.position;homeRot=compare.transform.rotation;}}
    int axis;float offset;bool sceneOverlay=true,clipScene;string renderers="",hidden="";
    double nextRefresh;string lastRefreshError;
    [MenuItem("Tools/Avatar Agent/Cross Section")]
    public static void Open(){var win=GetWindow<AvatarCrossSectionWindow>("Mesh Cross Section");win.minSize=new Vector2(500,560);win.avatar=AvatarAgentCrossSection.Avatar();win.Refresh();win.Show();}
    public static void OpenWith(GameObject avatar,GameObject compare,string renderers=""){var win=GetWindow<AvatarCrossSectionWindow>("Mesh Cross Section");win.minSize=new Vector2(500,560);win.avatar=avatar;win.compare=compare;win.ResetHome();win.renderers=renderers??"";win.Refresh();win.Show();}
    // Clip planes: plane 1 for the avatar; fragments past the split plane (towards the compare object) use plane 2,
    // the same root-relative plane in the compare object's frame. No compare / overlaid: split disabled.
    public static void SetPlanes(GameObject avatar,GameObject compare,Vector3 homePos,Quaternion homeRot,Vector3 centre,Vector3 localNormal)
    {
        Vector4 Plane(Vector3 pos,Quaternion rot){var n=rot*localNormal;var w=pos+rot*centre;return new Vector4(-n.x,-n.y,-n.z,Vector3.Dot(n,w));}
        Shader.SetGlobalVector("_VRUnitySectionPlane",Plane(avatar.transform.position,avatar.transform.rotation));
        var split=new Vector4(0,0,0,-1);
        if(compare&&(homePos-avatar.transform.position).sqrMagnitude>1e-6f)
        {
            Shader.SetGlobalVector("_VRUnitySectionPlane2",Plane(homePos,homeRot));
            var d=(homePos-avatar.transform.position).normalized;var mid=(homePos+avatar.transform.position)/2;
            split=new Vector4(d.x,d.y,d.z,-Vector3.Dot(d,mid));
        }
        Shader.SetGlobalVector("_VRUnitySectionSplit",split);
    }
    static void SetClipShader(Shader shader,string tag){foreach(SceneView view in SceneView.sceneViews)view.SetSceneViewShaderReplace(shader,tag);}
    public static void CaptureView(string label,int axis,float offset,bool clip)
    {
        if(string.IsNullOrEmpty(label)||label.IndexOfAny(Path.GetInvalidFileNameChars())>=0||label.Contains(".."))throw new Exception("Invalid view label");
        var win=GetWindow<AvatarCrossSectionWindow>("Mesh Cross Section");win.avatar=AvatarAgentCrossSection.Avatar();win.axis=axis;win.offset=offset;win.clipScene=clip;win.Refresh();
        SetClipShader(clip?Shader.Find("Hidden/VRUnity/EditorSectionClip"):null,null);
        var view=SceneView.lastActiveSceneView??GetWindow<SceneView>();
        var direction=axis==0?win.avatar.transform.right:axis==1?win.avatar.transform.up:win.avatar.transform.forward;
        var up=axis==1?win.avatar.transform.forward:win.avatar.transform.up;
        var point=win.avatar.transform.TransformPoint(win.snapshot.headOrigin+new Vector3(0,.15f,-.03f));
        view.sceneLighting=false;view.cameraMode=SceneView.GetBuiltinCameraMode(DrawCameraMode.Textured);
        view.LookAt(point,Quaternion.LookRotation(-direction,up),.39f,true,true);view.Show();view.Focus();view.Repaint();
        double when=EditorApplication.timeSinceStartup+1.5;
        EditorApplication.CallbackFunction capture=null;
        capture=()=>
        {
            if(EditorApplication.timeSinceStartup<when)return;EditorApplication.update-=capture;
            try
            {
                CaptureSurfaceImage(view,win,label);
            }
            catch(Exception e){File.WriteAllText(Path.Combine(AvatarAgentCrossSection.Work,"capture-error.txt"),e.ToString());}
        };
        EditorApplication.update+=capture;
    }
    static void CaptureSurfaceImage(SceneView view,AvatarCrossSectionWindow win,string label)
    {
        int width=1200,height=Mathf.RoundToInt(width/Mathf.Max(view.camera.aspect,.1f));
        var go=new GameObject("Section verification camera"){hideFlags=HideFlags.HideAndDontSave};
        var camera=go.AddComponent<Camera>();camera.enabled=false;camera.CopyFrom(view.camera);
        var texture=RenderTexture.GetTemporary(width,height,24,RenderTextureFormat.ARGB32);
        var previous=RenderTexture.active;var lineMaterial=new Material(Shader.Find("Hidden/Internal-Colored"));
        try
        {
            camera.targetTexture=texture;camera.clearFlags=CameraClearFlags.SolidColor;camera.backgroundColor=new Color(.12f,.14f,.17f);
            var normal=win.axis==0?win.avatar.transform.right:win.axis==1?win.avatar.transform.up:win.avatar.transform.forward;
            var centre=win.snapshot.headOrigin;centre[win.axis]+=win.offset;var worldPoint=win.avatar.transform.TransformPoint(centre);
            Shader.SetGlobalVector("_VRUnitySectionPlane",new Vector4(-normal.x,-normal.y,-normal.z,Vector3.Dot(normal,worldPoint)));Shader.SetGlobalVector("_VRUnitySectionSplit",new Vector4(0,0,0,-1));
            camera.RenderWithShader(Shader.Find("Hidden/VRUnity/EditorSectionClip"),"");
            RenderTexture.active=texture;
            lineMaterial.SetInt("_SrcBlend",(int)UnityEngine.Rendering.BlendMode.SrcAlpha);lineMaterial.SetInt("_DstBlend",(int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
            lineMaterial.SetInt("_Cull",0);lineMaterial.SetInt("_ZWrite",0);lineMaterial.SetInt("_ZTest",(int)UnityEngine.Rendering.CompareFunction.Always);
            Vector3 World(Vector2 v){var p=win.axis==0?new Vector3(win.offset,v.y,v.x):win.axis==1?new Vector3(v.x,win.offset,v.y):new Vector3(v.x,v.y,win.offset);return win.avatar.transform.TransformPoint(p+win.snapshot.headOrigin);}
            GL.PushMatrix();GL.LoadProjectionMatrix(camera.projectionMatrix);GL.modelview=camera.worldToCameraMatrix;lineMaterial.SetPass(0);GL.Begin(GL.LINES);
            foreach(var layer in win.section.layers){GL.Color(layer.color);foreach(var line in layer.segments){GL.Vertex(World(line.a));GL.Vertex(World(line.b));}}
            GL.End();GL.PopMatrix();
            var image=new Texture2D(width,height,TextureFormat.RGB24,false);image.ReadPixels(new Rect(0,0,width,height),0,0);image.Apply();
            File.WriteAllBytes(Path.Combine(AvatarAgentCrossSection.Work,label+"-render.png"),image.EncodeToPNG());UnityEngine.Object.DestroyImmediate(image);
        }
        finally{RenderTexture.active=previous;camera.targetTexture=null;RenderTexture.ReleaseTemporary(texture);UnityEngine.Object.DestroyImmediate(lineMaterial);UnityEngine.Object.DestroyImmediate(go);}
    }
    void OnEnable(){SceneView.duringSceneGui+=DrawScene;EditorApplication.update+=RefreshLive;}
    void RefreshLive()
    {
        if(!avatar||EditorApplication.isCompiling||EditorApplication.isUpdating||EditorApplication.isPlaying||EditorApplication.timeSinceStartup<nextRefresh)return;
        nextRefresh=EditorApplication.timeSinceStartup+.4;
        try{Refresh();lastRefreshError=null;}
        catch(Exception e){if(e.Message!=lastRefreshError)Debug.LogWarning("Cross-section refresh: "+e.Message);lastRefreshError=e.Message;}
    }
    void OnDisable(){SceneView.duringSceneGui-=DrawScene;EditorApplication.update-=RefreshLive;SetClipShader(null,null);}
    void Refresh(){if(!avatar)return;snapshot=AvatarAgentCrossSection.Capture(avatar,renderers.Split(','),null,compare,colourPerMesh,compare?Matrix4x4.TRS(homePos,homeRot,Vector3.one):(Matrix4x4?)null,hidden.Split(','));Rebuild();}
    void Rebuild(){if(snapshot!=null)section=AvatarAgentCrossSection.MakeSection(snapshot.meshes,axis,offset);Repaint();SceneView.RepaintAll();}
    void OnGUI()
    {
        EditorGUILayout.LabelField("Actual baked geometry · coordinates relative to Head",EditorStyles.boldLabel);
        renderers=EditorGUILayout.TextField("Renderers (names or paths, comma separated; empty = all)",renderers);
        hidden=EditorGUILayout.TextField("Hidden renderers to include (names or paths)",hidden);
        var next=(GameObject)EditorGUILayout.ObjectField("Avatar",avatar,typeof(GameObject),true);
        if(next!=avatar){avatar=next;Refresh();}
        var nextCompare=(GameObject)EditorGUILayout.ObjectField("Compare with (optional, orange)",compare,typeof(GameObject),true);
        if(nextCompare!=compare){compare=nextCompare;ResetHome();Refresh();}
        if(compare&&GUILayout.Button("Reset compare home (treat its current placement as zero offset)")){ResetHome();Refresh();}
        if(compare)EditorGUILayout.LabelField("Compare offset from home (m)",(compare.transform.position-homePos).ToString("F3"));
        var nextColours=EditorGUILayout.Toggle("Colour per mesh (else one per target)",colourPerMesh);
        if(nextColours!=colourPerMesh){colourPerMesh=nextColours;Refresh();}
        if(compare&&avatar&&GUILayout.Button("Align compare to avatar root (so one plane cuts both)"))
        {
            Undo.RecordObject(compare.transform,"Align cross-section compare object");
            compare.transform.SetPositionAndRotation(avatar.transform.position,avatar.transform.rotation);ResetHome();Refresh();
        }
        EditorGUI.BeginChangeCheck();
        axis=GUILayout.Toolbar(axis,new[]{"Side slice (X)","Horizontal (Y)","Front slice (Z)"});
        offset=EditorGUILayout.Slider("Offset (metres)",offset,-.5f,.5f);
        sceneOverlay=EditorGUILayout.Toggle("Show plane in Scene view",sceneOverlay);
        clipScene=EditorGUILayout.Toggle("Clip mesh at plane (editor only)",clipScene);
        if(EditorGUI.EndChangeCheck()){SetClipShader(clipScene?Shader.Find("Hidden/VRUnity/EditorSectionClip"):null,null);Rebuild();}
        EditorGUILayout.BeginHorizontal();
        if(GUILayout.Button("Refresh baked meshes"))Refresh();
        if(GUILayout.Button("Centre plane")){offset=0;Rebuild();}
        if(GUILayout.Button("Export snapshot"))
        {
            Directory.CreateDirectory(AvatarAgentCrossSection.Work);
            File.WriteAllText(Path.Combine(AvatarAgentCrossSection.Work,"manual-"+DateTime.Now.ToString("yyyyMMdd-HHmmss")+".json"),AvatarAgentCrossSection.ToJson(snapshot));
        }
        EditorGUILayout.EndHorizontal();
        if(section==null)return;
        // Legend collapsed by default: long mesh lists would otherwise squeeze the slice canvas.
        {var old=GUI.contentColor;GUI.contentColor=AvatarAgentCrossSection.AvatarColor;EditorGUILayout.LabelField("Avatar: "+section.layers.Count(l=>!l.compare&&l.segments.Length>0)+" meshes cut");
         if(compare){GUI.contentColor=AvatarAgentCrossSection.CompareColor;EditorGUILayout.LabelField("Compare ("+compare.name+"): "+section.layers.Count(l=>l.compare&&l.segments.Length>0)+" meshes cut");}GUI.contentColor=old;}
        showLegend=EditorGUILayout.Foldout(showLegend,"Mesh names",true);
        if(showLegend)
        {
            legendScroll=EditorGUILayout.BeginScrollView(legendScroll,GUILayout.MaxHeight(110));
            foreach(var layer in section.layers){var old=GUI.contentColor;GUI.contentColor=layer.color;EditorGUILayout.LabelField(layer.label);GUI.contentColor=old;}
            EditorGUILayout.EndScrollView();
        }
        Rect canvas=GUILayoutUtility.GetRect(100,100,GUILayout.ExpandWidth(true),GUILayout.ExpandHeight(true));
        EditorGUI.DrawRect(canvas,new Color(.065f,.075f,.09f));
        var all=section.layers.SelectMany(l=>l.segments).SelectMany(s=>new[]{s.a,s.b}).ToArray();if(all.Length==0)return;
        Vector2 lo=new Vector2(all.Min(p=>p.x),all.Min(p=>p.y)),hi=new Vector2(all.Max(p=>p.x),all.Max(p=>p.y));
        float fit=Mathf.Min((canvas.width-40)/Mathf.Max(hi.x-lo.x,.01f),(canvas.height-55)/Mathf.Max(hi.y-lo.y,.01f));var centre=(lo+hi)/2;
        // Scroll to zoom about the cursor, drag (left or middle) to pan, double-click or the button to reset.
        var e=Event.current;
        if(canvas.Contains(e.mousePosition))
        {
            if(e.type==EventType.ScrollWheel){float nextZoom=Mathf.Clamp(zoom*Mathf.Pow(1.12f,-e.delta.y),.2f,80);var anchor=e.mousePosition-canvas.center-pan;pan-=anchor*(nextZoom/zoom-1);zoom=nextZoom;e.Use();Repaint();}
            else if(e.type==EventType.MouseDrag&&(e.button==0||e.button==2)){pan+=e.delta;e.Use();Repaint();}
            else if(e.type==EventType.MouseDown&&e.clickCount==2){zoom=1;pan=Vector2.zero;e.Use();Repaint();}
        }
        float scale=fit*zoom;
        Vector3 Map(Vector2 p)=>new Vector3(canvas.center.x+pan.x+(p.x-centre.x)*scale,canvas.center.y+pan.y-(p.y-centre.y)*scale,0);
        Handles.BeginGUI();
        foreach(var layer in section.layers){Handles.color=layer.color;foreach(var segment in layer.segments)
        {var a=Map(segment.a);var b=Map(segment.b);if(ClipToRect(canvas,ref a,ref b))Handles.DrawAAPolyLine(2.3f,a,b);}}
        Handles.color=new Color(.3f,.4f,.5f);float bar=(zoom>=4?.005f:.05f)*scale;Handles.DrawLine(new Vector3(canvas.x+20,canvas.yMax-20),new Vector3(canvas.x+20+bar,canvas.yMax-20));
        Handles.EndGUI();if(GUI.Button(new Rect(canvas.xMax-150,canvas.y+6,144,20),"Reset zoom ("+zoom.ToString("0.#")+"x)")){zoom=1;pan=Vector2.zero;}
        GUI.Label(new Rect(canvas.x+20,canvas.yMax-45,240,22),(zoom>=4?"5 mm · ":"50 mm · ")+(axis==0?"right = front":axis==1?"up = front":"up = head top"));
    }
    // Liang-Barsky: clip a segment to the preview rectangle; false when entirely outside.
    static bool ClipToRect(Rect r,ref Vector3 a,ref Vector3 b)
    {
        float t0=0,t1=1;var d=b-a;
        bool Edge(float p,float q){if(Mathf.Approximately(p,0))return q>=0;float t=q/p;if(p<0){if(t>t1)return false;if(t>t0)t0=t;}else{if(t<t0)return false;if(t<t1)t1=t;}return true;}
        if(!Edge(-d.x,a.x-r.xMin)||!Edge(d.x,r.xMax-a.x)||!Edge(-d.y,a.y-r.yMin)||!Edge(d.y,r.yMax-a.y))return false;
        var start=a;a=start+d*t0;b=start+d*t1;return true;
    }
    void DrawScene(SceneView view)
    {
        if(!sceneOverlay||section==null||!avatar)return;
        var origin=snapshot.headOrigin;
        Vector3 Unproject(Vector2 v,bool isCompare){var p=(axis==0?new Vector3(offset,v.y,v.x):axis==1?new Vector3(v.x,offset,v.y):new Vector3(v.x,v.y,offset))+origin;
            return isCompare&&compare?homePos+homeRot*p:avatar.transform.TransformPoint(p);}
        foreach(var layer in section.layers){Handles.color=layer.color;foreach(var s in layer.segments)Handles.DrawAAPolyLine(2.5f,Unproject(s.a,layer.compare),Unproject(s.b,layer.compare));}
        Vector3 centre=origin;centre[axis]+=offset;var normal=axis==0?Vector3.right:axis==1?Vector3.up:Vector3.forward;
        SetPlanes(avatar,compare,homePos,homeRot,centre,normal);
        Handles.color=new Color(.7f,.8f,1,.3f);Handles.DrawWireDisc(avatar.transform.TransformPoint(centre),avatar.transform.TransformDirection(normal),.25f);
        if(compare)Handles.DrawWireDisc(homePos+homeRot*centre,homeRot*normal,.25f);
    }
}
