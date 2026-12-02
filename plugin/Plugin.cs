using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using BepInEx;
using HarmonyLib;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Rendering;
using PeakWebcam.Media;
using PeakWebcam.Ui;

namespace PeakWebcam
{
    // PEAK Director (another mod by the same author) binds this plugin by reflection: static property Instance, instance
    // property Runtime typed WebcamRuntime. RuntimeAudit uses ScreenPanel.SetVisible and the
    // -peakWebcamAudit / -peakWebcamRenderAudit flags. Keep all of them.
    [BepInPlugin(Guid, "PEAK Webcam", Version)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string Guid = "black.peak.webcam";
#if LINUX_BRIDGE
        public const string Version="0.6.0";
#else
        public const string Version = "0.6.0";
#endif
        const string AuditFlag = "-peakWebcamAudit", RenderAuditFlag = "-peakWebcamRenderAudit";
        const int StageInput = 0, StageTick = 1, StageGui = 2, StageReport = 3, StageLate = 4, StageCursor = 5;
        static readonly string[] StageNames = { "input", "tick", "gui", "report", "late tick", "cursor" };
        Harmony harmony; WebcamSettings settings; WebcamRuntime runtime; SettingsDrawer screen; MenuHost host;
        bool disposed;
        double reportAt;
        readonly double[] faultAt = new double[6];
        public static Plugin Instance { get; private set; }
        public WebcamRuntime Runtime => runtime;
        // The settings drawer; RuntimeAudit needs Visible, ScreenRect and SetVisible(bool).
        public SettingsDrawer ScreenPanel => screen;
        public WebcamSettings Settings => settings;

        void Awake()
        {
            Instance = this;
            // Raise PUN's ChannelCount to 4 before PEAK's first connect; only ever raises.
            PhotonEventTransport.RequestChannels();
            LanguageSource.ApplySystem();
            settings = new WebcamSettings(Config);
            LanguageSource.Apply(settings, true);
            string[] args = Environment.GetCommandLineArgs();
            bool audit = Array.IndexOf(args, AuditFlag) >= 0 || Array.IndexOf(args, RenderAuditFlag) >= 0;
            if (audit) settings.Enabled.Value = false;
            string pluginDirectory = Path.GetDirectoryName(typeof(Plugin).Assembly.Location);
            SessionLog.Init(Path.Combine(pluginDirectory, "logs"), s => Logger.LogInfo(s));
            runtime = new WebcamRuntime(settings, pluginDirectory, s => SessionLog.Write(s), Path.Combine(Paths.ConfigPath, "black.peak.webcam.players.json"));
            screen = new SettingsDrawer(runtime, s => SessionLog.Write(s));
            runtime.Drawer = screen;
            // The drawer frees the cursor while visible; no restore of an old lock state on close.
            screen.Changed += _ => ForceCursor();
            host = gameObject.AddComponent<MenuHost>(); host.Drawer = screen; host.enabled = false;
            // InspectView is never restored at boot: the third-person view is a 10 s check only.
            harmony = new Harmony(Guid);
            try { InputGate.Install(harmony); } catch (Exception ex) { Logger.LogWarning("input gate unavailable: " + ex.Message); SessionLog.Write("input gate unavailable: " + ex); }
            InspectView.Install(harmony, s => { Logger.LogWarning(s); SessionLog.Write(s); });
            RenderVisibility.Hook(); RenderPipelineManager.endContextRendering += EndFrame;
            SessionLog.Write(DiagnosticsProbe.BootLine(ChannelInfo() + " schema=" + settings.Schema.Value.ToString(CultureInfo.InvariantCulture) + " migratedFrom=" + settings.MigratedFrom.ToString(CultureInfo.InvariantCulture) + (settings.Fresh ? " freshConfig" : "") + (audit ? " audit" : "")));
            Logger.LogInfo("PEAK Webcam " + BuildInfo.Full + " ready. " + Hotkeys.Display(HotkeyAction.Menu, settings) + " menu; " + Hotkeys.Display(HotkeyAction.Camera, settings) + " camera; " + Hotkeys.Display(HotkeyAction.Inspect, settings) + " inspection. Protocol " + WebcamProtocol.Version);
            if (audit) gameObject.AddComponent<RuntimeAudit>();
        }

        static string ChannelInfo()
        {
            try
            {
                var peer = Photon.Pun.PhotonNetwork.NetworkingClient?.LoadBalancingPeer;
                if (peer == null) return "channels=none";
                return "channelCount=" + peer.ChannelCount.ToString(CultureInfo.InvariantCulture) + " liveChannels=" + PhotonChannels.LiveChannels(peer).ToString(CultureInfo.InvariantCulture) + " peer=" + peer.PeerState;
            }
            catch (Exception ex) { return "channels=error:" + ex.GetType().Name; }
        }

        void ForceCursor() { if (screen != null && screen.Visible && Application.isFocused) { Cursor.lockState = CursorLockMode.None; Cursor.visible = true; } }
        void EndFrame(ScriptableRenderContext context, List<Camera> cameras) { try { ForceCursor(); } catch (Exception ex) { Fault(StageCursor, ex); } }

        void Update()
        {
            if (disposed || runtime == null) return;
            var diag = runtime.Diag;
            diag.Frame(Time.unscaledDeltaTime, GC.CollectionCount(0), MediaClock.Now);
            // Every stage is guarded on its own; nothing here turns the camera off.
            try { ReadInput(); } catch (Exception ex) { Fault(StageInput, ex); }
            long started = StageTimer.Start();
            try { runtime.Tick(); } catch (Exception ex) { Fault(StageTick, ex); }
            diag.Tick.Stop(started);
            try { host.enabled = screen.NeedsGui; } catch (Exception ex) { Fault(StageGui, ex); }
            try { ForceCursor(); } catch (Exception ex) { Fault(StageCursor, ex); }
            double now = MediaClock.Now;
            if (now >= reportAt)
            {
                reportAt = now + 15;
                try { SessionLog.Write(runtime.Report() + " " + diag.Report(now) + " " + DiagnosticsProbe.PhotonLine()); } catch (Exception ex) { Fault(StageReport, ex); }
            }
        }

        // Hotkey capture (rebinding) takes precedence: while it runs no mod hotkey and no ESC handling fires.
        void ReadInput()
        {
            if (Hotkeys.PumpCapture()) return;
            if (Hotkeys.WasPressed(HotkeyAction.Menu, settings)) screen.Toggle();
            else if (screen.Visible && Keyboard.current != null && Keyboard.current.escapeKey.wasPressedThisFrame) screen.HandleEscape();
            if (Hotkeys.WasPressed(HotkeyAction.Camera, settings))
            {
                bool on = !settings.Enabled.Value; runtime.SetCamera(on);
                Toasts.Show(on ? Strings.ToastCameraOn : Strings.ToastCameraOff, on ? ToastKind.Ok : ToastKind.Info);
            }
            // The inspect key is ignored while the menu is open (the View tab has its own button).
            if (!screen.Visible && Hotkeys.WasPressed(HotkeyAction.Inspect, settings)) InspectView.Toggle();
        }

        void LateUpdate()
        {
            if (disposed || runtime == null) return;
            long started = StageTimer.Start();
            try { runtime.LateTick(); } catch (Exception ex) { Fault(StageLate, ex); }
            runtime.Diag.LateTick.Stop(started);
            try { ForceCursor(); } catch (Exception ex) { Fault(StageCursor, ex); }
        }

        void Fault(int stage, Exception ex)
        {
            double now = MediaClock.Now;
            if (now < faultAt[stage]) return;
            faultAt[stage] = now + 5;
            Logger.LogError("PEAK Webcam " + StageNames[stage] + ": " + ex);
            SessionLog.Write("plugin error in " + StageNames[stage] + ": " + ex);
        }

        void OnApplicationFocus(bool focus) { if (focus) ForceCursor(); }
        void OnApplicationQuit() => Cleanup();
        void OnDestroy() => Cleanup();
        void Cleanup()
        {
            if (disposed) return; disposed = true;
            // The drawer first: it flushes pending settings and ends preview-only mode.
            try { screen?.Dispose(); } catch (Exception ex) { Logger.LogError(ex); }
            RenderPipelineManager.endContextRendering -= EndFrame;
            try { runtime?.Dispose(); } catch (Exception ex) { Logger.LogError(ex); }
            try { HeadBillboard.ClearPool(); } catch (Exception ex) { Logger.LogError(ex); }
            try { RenderVisibility.Unhook(); } catch (Exception ex) { Logger.LogError(ex); }
            try { harmony?.UnpatchSelf(); } catch (Exception ex) { Logger.LogError(ex); }
            Instance = null; SessionLog.Close();
        }
    }
}
