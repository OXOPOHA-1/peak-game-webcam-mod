using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace PeakWebcam
{
    // An ordinary bottom-up RGBA32 Texture2D (Unity convention) for one source. PEAK Director (another mod by the same author) binds
    // Remote.Texture.Texture by reflection: keep the class name and the Texture property.
    // Never hand one texture to two actors. Main thread only.
    public sealed class VideoTexture : IDisposable
    {
        public Texture2D Texture { get; private set; }

        // rgba is already bottom-up (decoder output with vflip): uploaded as is, no copy.
        public void UpdateBottomUp(byte[] rgba, int w, int h)
        {
            int count = Ensure(rgba, w, h);
            if (rgba.Length == count) Texture.LoadRawTextureData(rgba);
            else unsafe { fixed (byte* p = rgba) Texture.LoadRawTextureData((IntPtr)p, count); }
            Texture.Apply(false, false);
        }

        // rgba is top-down (capture preview): rows are flipped straight into the texture's own
        // CPU copy, with no managed scratch buffer.
        public void UpdateTopDown(byte[] rgba, int w, int h)
        {
            Ensure(rgba, w, h);
            int stride = w * 4;
            NativeArray<byte> target = Texture.GetRawTextureData<byte>();
            for (int row = 0; row < h; row++) NativeArray<byte>.Copy(rgba, row * stride, target, (h - 1 - row) * stride, stride);
            Texture.Apply(false, false);
        }

        int Ensure(byte[] rgba, int w, int h)
        {
            if (w <= 0 || h <= 0) throw new ArgumentException("Frame size " + w + "x" + h);
            int count = checked(w * h * 4);
            if (rgba == null || rgba.Length < count) throw new ArgumentException("Frame size mismatch");
            if (Texture == null || Texture.width != w || Texture.height != h)
            {
                Dispose();
                Texture = new Texture2D(w, h, TextureFormat.RGBA32, false, false) { name = "PEAK Webcam video", wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear, hideFlags = HideFlags.DontSave };
            }
            return count;
        }

        public void Dispose() { if (Texture != null) Object.Destroy(Texture); Texture = null; }
    }

    // One webcam disc/square above a head. The shader, a template material and both meshes are
    // shared; GameObjects are recycled through a small pool so a room join or a remote reset does
    // not create a burst of objects. Main thread only.
    public sealed class HeadBillboard : IDisposable
    {
        public const int Layer = 0;  // RenderVisibility skips cameras that cannot see this layer
        public const float CollapseSeconds = .25f;
        const int PoolLimit = 32;
        static readonly int BaseMapId = Shader.PropertyToID("_BaseMap"), MainTexId = Shader.PropertyToID("_MainTex"), BaseColorId = Shader.PropertyToID("_BaseColor");
        static Material template;
        static bool hasBaseMap, hasMainTex, hasBaseColor;
        static Mesh squareMesh, circleMesh;
        static readonly Stack<Parts> pool = new Stack<Parts>();

        sealed class Parts { public GameObject Root; public MeshFilter Filter; public MeshRenderer Renderer; public Material Material; }

        public readonly GameObject Root;
        public readonly MeshRenderer Renderer;
        readonly Parts parts;
        readonly Material material;
        Texture bound;
        DisplayShape shape = (DisplayShape)(-1);
        Vector3 anchor;
        float size = 1, brightness = 1, collapseStart;
        bool visible, collapsing, disposed;
        public bool IsSelf;
        public bool RequestedVisible => visible;
        public bool Collapsing => collapsing;
        // A disposed billboard's GameObject may already belong to a new billboard from the pool.
        internal bool Live => !disposed && Root != null && Renderer != null;

        public HeadBillboard(string name, bool self)
        {
            parts = Rent();
            Root = parts.Root; Renderer = parts.Renderer; material = parts.Material;
            Root.name = name; material.name = name + " material";
            Renderer.enabled = false; Root.SetActive(true);
            IsSelf = self;
            RenderVisibility.Register(this);
        }

        static Parts Rent()
        {
            while (pool.Count > 0) { var p = pool.Pop(); if (p.Root != null && p.Material != null) return p; Destroy(p); }
            return Create();
        }

        static Parts Create()
        {
            var root = new GameObject("PEAK Webcam billboard") { hideFlags = HideFlags.DontSave, layer = Layer }; Object.DontDestroyOnLoad(root);
            var p = new Parts { Root = root, Filter = root.AddComponent<MeshFilter>(), Renderer = root.AddComponent<MeshRenderer>(), Material = new Material(Template()) { hideFlags = HideFlags.DontSave } };
            var r = p.Renderer;
            r.sharedMaterial = p.Material; r.shadowCastingMode = ShadowCastingMode.Off; r.receiveShadows = false;
            r.lightProbeUsage = LightProbeUsage.Off; r.reflectionProbeUsage = ReflectionProbeUsage.Off; r.enabled = false;
            return p;
        }

        // Opaque URP Unlit, drawn after transparents so glass cannot bleed through the video.
        static Material Template()
        {
            if (template != null) return template;
            var shader = Shader.Find("Universal Render Pipeline/Unlit");
            if (shader == null) throw new InvalidOperationException("URP Unlit shader unavailable");
            var m = new Material(shader) { name = "PEAK Webcam template", hideFlags = HideFlags.DontSave, renderQueue = 3100 };
            void Set(string property, float value) { if (m.HasProperty(property)) m.SetFloat(property, value); }
            Set("_Surface", 0); Set("_AlphaClip", 0); Set("_SrcBlend", 1); Set("_DstBlend", 0); Set("_ZWrite", 1); Set("_Cull", 0);
            m.DisableKeyword("_SURFACE_TYPE_TRANSPARENT"); m.DisableKeyword("_ALPHATEST_ON");
            hasBaseMap = m.HasProperty(BaseMapId); hasMainTex = m.HasProperty(MainTexId); hasBaseColor = m.HasProperty(BaseColorId);
            if (hasBaseColor) m.SetColor(BaseColorId, Color.white);
            template = m;
            return m;
        }

        static Mesh MeshFor(DisplayShape value)
        {
            if (value == DisplayShape.Square)
            {
                if (squareMesh != null) return squareMesh;
                squareMesh = new Mesh { name = "PEAK Webcam square", hideFlags = HideFlags.DontSave };
                squareMesh.vertices = new[] { new Vector3(-.5f, -.5f, 0), new Vector3(-.5f, .5f, 0), new Vector3(.5f, .5f, 0), new Vector3(.5f, -.5f, 0) };
                squareMesh.uv = new[] { new Vector2(0, 0), new Vector2(0, 1), new Vector2(1, 1), new Vector2(1, 0) }; squareMesh.triangles = new[] { 0, 1, 2, 0, 2, 3 };
                squareMesh.RecalculateBounds();
                return squareMesh;
            }
            if (circleMesh != null) return circleMesh;
            const int n = 64; var vertices = new Vector3[n + 1]; var uv = new Vector2[n + 1]; var triangles = new int[n * 3]; uv[0] = new Vector2(.5f, .5f);
            for (int i = 0; i < n; i++)
            {
                float angle = i * Mathf.PI * 2 / n; vertices[i + 1] = new Vector3(Mathf.Cos(angle) * .5f, Mathf.Sin(angle) * .5f, 0);
                uv[i + 1] = new Vector2(vertices[i + 1].x + .5f, vertices[i + 1].y + .5f);
                triangles[i * 3] = 0; triangles[i * 3 + 1] = (i + 1) % n + 1; triangles[i * 3 + 2] = i + 1;
            }
            circleMesh = new Mesh { name = "PEAK Webcam circle", hideFlags = HideFlags.DontSave, vertices = vertices, uv = uv, triangles = triangles };
            circleMesh.RecalculateBounds();
            return circleMesh;
        }

        // Shows the billboard at full size (cancels a running collapse). Call every frame it is shown.
        public void Configure(Texture texture, Vector3 anchor, float size, DisplayShape requested)
        {
            if (disposed) return;
            this.anchor = anchor; this.size = size; collapsing = false;
            Root.transform.position = anchor; Root.transform.localScale = new Vector3(size, size, 1);
            if (!ReferenceEquals(texture, bound))
            {
                bound = texture;
                if (hasBaseMap) material.SetTexture(BaseMapId, texture);
                if (hasMainTex) material.SetTexture(MainTexId, texture);
            }
            if (shape != requested) { shape = requested; parts.Filter.sharedMesh = MeshFor(requested); }
            visible = texture != null;
        }

        // Picture brightness 0..1 through _BaseColor (the material is opaque, so no alpha fades).
        public void SetDim(float value)
        {
            if (disposed) return;
            value = Mathf.Clamp01(value);
            if (Mathf.Abs(value - brightness) < .002f) return;
            brightness = value;
            if (hasBaseColor) material.SetColor(BaseColorId, new Color(value, value, value, 1));
        }

        // Scales the billboard down to nothing over CollapseSeconds, then hides it. Call every frame
        // while the remote should disappear; the anchor keeps following the head meanwhile.
        public void Collapse(Vector3 anchor) { this.anchor = anchor; Collapse(); }
        public void Collapse()
        {
            if (disposed || !visible) return;
            float now = Time.unscaledTime;
            if (!collapsing) { collapsing = true; collapseStart = now; }
            float k = 1 - (now - collapseStart) / CollapseSeconds;
            if (k <= 0) { Hide(); return; }
            Root.transform.position = anchor; Root.transform.localScale = new Vector3(size * k, size * k, 1);
        }

        public void Hide() { visible = false; collapsing = false; if (!disposed && Renderer != null) Renderer.enabled = false; }

        public void ForCamera(Camera camera)
        {
            if (disposed || Root == null || Renderer == null || camera == null) return;
            bool main = camera == RenderVisibility.GameCamera;
            Renderer.enabled = visible && (!IsSelf || !main || InspectView.Enabled);
            if (!Renderer.enabled) return;
            // Reflection cameras can override their view matrix independently of transform.
            var inverse = camera.worldToCameraMatrix.inverse;
            Vector3 eye = inverse.MultiplyPoint(Vector3.zero);
            Vector3 away = Root.transform.position - eye;
            if (away.sqrMagnitude < 1e-8f) return;
            // Keep the video upright in the world, like the avatar. Photo-booth
            // cameras can be rolled and compensate that in their screen output;
            // inheriting camera-up rotates the video a second time.
            Vector3 up = Vector3.ProjectOnPlane(Vector3.up, away.normalized);
            if (up.sqrMagnitude < 1e-8f) up = Vector3.ProjectOnPlane(Vector3.forward, away.normalized);
            Root.transform.rotation = Quaternion.LookRotation(away, up);
        }

        // Returns the GameObject to the pool (texture reference cleared) or destroys it.
        public void Dispose()
        {
            if (disposed) return;
            Hide(); disposed = true; RenderVisibility.Unregister(this);
            if (Root == null || material == null) return;
            if (hasBaseMap) material.SetTexture(BaseMapId, null);
            if (hasMainTex) material.SetTexture(MainTexId, null);
            if (hasBaseColor) material.SetColor(BaseColorId, Color.white);
            if (pool.Count < PoolLimit) { Root.SetActive(false); Root.transform.localScale = Vector3.one; pool.Push(parts); }
            else Destroy(parts);
        }

        static void Destroy(Parts p) { if (p.Material != null) Object.Destroy(p.Material); if (p.Root != null) Object.Destroy(p.Root); }

        // Destroys pooled objects (plugin shutdown). Live billboards are unaffected.
        public static void ClearPool() { while (pool.Count > 0) Destroy(pool.Pop()); }
    }

    // Per-camera visibility and orientation: the own billboard stays out of the first-person
    // camera (but shows in mirrors and the photo booth), and every camera sees the video upright.
    public static class RenderVisibility
    {
        struct Saved { public HeadBillboard Billboard; public bool Enabled; public Quaternion Rotation; }
        sealed class Pass { public Camera Camera; public readonly List<Saved> States = new List<Saved>(); }
        const int LayerMask = 1 << HeadBillboard.Layer;
        static readonly List<HeadBillboard> all = new List<HeadBillboard>();
        static readonly Stack<Pass> passes = new Stack<Pass>(), spare = new Stack<Pass>();
        static bool hooked;
        public static Camera GameCamera;
        public static void Hook() { if (hooked) return; hooked = true; RenderPipelineManager.beginCameraRendering += Begin; RenderPipelineManager.endCameraRendering += End; }
        public static void Unhook() { if (!hooked) return; hooked = false; RenderPipelineManager.beginCameraRendering -= Begin; RenderPipelineManager.endCameraRendering -= End; while (passes.Count > 0) Recycle(passes.Pop()); }
        public static void Register(HeadBillboard b) { if (!all.Contains(b)) all.Add(b); }
        public static void Unregister(HeadBillboard b) => all.Remove(b);
        static void Begin(ScriptableRenderContext context, Camera camera)
        {
            // Cameras that cannot draw the billboard layer (UI, overlays) need no pass at all.
            if (all.Count == 0 || camera == null || (camera.cullingMask & LayerMask) == 0) return;
            var pass = spare.Count > 0 ? spare.Pop() : new Pass(); pass.Camera = camera;
            for (int i = 0; i < all.Count; i++) { var b = all[i]; if (!b.Live) continue; pass.States.Add(new Saved { Billboard = b, Enabled = b.Renderer.enabled, Rotation = b.Root.transform.rotation }); b.ForCamera(camera); }
            passes.Push(pass);
        }
        static void End(ScriptableRenderContext context, Camera camera)
        {
            if (passes.Count == 0 || passes.Peek().Camera != camera) return;
            var pass = passes.Pop();
            for (int i = 0; i < pass.States.Count; i++) { var s = pass.States[i]; var b = s.Billboard; if (!b.Live) continue; b.Renderer.enabled = s.Enabled && b.RequestedVisible; b.Root.transform.rotation = s.Rotation; }
            Recycle(pass);
        }
        static void Recycle(Pass pass) { pass.Camera = null; pass.States.Clear(); spare.Push(pass); }
    }
}
