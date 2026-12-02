using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using PeakWebcam.Media;
using Object = UnityEngine.Object;

namespace PeakWebcam
{
    public sealed class RuntimeAudit : MonoBehaviour
    {
        readonly List<object> checks = new List<object>();
        string output;
        bool failed;
        IEnumerator Start()
        {
            output = Path.Combine(Path.GetDirectoryName(typeof(Plugin).Assembly.Location), "audit"); Directory.CreateDirectory(output);
            bool renderOnly = Array.IndexOf(Environment.GetCommandLineArgs(), "-peakWebcamRenderAudit") >= 0;
            var sequence = renderOnly ? RenderOnly() : Run(); bool more;
            while (true)
            {
                try { more = sequence.MoveNext(); } catch (Exception ex) { failed = true; Debug.LogError("PWC_AUDIT_FAIL " + ex); checks.Add(new { test = "exception", passed = false, detail = ex.ToString() }); break; }
                if (!more) break; yield return sequence.Current;
            }
            Plugin.Instance?.Runtime.Shutdown(); Plugin.Instance?.ScreenPanel.SetVisible(false);
            File.WriteAllText(Path.Combine(output, renderOnly ? "reflection-audit.json" : "runtime-audit.json"), JsonConvert.SerializeObject(new { passed = !failed, version = Plugin.Version, checks, boundary = renderOnly ? "Real PEAK RenderTexture tests with rolled, reflected and off-centre camera views; no physical camera or two-account test." : "Real PEAK Mono/Unity rendering and hardware capture; no second account or live remote network." }, Formatting.Indented));
            Debug.Log("PWC_AUDIT_COMPLETE passed=" + !failed);
            Application.Quit();
        }
        static string ArgAfter(string name)
        { var args = Environment.GetCommandLineArgs(); int at = Array.IndexOf(args, name); return at >= 0 && at + 1 < args.Length ? args[at + 1] : null; }
        void Check(bool ok, string test, string detail = "")
        { checks.Add(new { test, passed = ok, detail }); Debug.Log("PWC_AUDIT " + test + " " + ok + " " + detail); if (!ok) throw new InvalidOperationException(test + ": " + detail); }
        IEnumerator Wait(Func<bool> predicate, double timeout, string message)
        { double end = MediaClock.Now + timeout; while (MediaClock.Now < end) { if (predicate()) yield break; yield return null; } throw new TimeoutException(message); }
        IEnumerator Run()
        {
            Application.runInBackground = true;
            var plugin = Plugin.Instance; var r = plugin.Runtime; var s = plugin.Settings;
            yield return new WaitForSecondsRealtime(12);
            // The user's quality choice and dock are restored at the end. Custom makes Size/SendFps/BitrateKbps
            // the effective values (Auto would substitute its tier); the self preview is uploaded
            // even without a local character (main menu).
            var savedPreset = s.Preset.Value; int savedSize = s.Size.Value, savedFps = s.SendFps.Value, savedKbps = s.BitrateKbps.Value; float savedX = s.MenuX.Value, savedY = s.MenuY.Value;
            string savedDevice = s.DeviceName.Value; bool savedShowSelf = s.ShowSelf.Value, savedReceive = s.Receive.Value, savedBroadcast = s.Broadcast.Value; int savedTab = s.LastTab.Value;
            bool shotsOnly = Array.IndexOf(Environment.GetCommandLineArgs(), "-peakWebcamShots") >= 0;
            // Optional for the screenshots: -peakWebcamImage <file> shows a picture as the camera,
            // -peakWebcamLang en|ru|uk fixes the menu language. Both are restored at the end.
            string shotImage = ArgAfter("-peakWebcamImage"), shotLang = ArgAfter("-peakWebcamLang");
            var savedLanguage = s.Language.Value;
            if (shotLang != null) { s.Language.Value = shotLang == "ru" ? UiLanguage.Russian : shotLang == "uk" ? UiLanguage.Ukrainian : UiLanguage.English; LanguageSource.Apply(s, true); }
            r.ForcePreview = true;
            s.Preset.Value = QualityPreset.Custom; s.Size.Value = 240; s.SendFps.Value = 15; s.BitrateKbps.Value = 240; s.ShowSelf.Value = true; s.ThirdPersonTest.Value = false; InspectView.Enabled = false;
            r.SyntheticInput = shotsOnly && shotImage != null ? MediaRequest.ImagePrefix + shotImage : "testsrc2=size=320x240:rate=30"; r.SetCamera(true);
            var wait = Wait(() => r.Media.State == "running" && r.SelfPreview != null, 20, "synthetic running: " + r.Error); while (wait.MoveNext()) yield return wait.Current;
            yield return new WaitForSecondsRealtime(5);
            // Capture is decimated to SendFps inside ffmpeg: a 30 fps synthetic source delivers about 15.
            Check(r.CaptureRate > 12 && r.CaptureRate < 22, "capture cadence decimated to SendFps", r.CaptureRate.ToString("F2"));
            Check(r.EncodeRate > 12, "encode cadence", r.EncodeRate.ToString("F2"));
            Check(r.UpdateMs < 20, "main-thread cost", r.UpdateMs.ToString("F2"));

            // Soft switch: a settings change publishes a new stream id without Stop.
            long before = r.Transport.PublishedStream;
            Check(before > 0, "synthetic stream published", before.ToString());
            bool zero = false, previewLost = false;
            s.BitrateKbps.Value = 300; r.Apply();
            double switchEnd = MediaClock.Now + 20;
            while (MediaClock.Now < switchEnd && !(r.Transport.PublishedStream != before && r.Transport.PublishedStream > 0 && r.Media.State == "running" && r.Media.Encoded > 0))
            {
                if (r.Transport.PublishedStream == 0) zero = true;
                if (r.SelfPreview == null) previewLost = true;
                yield return null;
            }
            long after = r.Transport.PublishedStream;
            Check(!zero && after > 0 && after != before, "settings change keeps Transport.PublishedStream non-zero (soft switch, new id)", before + " -> " + after + (zero ? " (went to 0)" : ""));
            Check(!previewLost, "soft switch keeps the self preview until the new stream's first frame");
            Check(r.Transport.Stats.StopsSent == 0, "soft switch sent no Stop", r.Transport.Stats.StopsSent.ToString());
            s.BitrateKbps.Value = 240; r.Apply();
            wait = Wait(() => r.Media.State == "running" && r.SelfPreview != null, 20, "synthetic after switch: " + r.Error); while (wait.MoveNext()) yield return wait.Current;

            // Exercise the actual menu-key path using an isolated Unity input device. The keys come from
            // [Hotkeys]; the window is put back in the centre for the centring check.
            Key menuKey = Hotkeys.KeyOf(HotkeyAction.Menu, s), cameraKey = Hotkeys.KeyOf(HotkeyAction.Camera, s);
            if (menuKey == Key.None) menuKey = Key.F4;
            if (cameraKey == Key.None) cameraKey = Key.F3;
            s.MenuX.Value = -1f; s.MenuY.Value = -1f;
            var previous = Keyboard.current; var keyboard = InputSystem.AddDevice<Keyboard>(); keyboard.MakeCurrent();
            for (int round = 0; round < 2; round++)
            {
                InputSystem.QueueStateEvent(keyboard, new KeyboardState(menuKey)); yield return null; yield return null;
                InputSystem.QueueStateEvent(keyboard, new KeyboardState()); yield return null; yield return null;
                Check(plugin.ScreenPanel.Visible, "F4 opens " + round);
                Check(Cursor.visible && Cursor.lockState == CursorLockMode.None, "menu cursor " + round, Cursor.visible + "/" + Cursor.lockState);
                yield return new WaitForEndOfFrame();
                Rect rect = plugin.ScreenPanel.ScreenRect;
                Check(Math.Abs(rect.center.x - Screen.width * .5f) < 2 && Math.Abs(rect.center.y - Screen.height * .5f) < 2, "menu centred " + round, rect.ToString());
                if (round == 0) ScreenCapture.CaptureScreenshot(Path.Combine(output, "menu.png"));
                InputSystem.QueueStateEvent(keyboard, new KeyboardState(menuKey)); yield return null; yield return null;
                InputSystem.QueueStateEvent(keyboard, new KeyboardState()); yield return null; yield return null;
                Check(!plugin.ScreenPanel.Visible, "F4 closes " + round);
            }
            // A window dragged into a corner stays on screen. The rectangle is computed in OnGUI,
            // which first runs on the frame after SetVisible.
            s.MenuX.Value = 1f; s.MenuY.Value = 1f;
            plugin.ScreenPanel.SetVisible(true); yield return null; yield return null; yield return new WaitForEndOfFrame();
            Rect dragged = plugin.ScreenPanel.ScreenRect;
            Check(dragged.xMin >= 0 && dragged.yMin >= 0 && dragged.xMax <= Screen.width + 1 && dragged.yMax <= Screen.height + 1 && dragged.center.x > Screen.width * .5f, "dragged menu stays inside the screen", dragged.ToString());
            s.MenuX.Value = -1f; s.MenuY.Value = -1f;
            // One picture of every tab (and of its end when it scrolls) for visual review; with the
            // settings a new player starts from.
            if (shotsOnly) { s.Preset.Value = QualityPreset.Auto; s.DeviceName.Value = ""; }
            yield return new WaitForSecondsRealtime(.5f);
            for (int tabIndex = 0; tabIndex < 6; tabIndex++)
            {
                plugin.ScreenPanel.ShowTab(tabIndex, false); yield return new WaitForSecondsRealtime(.4f); yield return new WaitForEndOfFrame();
                ScreenCapture.CaptureScreenshot(Path.Combine(output, "tab-" + tabIndex + ".png")); yield return null; yield return null;
                if (plugin.ScreenPanel.TabOverflows)
                {
                    plugin.ScreenPanel.ShowTab(tabIndex, true); yield return new WaitForSecondsRealtime(.3f); yield return new WaitForEndOfFrame();
                    ScreenCapture.CaptureScreenshot(Path.Combine(output, "tab-" + tabIndex + "-end.png")); yield return null; yield return null;
                }
            }
            plugin.ScreenPanel.ShowTab(savedTab, false);
            plugin.ScreenPanel.SetVisible(false); yield return null; yield return null;
            if (shotsOnly)
            {
                InputSystem.RemoveDevice(keyboard); previous?.MakeCurrent();
                r.SetCamera(false); wait = Wait(() => r.Media.Stopped, 5, "shots stop"); while (wait.MoveNext()) yield return wait.Current;
                r.SyntheticInput = null; r.ForcePreview = false;
                s.Preset.Value = savedPreset; s.Size.Value = savedSize; s.SendFps.Value = savedFps; s.BitrateKbps.Value = savedKbps; s.MenuX.Value = savedX; s.MenuY.Value = savedY; s.LastTab.Value = savedTab;
                s.Enabled.Value = false; s.DeviceName.Value = savedDevice; s.ShowSelf.Value = savedShowSelf; s.Language.Value = savedLanguage; s.Save();
                yield break;
            }
            InputSystem.QueueStateEvent(keyboard, new KeyboardState(cameraKey)); yield return null; yield return null;
            InputSystem.QueueStateEvent(keyboard, new KeyboardState()); yield return null;
            Check(!s.Enabled.Value && r.SelfPreview == null, "F3 turns camera OFF and clears preview");
            wait = Wait(() => r.Media.Stopped, 5, "F3 release"); while (wait.MoveNext()) yield return wait.Current;
            Check(r.Transport.PublishedStream == 0, "F3 OFF clears publication");
            InputSystem.QueueStateEvent(keyboard, new KeyboardState(cameraKey)); yield return null; yield return null;
            InputSystem.QueueStateEvent(keyboard, new KeyboardState()); yield return null;
            wait = Wait(() => r.Media.State == "running" && r.SelfPreview != null, 20, "F3 reopen"); while (wait.MoveNext()) yield return wait.Current;
            Check(s.Enabled.Value, "F3 enables camera again");
            Check(r.Transport.PublishedStream > after, "camera ON after OFF publishes a new stream id", after + " -> " + r.Transport.PublishedStream);
            InputSystem.RemoveDevice(keyboard); previous?.MakeCurrent();
            // The menu frees a locked cursor while open; it does not restore the old lock state.
            var oldLock = Cursor.lockState; bool oldVisible = Cursor.visible;
            Cursor.lockState = CursorLockMode.Locked; Cursor.visible = false;
            plugin.ScreenPanel.SetVisible(true); Check(Cursor.visible && Cursor.lockState == CursorLockMode.None, "menu releases locked cursor");
            plugin.ScreenPanel.SetVisible(false);
            Cursor.lockState = oldLock; Cursor.visible = oldVisible;
            var visual = RenderCases(); while (visual.MoveNext()) yield return visual.Current;

            r.SetCamera(false); Check(r.SelfPreview == null, "OFF clears preview immediately");
            wait = Wait(() => r.Media.Stopped, 5, "synthetic stop"); while (wait.MoveNext()) yield return wait.Current;
            Check(r.Transport.PublishedStream == 0, "OFF clears publication");
            r.SyntheticInput = null; s.DeviceName.Value = ""; r.SetCamera(true);
            wait = Wait(() => r.Media.State == "running", 40, "physical camera: " + r.Error); while (wait.MoveNext()) yield return wait.Current;
            yield return new WaitForSecondsRealtime(6);
            Check(r.CaptureRate > 10, "physical camera cadence", r.CameraDevice + " " + r.CaptureRate.ToString("F2"));
            long oldFrames = r.Media.Captured; s.Size.Value = 320; r.Apply();
            wait = Wait(() => r.Media.State == "running" && r.SelfPreview != null && r.SelfPreview.width == 320, 30, "live settings apply"); while (wait.MoveNext()) yield return wait.Current;
            Check(r.Media.Captured > oldFrames, "live camera settings applied without stale texture");
            r.SetCamera(false); wait = Wait(() => r.Media.Stopped, 5, "physical stop"); while (wait.MoveNext()) yield return wait.Current;
            Check(r.SelfPreview == null && string.IsNullOrEmpty(r.CameraDevice), "physical release and display clear");
            r.SetCamera(true); wait = Wait(() => r.Media.State == "running", 30, "physical reopen"); while (wait.MoveNext()) yield return wait.Current;
            Check(r.Media.State == "running", "physical reopen after OFF");
            r.SetCamera(false); wait = Wait(() => r.Media.Stopped, 5, "final stop"); while (wait.MoveNext()) yield return wait.Current;
            r.ForcePreview = false;
            s.Preset.Value = savedPreset; s.Size.Value = savedSize; s.SendFps.Value = savedFps; s.BitrateKbps.Value = savedKbps; s.MenuX.Value = savedX; s.MenuY.Value = savedY;
            s.Enabled.Value = false; s.DeviceName.Value = savedDevice; s.ShowSelf.Value = savedShowSelf; s.Receive.Value = savedReceive; s.Broadcast.Value = savedBroadcast; s.LastTab.Value = savedTab; s.ThirdPersonTest.Value = false; s.Save();
        }
        IEnumerator RenderOnly()
        {
            Application.runInBackground = true;
            yield return new WaitForSecondsRealtime(12);
            var visual = RenderCases(); while (visual.MoveNext()) yield return visual.Current;
        }
        IEnumerator RenderCases()
        {
            var root = new GameObject("Webcam render audit"); Object.DontDestroyOnLoad(root); var camera = root.AddComponent<Camera>();
            var dataType = Type.GetType("UnityEngine.Rendering.Universal.UniversalAdditionalCameraData, Unity.RenderPipelines.Universal.Runtime");
            if (dataType != null) root.AddComponent(dataType);
            camera.clearFlags = CameraClearFlags.SolidColor; camera.backgroundColor = Color.black; camera.nearClipPlane = .05f; camera.farClipPlane = 10; camera.fieldOfView = 50; camera.depth = 500;
            camera.transform.position = new Vector3(1000, 1000, 1003); camera.transform.rotation = Quaternion.LookRotation(Vector3.back, Vector3.up);
            var target = new RenderTexture(128, 128, 24); target.Create(); camera.targetTexture = target;
            var texture = new VideoTexture(); var bytes = new byte[64 * 64 * 4]; for (int i = 0; i < bytes.Length; i += 4) { bytes[i] = 240; bytes[i + 1] = 20; bytes[i + 2] = 10; bytes[i + 3] = 255; }
            texture.UpdateTopDown(bytes, 64, 64);
            var b = new HeadBillboard("Webcam audit disc", true); b.Configure(texture.Texture, new Vector3(1000, 1000, 1000), 1.2f, DisplayShape.Circle);
            // Runtime LateTick updates GameCamera each frame; temporarily mark this as
            // ordinary camera and verify rendering, then test the method's camera policy.
            b.IsSelf = false;
            yield return new WaitForEndOfFrame(); yield return new WaitForEndOfFrame();
            var image = Read(target); var center = image.GetPixel(64, 64);
            Check(center.r > .5f && center.g < .3f, "opaque red, correct RGBA", center.ToString());
            Check(image.GetPixel(8, 8).r < .05f, "circle outside stays clear"); Object.Destroy(image);
            // Opaque webcam must cover the glass draw underneath it, including dark pixels.
            var glass = GameObject.CreatePrimitive(PrimitiveType.Quad); Object.DontDestroyOnLoad(glass); glass.name = "Audit transparent glass"; glass.transform.position = new Vector3(1000, 1000, 1000.2f); glass.transform.localScale = Vector3.one * 1.5f;
            var mat = new Material(Shader.Find("Universal Render Pipeline/Unlit")) { renderQueue = 3000 };
            mat.SetFloat("_Surface", 1); mat.SetFloat("_SrcBlend", 5); mat.SetFloat("_DstBlend", 10); mat.SetFloat("_ZWrite", 0); mat.SetFloat("_Cull", 0); mat.SetColor("_BaseColor", new Color(0, 0, 1, .5f)); mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            glass.GetComponent<Renderer>().sharedMaterial = mat;
            yield return new WaitForEndOfFrame(); image = Read(target); center = image.GetPixel(64, 64); Check(center.r > .8f && center.b < .15f, "transparent glass cannot bleed through webcam", center.ToString()); Object.Destroy(image);
            Object.Destroy(glass); Object.Destroy(mat);
            // RemotePresence dims a frozen picture through _BaseColor; the material stays opaque.
            Color bright = center; b.SetDim(RemotePresence.DimBrightness);
            yield return new WaitForEndOfFrame(); yield return new WaitForEndOfFrame(); image = Read(target); center = image.GetPixel(64, 64); Object.Destroy(image);
            Check(center.r < bright.r * .9f && center.r > .2f && center.b < .15f, "dimmed picture is darker but still drawn", bright + " -> " + center);
            b.SetDim(1f);
            for (int y = 0; y < 64; y++) for (int x = 0; x < 64; x++) { int i = (y * 64 + x) * 4; bytes[i] = (byte)(y < 32 ? 240 : 10); bytes[i + 2] = (byte)(y < 32 ? 10 : 240); }
            texture.UpdateTopDown(bytes, 64, 64);
            yield return new WaitForEndOfFrame(); yield return new WaitForEndOfFrame(); image = Read(target);
            Color baselineTop = SampleWorld(image, camera, new Vector3(1000, 1000.2f, 1000));
            Color baselineBottom = SampleWorld(image, camera, new Vector3(1000, 999.8f, 1000));
            File.WriteAllBytes(Path.Combine(output, "camera-upright.png"), image.EncodeToPNG()); Object.Destroy(image);
            Check(baselineTop.r > .8f && baselineBottom.b > .8f, "video upright: red top, blue bottom", "upper=" + baselineTop + " lower=" + baselineBottom);
            Quaternion baseRotation = camera.transform.rotation;
            foreach (float roll in new[] { 180f, 90f, -90f })
            {
                camera.transform.rotation = baseRotation * Quaternion.AngleAxis(roll, Vector3.forward);
                yield return new WaitForEndOfFrame(); yield return new WaitForEndOfFrame();
                image = Read(target);
                Color upper = SampleWorld(image, camera, new Vector3(1000, 1000.2f, 1000));
                Color lower = SampleWorld(image, camera, new Vector3(1000, 999.8f, 1000));
                File.WriteAllBytes(Path.Combine(output, "camera-roll-" + roll + ".png"), image.EncodeToPNG());
                Object.Destroy(image);
                Check(upper.r > .8f && upper.b < .2f && lower.b > .8f && lower.r < .2f, "world-upright video with camera roll " + roll, "upper=" + upper + " lower=" + lower);
            }
            camera.transform.rotation = baseRotation;
            camera.projectionMatrix = Matrix4x4.Frustum(-.021f, .031f, -.027f, .021f, .05f, 10);
            yield return new WaitForEndOfFrame(); yield return new WaitForEndOfFrame();
            image = Read(target);
            Check(SampleWorld(image, camera, new Vector3(1000, 1000.2f, 1000)).r > .8f && SampleWorld(image, camera, new Vector3(1000, 999.8f, 1000)).b > .8f, "off-centre projection preserves world upright video"); Object.Destroy(image);
            camera.ResetProjectionMatrix();
            b.IsSelf = true; RenderVisibility.GameCamera = camera; InspectView.Enabled = false; b.ForCamera(camera); Check(!b.Renderer.enabled, "own video hidden from first-person camera");
            var mirrorObject = new GameObject("Mirror audit camera"); Object.DontDestroyOnLoad(mirrorObject); var mirror = mirrorObject.AddComponent<Camera>(); mirror.enabled = false;
            mirror.CopyFrom(camera); mirror.enabled = false;
            if (dataType != null) mirrorObject.AddComponent(dataType);
            Matrix4x4 reflection = Matrix4x4.Translate(new Vector3(1000, 0, 0)) * Matrix4x4.Scale(new Vector3(-1, 1, 1)) * Matrix4x4.Translate(new Vector3(-1000, 0, 0));
            mirror.worldToCameraMatrix = camera.worldToCameraMatrix * reflection;
            b.ForCamera(mirror); Check(b.Renderer.enabled, "own video visible to reflection camera");
            Vector3 eye = mirror.worldToCameraMatrix.inverse.MultiplyPoint(Vector3.zero);
            float facing = Vector3.Dot(b.Root.transform.forward, (b.Root.transform.position - eye).normalized);
            Check(facing > .999f, "billboard uses reflection view matrix", facing.ToString("F4"));
            camera.enabled = false; mirror.enabled = true;
            yield return new WaitForEndOfFrame(); yield return new WaitForEndOfFrame();
            image = Read(target);
            Check(SampleWorld(image, mirror, new Vector3(1000, 1000.2f, 1000)).r > .8f && SampleWorld(image, mirror, new Vector3(1000, 999.8f, 1000)).b > .8f, "reflection pixels preserve world upright video");
            File.WriteAllBytes(Path.Combine(output, "reflection-upright.png"), image.EncodeToPNG()); Object.Destroy(image);
            b.Hide(); b.ForCamera(mirror); Check(!b.Renderer.enabled, "hidden video never resurrects in mirror");
            b.IsSelf = false; b.Configure(texture.Texture, new Vector3(1000, 1000, 1000), 1.2f, DisplayShape.Square);
            // Stalled remotes scale down over 0.25 s and then hide; never an alpha fade.
            double collapseEnd = MediaClock.Now + .4;
            while (MediaClock.Now < collapseEnd) { b.Collapse(new Vector3(1000, 1000, 1000)); yield return null; }
            Check(!b.RequestedVisible && !b.Collapsing, "collapse hides the billboard within 0.4 s");
            yield return new WaitForEndOfFrame(); image = Read(target); Check(image.GetPixel(64, 64).r < .05f, "collapsed billboard stops drawing"); Object.Destroy(image);
            b.Configure(texture.Texture, new Vector3(1000, 1000, 1000), 1.2f, DisplayShape.Square);
            b.Dispose(); yield return new WaitForEndOfFrame(); image = Read(target); Check(image.GetPixel(64, 64).r < .05f, "disposed billboard stops drawing"); Object.Destroy(image);
            texture.Dispose(); camera.targetTexture = null; target.Release(); Object.Destroy(target); Object.Destroy(root); Object.Destroy(mirrorObject);
        }
        static Texture2D Read(RenderTexture target)
        { var old = RenderTexture.active; RenderTexture.active = target; var image = new Texture2D(target.width, target.height, TextureFormat.RGBA32, false); image.ReadPixels(new Rect(0, 0, target.width, target.height), 0, 0); image.Apply(); RenderTexture.active = old; return image; }
        static Color SampleWorld(Texture2D image, Camera camera, Vector3 point)
        {
            Vector3 viewport = camera.WorldToViewportPoint(point);
            if (viewport.z <= 0 || viewport.x < 0 || viewport.x >= 1 || viewport.y < 0 || viewport.y >= 1) throw new InvalidOperationException("Audit marker outside camera view");
            return image.GetPixel(Mathf.FloorToInt(viewport.x * image.width), Mathf.FloorToInt(viewport.y * image.height));
        }
    }
}
