using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Photon.Pun;
using UnityEngine;
using PeakWebcam.Media;
using PeakWebcam.Ui;

namespace PeakWebcam
{
    public enum StreamAction { None, Start, Switch, Adopt, Stop }

    // Local stream-id policy. Pure; WebcamRuntime feeds it once per Update and then
    // (1) sends Stop when StopPending, (2) requests capture per the returned action, (3) publishes
    // Outgoing. Rules:
    //  - any capture-config change (or a forced restart) is a SOFT switch: new id, no Stop;
    //  - Stop only on camera OFF (and preview end), Broadcast off / preview-only, or a final capture
    //    error lasting FinalErrorStop seconds (quit/leave are the transport's job);
    //  - after any Stop the next published id is a new one: a stopped id is never reused.
    public sealed class StreamLifecycle
    {
        public const double FinalErrorStop = 5;
        public const string ReasonOff = "camera off", ReasonBroadcastOff = "broadcast off", ReasonFinalError = "final capture error";
        long generation;
        string key = "";
        bool active, retired, errorStopped;
        double downSince = -1;

        public StreamLifecycle(long seed) { generation = Math.Max(1, seed); }

        public long Generation => generation;          // stream id of the current capture request
        public bool Active => active;                  // a capture request is outstanding
        public long Outgoing { get; private set; }     // stream id to publish this frame, 0 = none
        public bool StopPending { get; private set; }  // send Stop (transport.StopBroadcast) before publishing Outgoing
        public string StopReason { get; private set; } = "";
        public long Started { get; private set; }      // stream ids handed out so far
        public bool Down => downSince >= 0;            // the capture has not been publishing since DownSince
        public double DownSince => downSince;

        long Next() { generation++; Started++; return generation; }

        // wantCapture: Enabled || preview-only. wantBroadcast: Enabled && Broadcast && !preview-only.
        // mediaKey: MediaRequest.Key of the desired configuration. publishing: CaptureService.Publishing.
        public StreamAction Update(double now, bool wantCapture, bool wantBroadcast, string mediaKey, bool force, bool publishing)
        {
            StopPending = false;
            if (!wantCapture)
            {
                downSince = -1; errorStopped = false; retired = false;
                Outgoing = 0;
                if (!active) return StreamAction.None;
                active = false; StopPending = true; StopReason = ReasonOff;
                return StreamAction.Stop;
            }
            var action = StreamAction.None;
            mediaKey = mediaKey ?? "";
            if (!active) { Next(); key = mediaKey; active = true; action = StreamAction.Start; }
            else if (force || !string.Equals(mediaKey, key, StringComparison.Ordinal)) { Next(); key = mediaKey; action = StreamAction.Switch; }
            if (action != StreamAction.None) { downSince = -1; errorStopped = false; retired = false; }
            else if (publishing) { downSince = -1; errorStopped = false; }
            else if (downSince < 0) downSince = now;
            else if (!errorStopped && wantBroadcast && now - downSince >= FinalErrorStop)
            {
                // The stream really is gone: tell receivers, and retire the id. CaptureService adopts the
                // new id without a restart while it is in final-error back-off.
                errorStopped = true; StopPending = true; StopReason = ReasonFinalError; Next(); retired = false;
                action = StreamAction.Adopt;
            }
            if (!wantBroadcast)
            {
                if (Outgoing > 0) { StopPending = true; StopReason = ReasonBroadcastOff; retired = true; }
            }
            else if (retired && action == StreamAction.None) { Next(); retired = false; action = StreamAction.Adopt; }
            bool down = downSince >= 0 && now - downSince >= FinalErrorStop;
            Outgoing = wantBroadcast && !down ? generation : 0;
            return action;
        }

        // The caller already stopped capture and broadcast (SetCamera(false), Shutdown): forget the
        // current id so the next start uses a fresh one.
        public void Halt() { active = false; Outgoing = 0; downSince = -1; errorStopped = false; retired = false; StopPending = false; }
    }

    // The per-frame glue between capture (CaptureService), the Photon transport, remote decoders,
    // presence, billboards and the UI. Main thread only, except OnFrame,
    // which PUN also dispatches on the main thread. No exception handler here ever turns the camera
    // off: each stage is guarded on its own and logs at most once per 10 s.
    public sealed class WebcamRuntime : IWebcamUi, IDisposable
    {
        // PEAK Director (another mod by the same author) reads these members by reflection: the private FIELD
        // `remotes` (Dictionary<int,Remote>), the nested type `Remote` with the FIELD `Texture` of type
        // VideoTexture (property `Texture` -> Texture2D), and the property `SelfPreview`. Do not rename,
        // and do not turn these fields into properties. One Texture2D belongs to one Remote only.
        sealed class Remote : IDisposable
        {
            public readonly int Actor;
            public readonly string Name;
            public readonly FrameGate Gate = new FrameGate();
            public readonly RemotePresence Presence;
            public readonly VideoTexture Texture = new VideoTexture();
            public DecoderPipe Decoder;
            public HeadBillboard Billboard;
            public long Advertised;         // sender's pwc3s, refreshed at 4 Hz
            public float Scale = 1f;        // per-player size from PlayerPrefsStore
            public double SuspendedSince = -1;
            public long LoggedGaps, Uploads, SoftResets;
            public Remote(int actor, PresenceClock clock)
            {
                Actor = actor; Name = "PEAK Webcam actor " + actor.ToString(CultureInfo.InvariantCulture);
                Presence = new RemotePresence(clock);
            }
            public long Stream => Gate.Stream;
            // Decoder only: the picture (texture) and the billboard stay.
            public void SoftReset() { var d = Decoder; Decoder = null; d?.Dispose(); }
            public void Dispose()
            {
                SoftReset(); Presence.End();
                Billboard?.Dispose(); Billboard = null;
                Texture.Dispose();
            }
        }

        const int StageEnvironment = 0, StageCapture = 1, StageScan = 2, StageTransport = 3, StageEncode = 4, StagePreview = 5,
            StageRemotes = 6, StagePeers = 7, StageQuality = 8, StageRates = 9, StageReceive = 10, StageSelf = 11, StageBillboards = 12, StageCount = 13;
        static readonly string[] StageNames = { "environment", "capture", "scan", "transport", "encode", "preview", "remotes", "peers", "quality", "rates", "receive", "self billboard", "billboards" };
        static readonly int[] NoActors = new int[0];
        public const double ScanInterval = .5, PeerInterval = .25, TierInterval = 1, RateInterval = 2, KeyRequestAfter = 1.5, SelfHoldSeconds = 12, FaultLogInterval = 10;
        public const int UploadsPerTick = 4, UploadPixelsPerTick = 400000, NewBillboardsPerFrame = 2;

        readonly WebcamSettings settings;
        readonly string directory;
        readonly Action<string> log;
        readonly CaptureService media;
        readonly PhotonEventTransport transport;
        readonly PlayerRoster roster = new PlayerRoster();
        readonly List<int> spawnedActors = new List<int>(32);
        readonly WatchGate watchGate = new WatchGate(10);
        readonly Dictionary<int, Remote> remotes = new Dictionary<int, Remote>();
        readonly VideoTexture preview = new VideoTexture();
        readonly PresenceClock presenceClock = new PresenceClock();
        readonly QualityTiers tiers = new QualityTiers(QualityPreset.Standard);
        readonly StreamLifecycle lifecycle = new StreamLifecycle(DateTime.UtcNow.Ticks);
        readonly PlayerPrefsStore prefs;
        readonly Diagnostics diag;
        readonly string buildFull = BuildInfo.Full;

        // Scratch collections (reused; no per-frame garbage).
        readonly List<int> keys = new List<int>(32);
        readonly List<Candidate> candidates = new List<Candidate>(32);
        readonly HashSet<int> hiddenActors = new HashSet<int>();
        readonly HashSet<int> oldToasted = new HashSet<int>();
        readonly Dictionary<int, string> ids = new Dictionary<int, string>();
        readonly Dictionary<int, PeerView> views = new Dictionary<int, PeerView>();
        readonly Dictionary<string, PeerView> offlineViews = new Dictionary<string, PeerView>(StringComparer.Ordinal);
        readonly List<KeyValuePair<string, PlayerPrefsStore.Entry>> offlineHidden = new List<KeyValuePair<string, PlayerPrefsStore.Entry>>();
        readonly HashSet<string> onlineIds = new HashSet<string>(StringComparer.Ordinal);
        readonly HashSet<int> seenActors = new HashSet<int>();
        readonly List<int> staleViews = new List<int>();
        readonly List<string> staleOffline = new List<string>();
        readonly List<PeerView> peers = new List<PeerView>(32);
        readonly PeerView selfView = new PeerView { IsSelf = true, State = PeerState.Self, Protocol = PeerStates.CurrentProtocol };
        readonly NetworkHealth health = new NetworkHealth();
        readonly double[] dropTime = new double[40];
        readonly long[] dropCount = new long[40];
        readonly double[] faultNext = new double[StageCount];
        readonly long[] faultCount = new long[StageCount];

        HeadBillboard self;
        MediaRequest template;
        string templateKey = "", executable = "", snapshotExe, snapshotSynthetic, lastState = "";
        int snapshotRevision = -1, prefsVersion = 1, offlineVersion = -1, dropHead, dropSamples;
        QualityPreset snapshotTier = (QualityPreset)(-1);
        bool requestDirty = true, snapshotPreview, previewOnly, forceRestart, wantedBroadcast, disposed, paused, viewerKnown;
        bool directorChecked, directorPresent;
        double nextScan, nextPeers, nextTier, nextRates, lastLocal, nextDirectorCheck;
        TransportOptions options;
        int[] watch = NoActors;
        Vector3 viewerOrigin;
        UnityEngine.Camera gameCamera;
        int uploadCursor, updateSamples, dropsPerMinute;
        double updateTotal, updatePeak, rateAt;
        long sampleCapture, sampleEncode, requested;   // requested = generation last handed to CaptureService (0 = none)
        // Cumulative counters: live remotes add their own on top.
        long newRemotes, endedRemotes, streamSwitches, decoderRestarts, keyRequestsAsked, keyRequestsFromViewers, previewUploads;
        long closedGaps, closedRenumbers, closedFreezes, closedWatchdogs, closedLosses;

        public double CaptureRate { get; private set; }
        public double EncodeRate { get; private set; }
        public double UpdateMs { get; private set; }
        public double AverageUpdateMs { get; private set; }
        public double PeakUpdateMs { get; private set; }
        public long Gaps => closedGaps + LiveSum(0);
        public long Resyncs => decoderRestarts;
        // Synthetic capture source (RuntimeAudit); null = real camera.
        public string SyntheticInput;
        // Upload the self preview even when nothing on screen shows it (RuntimeAudit).
        public bool ForcePreview;
        // Set by Plugin after the drawer exists; the runtime reads Visible and VideoDraftDirty.
        public SettingsDrawer Drawer { get; set; }
        public Diagnostics Diag => diag;
        public string Status => settings.Enabled.Value || previewOnly ? media.State : (media.Stopped ? "stopped" : "stopping");
        public string Error => media.Error;
        public string CameraDevice => media.ActiveDevice;
        public CameraDevice[] Devices => media.Devices;
        // Ordinary bottom-up Texture2D; PEAK Director binds it by reflection (property name and Texture type).
        public Texture2D SelfPreview => preview.Texture;
        public CaptureService Media => media;
        public PhotonEventTransport Transport => transport;
        public string Executable => executable;
        public StreamLifecycle Lifecycle => lifecycle;
        public PlayerPrefsStore Prefs => prefs;

        public WebcamRuntime(WebcamSettings settings, string directory, Action<string> log, string playersFile = null)
        {
            this.settings = settings; this.directory = directory; this.log = log;
            diag = new Diagnostics(log);
            media = new CaptureService(log);
            transport = new PhotonEventTransport(log);
            transport.Frame += OnFrame;
            transport.Ended += OnEnded;
            transport.RoomChanged += ClearRemote;
            transport.KeyframeRequested += actor => keyRequestsFromViewers++;
            transport.ReceiveTimer = diag.Receive.Stop;
            prefs = new PlayerPrefsStore(playersFile ?? Path.Combine(directory ?? "", "black.peak.webcam.players.json"), log);
            try { prefs.Load(); } catch (Exception ex) { log?.Invoke("player prefs: " + ex.Message); }
            executable = FfmpegLocator.ResolveThrottled(settings.FfmpegPath.Value, directory);
            log?.Invoke("runtime ready: ffmpeg " + (string.IsNullOrEmpty(executable) ? "NOT FOUND" : executable) + "; players file " + prefs.Path + " (" + prefs.Count.ToString(CultureInfo.InvariantCulture) + " entries)");
        }

        // ------------------------------------------------------------------ IWebcamUi

        public WebcamSettings Settings => settings;

        public CameraStatus Camera
        {
            get
            {
                string state = media.State;
                double now = MediaClock.Now, next = media.NextRetryAt;
                var c = new CameraStatus
                {
                    Phase = lifecycle.Active ? CameraCard.PhaseFromState(state) : media.Stopped ? CameraPhase.Off : CameraPhase.Stopping,
                    Device = media.ActiveDevice ?? "",
                    RawError = media.Error ?? "",
                    RetryAttempt = media.RetryAttempt,
                    RetryMax = media.RetryMax,
                    NextRetryIn = state == "error" && next > now ? next - now : 0,
                    CaptureFps = CaptureRate,
                    EncodeFps = EncodeRate,
                    Broadcasting = transport.PublishedStream > 0,
                    PreviewOnly = previewOnly,
                    BroadcastSetting = settings.Broadcast.Value,
                    InRoom = transport.InRoom
                };
                return c;
            }
        }

        Texture IWebcamUi.SelfPreview => preview.Texture;
        public bool RefreshingDevices => media.Refreshing;
        public string EnumerationError => media.LastEnumerationError ?? "";

        // Master switch (F3, the card switch). Off releases the camera and clears the picture at once.
        public void SetCamera(bool on)
        {
            previewOnly = false; requestDirty = true;
            if (settings.Enabled.Value != on) settings.Enabled.Value = on;
            settings.Save();
            log?.Invoke("camera " + (on ? "ON" : "OFF"));
            if (!on) StopAll(StreamLifecycle.ReasonOff);
        }

        // Soft switch with the current settings: nothing restarts unless the media key changed.
        public void ApplyVideo() => Apply();
        public void Apply()
        {
            settings.Save(); requestDirty = true;
            var v = ActiveValues;
            log?.Invoke(FormattableString.Invariant($"apply preset={settings.Preset.Value} {v.Size}px {v.Fps}fps {v.Kbps}k radius {settings.MaxDisplayDistance.Value:0}m"));
        }

        // "Retry"/"Restart camera": an immediate attempt in error/retry back-off; a soft
        // restart (new stream id, no Stop) of a camera that is running.
        public void RetryCamera()
        {
            string state = media.State;
            if (state == "error" || state == "retrying") media.RetryNow();
            else if (lifecycle.Active) forceRestart = true;
            log?.Invoke("camera retry requested (" + state + ")");
        }

        public void RefreshDevices()
        {
            executable = FfmpegLocator.ResolveThrottled(settings.FfmpegPath.Value, directory);
            media.Refresh(executable);
        }

        // "Test camera (not live)": capture for the local preview only, nothing is sent.
        public bool PreviewOnly
        {
            get => previewOnly;
            set { if (previewOnly == value) return; previewOnly = value; requestDirty = true; log?.Invoke("preview only=" + (value ? "on" : "off")); }
        }

        public IReadOnlyList<PeerView> Peers => peers;
        public NetworkHealth Health => health;

        public QualityPreset ActiveTier { get { ResolveQuality(settings, tiers, out QualityPreset tier); return tier; } }
        public QualityValues ActiveValues => ResolveQuality(settings, tiers, out _);

        public void SetHidden(PeerView peer, bool hidden)
        {
            if (peer == null || peer.IsSelf || string.IsNullOrEmpty(peer.UserId)) return;
            Hide(peer, hidden);
            prefs.Save();
            nextScan = 0; nextPeers = 0;
            log?.Invoke("player " + peer.Name + " hidden=" + (hidden ? "yes" : "no"));
        }

        public void SetPeerScale(PeerView peer, float scale)
        {
            if (peer == null || peer.IsSelf || string.IsNullOrEmpty(peer.UserId)) return;
            prefs.SetScale(peer.UserId, scale, peer.Name);
            prefs.Save(); prefsVersion++;
            peer.Scale = prefs.ScaleOf(peer.UserId);
            if (peer.Actor > 0 && remotes.TryGetValue(peer.Actor, out Remote r)) r.Scale = peer.Scale;
            nextPeers = 0;
        }

        public void SetAllHidden(bool hidden)
        {
            for (int i = 0; i < peers.Count; i++)
            {
                var p = peers[i];
                if (p == null || p.IsSelf || string.IsNullOrEmpty(p.UserId)) continue;
                if (hidden && p.Actor <= 0) continue;
                Hide(p, hidden);
            }
            prefs.Save();
            nextScan = 0; nextPeers = 0;
            log?.Invoke("all players hidden=" + (hidden ? "yes" : "no"));
        }

        void Hide(PeerView p, bool hidden)
        {
            prefs.SetHidden(p.UserId, hidden, p.Name); prefsVersion++;
            p.Hidden = hidden;
            if (p.Actor <= 0) return;
            if (hidden) { hiddenActors.Add(p.Actor); watchGate.Forget(p.Actor); EndRemote(p.Actor, "hidden"); }
            else hiddenActors.Remove(p.Actor);
        }

        public void ShowInspect(float seconds) => InspectView.ShowFor(seconds);
        public bool InspectActive => InspectView.Enabled;

        public void OpenLogFolder()
        {
            try
            {
                string folder = !string.IsNullOrEmpty(SessionLog.File) ? Path.GetDirectoryName(SessionLog.File) : Path.Combine(directory ?? "", "logs");
                Directory.CreateDirectory(folder);
                Application.OpenURL(new Uri(folder.TrimEnd('\\', '/') + Path.DirectorySeparatorChar).AbsoluteUri);
            }
            catch (Exception ex) { log?.Invoke("open log folder: " + ex.Message); }
        }

        // ------------------------------------------------------------------ requests (pure helpers)

        // Auto -> the QualityTiers tier; fixed presets -> the Presets table; Custom -> the entries.
        public static QualityValues ResolveQuality(WebcamSettings s, QualityTiers tiers, out QualityPreset tier)
        {
            var preset = s.Preset.Value;
            if (preset == QualityPreset.Auto && tiers != null) { tier = tiers.Tier; return tiers.Values; }
            if (Presets.TryGet(preset, out QualityValues values)) { tier = preset; return values; }
            tier = QualityPreset.Custom;
            return new QualityValues(Math.Max(160, Math.Min(480, s.Size.Value)) & ~1, Math.Max(5, Math.Min(20, s.SendFps.Value)), Math.Max(120, Math.Min(600, s.BitrateKbps.Value)));
        }

        // The capture/encode request for the current settings. Preview-only never encodes or sends.
        public static MediaRequest ComposeRequest(WebcamSettings s, string executable, QualityValues values, bool previewOnly, string synthetic)
        {
            var r = s.Snapshot(executable ?? "", 0);
            r.Size = values.Size; r.Fps = values.Fps; r.Bitrate = values.Kbps;
            r.Broadcast = s.Broadcast.Value && !previewOnly;
            r.SyntheticInput = synthetic;
            return r;
        }

        // CaptureService keeps the request it is given and reads it from its own thread: every
        // Request() gets a fresh copy, never a shared, mutated object.
        static MediaRequest Copy(MediaRequest t, long generation) => new MediaRequest
        {
            Executable = t.Executable,
            Device = t.Device,
            DeviceLabel = t.DeviceLabel,
            EncoderExecutable = t.EncoderExecutable,
            CaptureWidth = t.CaptureWidth,
            CaptureHeight = t.CaptureHeight,
            CaptureFps = t.CaptureFps,
            Size = t.Size,
            Fps = t.Fps,
            Bitrate = t.Bitrate,
            Mirror = t.Mirror,
            Flip = t.Flip,
            Broadcast = t.Broadcast,
            AutoFallback = t.AutoFallback,
            CaptureModeAuto = t.CaptureModeAuto,
            Generation = generation,
            SyntheticInput = t.SyntheticInput
        };

        void EnsureRequest()
        {
            string exe = executable ?? "";
            int revision = settings.Revision;
            string synthetic = SyntheticInput;
            if (!requestDirty && template != null && revision == snapshotRevision && ReferenceEquals(exe, snapshotExe) && previewOnly == snapshotPreview
                && ReferenceEquals(synthetic, snapshotSynthetic) && tiers.Tier == snapshotTier) return;
            requestDirty = false; snapshotRevision = revision; snapshotExe = exe; snapshotPreview = previewOnly; snapshotSynthetic = synthetic; snapshotTier = tiers.Tier;
            template = ComposeRequest(settings, exe, ResolveQuality(settings, tiers, out _), previewOnly, synthetic);
            templateKey = template.Key;
            options = new TransportOptions
            {
                SharedChannel = settings.VideoChannel.Value == VideoChannelMode.Shared,
                FecAll = settings.Fec.Value == FecMode.All,
                NetSimLossPercent = settings.NetSimLossPercent.Value,
                // Budget floor for the sender (first GOP after a start or an upward soft switch).
                ExpectedKbps = template.Bitrate,
                ExpectedFps = template.Fps
            };
        }

        // ------------------------------------------------------------------ per frame

        public void Tick()
        {
            if (disposed) return;
            double now = MediaClock.Now;
            try { Observe(now); } catch (Exception ex) { Fault(StageEnvironment, ex); }
            try { Capture(now); } catch (Exception ex) { Fault(StageCapture, ex); }
            try { if (now >= nextScan) { nextScan = now + ScanInterval; Scan(now); } } catch (Exception ex) { Fault(StageScan, ex); }
            try { transport.Tick(lifecycle.Outgoing, settings.Receive.Value ? watch : NoActors, options); } catch (Exception ex) { Fault(StageTransport, ex); }
            try { DrainEncoder(); } catch (Exception ex) { Fault(StageEncode, ex); }
            try { Preview(now); } catch (Exception ex) { Fault(StagePreview, ex); }
            try { Remotes(now); } catch (Exception ex) { Fault(StageRemotes, ex); }
            try { if (now >= nextPeers) { nextPeers = now + PeerInterval; BuildPeers(now); } } catch (Exception ex) { Fault(StagePeers, ex); }
            try { if (now >= nextTier) { nextTier = now + TierInterval; Quality(now); } } catch (Exception ex) { Fault(StageQuality, ex); }
            try { if (now >= nextRates) Rates(now); } catch (Exception ex) { Fault(StageRates, ex); }
            UpdateMs = (MediaClock.Now - now) * 1000;
            updateSamples++; updateTotal += UpdateMs; if (UpdateMs > updatePeak) updatePeak = UpdateMs;
        }

        void Observe(double now)
        {
            executable = FfmpegLocator.ResolveThrottled(settings.FfmpegPath.Value, directory);
            gameCamera = CurrentCamera();
            viewerKnown = roster.TryGetViewerOrigin(gameCamera, out viewerOrigin);
            // Nothing ages while PUN's message queue is paused (loading screens) or while there is
            // no viewer to measure from; the watch set is frozen meanwhile.
            paused = transport.Paused || !viewerKnown;
            presenceClock.Advance(now, paused);
            watchGate.Freeze(paused);
        }

        void Capture(double now)
        {
            bool enabled = settings.Enabled.Value;
            bool wantCapture = enabled || previewOnly;
            bool wantBroadcast = enabled && settings.Broadcast.Value && !previewOnly;
            if (wantBroadcast && !wantedBroadcast && settings.Preset.Value == QualityPreset.Auto)
            {
                // No stream is live yet: pick the tier for the room right away instead of switching 30 s in.
                tiers.Reset(ModPeersInRoom());
                requestDirty = true;
            }
            wantedBroadcast = wantBroadcast;
            if (wantCapture) EnsureRequest();
            var action = lifecycle.Update(now, wantCapture, wantBroadcast, templateKey, forceRestart, media.Publishing);
            forceRestart = false;
            if (lifecycle.StopPending)
            {
                // Guarded on its own: a Photon exception here must not skip the capture request below.
                try { transport.StopBroadcast(); } catch (Exception ex) { Fault(StageTransport, ex); }
                log?.Invoke("stream stopped (" + lifecycle.StopReason + "); next stream id will be new");
            }
            if (action == StreamAction.Switch) streamSwitches++;
            if (action != StreamAction.None)
                log?.Invoke("capture " + (action == StreamAction.Start ? "start" : action == StreamAction.Switch ? "soft switch" : action == StreamAction.Adopt ? "new id" : "stop")
                    + (action == StreamAction.Stop ? "" : " generation=" + lifecycle.Generation.ToString(CultureInfo.InvariantCulture) + " " + templateKey));
            // CaptureService always follows the lifecycle, even if an earlier frame failed half-way.
            if (lifecycle.Active)
            {
                if (requested != lifecycle.Generation) { media.Request(Copy(template, lifecycle.Generation)); requested = lifecycle.Generation; }
            }
            else if (requested != 0 || action == StreamAction.Stop)
            {
                requested = 0; media.Request(null); ClearPreview();
            }
            string state = media.State;
            if (state != lastState)
            {
                string error = media.Error;
                if (lastState.Length > 0) log?.Invoke("capture state " + lastState + " -> " + state + (string.IsNullOrEmpty(error) ? "" : " error=" + error));
                // One toast per entry into the final error (retries never show "error").
                if (state == "error" && lifecycle.Active) Toasts.Show(Strings.ToastCameraError(error, Hotkeys.Display(HotkeyAction.Menu, settings)), ToastKind.Bad);
                lastState = state;
            }
        }

        void DrainEncoder()
        {
            long outgoing = lifecycle.Outgoing;
            while (media.TryTake(out EncodedFrame frame))
                if (outgoing > 0 && frame.Stream == outgoing) transport.Offer(frame);
        }

        void Preview(double now)
        {
            var frame = media.TakePreview();
            if (frame == null) return;
            try
            {
                // A soft switch keeps the old picture until the new stream's first frame.
                if (lifecycle.Active && frame.Generation == lifecycle.Generation && PreviewWanted(now))
                {
                    preview.UpdateTopDown(frame.Rgba, frame.Width, frame.Height);
                    lastLocal = now; previewUploads++;
                }
            }
            finally { frame.Release(); }
        }

        // Upload the preview only when something shows it: the menu card, the own billboard, or a
        // PEAK Director surface (it binds SelfPreview by reflection and needs fresh frames).
        bool PreviewWanted(double now)
        {
            if (ForcePreview) return true;
            var drawer = Drawer;
            if (drawer != null && drawer.Visible) return true;
            if (settings.ShowSelf.Value && Character.localCharacter != null) return true;
            if (!directorPresent && (!directorChecked || now >= nextDirectorCheck))
            {
                directorChecked = true; nextDirectorCheck = now + 10;
                foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    string name = assembly.GetName().Name;
                    if (name != null && name.StartsWith("PeakDirector", StringComparison.Ordinal)) { directorPresent = true; log?.Invoke("PeakDirector detected: self preview always uploaded"); break; }
                }
            }
            return directorPresent;
        }

        // Sender side of the loading filter: which actors have a Character right now (see RecipientSpawnGate).
        void ObserveSpawns(double now)
        {
            int local = PhotonNetwork.LocalPlayer != null ? PhotonNetwork.LocalPlayer.ActorNumber : 0;
            spawnedActors.Clear();
            bool localSpawned = false;
            foreach (var pair in roster.Players)
            {
                if (pair.Value == null) continue;
                if (pair.Key == local) localSpawned = true; else spawnedActors.Add(pair.Key);
            }
            transport.Spawn.Observe(now, local > 0 && localSpawned, spawnedActors);
        }

        void Scan(double now)
        {
            roster.Refresh();
            ObserveSpawns(now);
            hiddenActors.Clear(); candidates.Clear();
            bool receive = settings.Receive.Value;
            var room = transport.InRoom ? PhotonNetwork.CurrentRoom : null;
            if (room != null)
            {
                int local = PhotonNetwork.LocalPlayer != null ? PhotonNetwork.LocalPlayer.ActorNumber : 0;
                foreach (var pair in room.Players)
                {
                    var p = pair.Value;
                    if (p == null || p.ActorNumber == local || p.ActorNumber <= 0) continue;
                    int actor = p.ActorNumber;
                    bool hidden = prefs.IsHidden(IdOf(p));
                    if (hidden) hiddenActors.Add(actor);
                    var info = PhotonEventTransport.Peer(p);
                    if (info.Protocol > 0 && info.Protocol < PeerProperties.CurrentProtocol && oldToasted.Add(actor))
                    {
                        Toasts.Show(Strings.ToastOldVersion(Nick(p)), ToastKind.Warn);
                        log?.Invoke("player " + Nick(p) + " (actor " + actor.ToString(CultureInfo.InvariantCulture) + ") runs protocol " + info.Protocol.ToString(CultureInfo.InvariantCulture) + "; no video between us");
                    }
                    if (!receive || hidden || info.Protocol != PeerProperties.CurrentProtocol || info.Stream <= 0) continue;
                    var character = roster.Find(actor);
                    // A watched peer that is still loading keeps its slot (Candidate.Unplaced) instead of being dropped.
                    candidates.Add(character == null ? Candidate.Unplaced(actor) : new Candidate(actor, (PlayerRoster.PresenceCenter(character) - viewerOrigin).sqrMagnitude));
                }
            }
            int[] next;
            if (!receive) { watchGate.Clear(); next = NoActors; }
            else
            {
                double radius = settings.MaxDisplayDistance.Value;
                next = watchGate.Select(candidates, now, radius * radius, settings.MaxRemote.Value);
            }
            if (!ReferenceEquals(next, watch))
            {
                if (!SameSet(next, watch)) log?.Invoke("watch [" + Join(watch) + "] -> [" + Join(next) + "]");
                watch = next;
            }
            keys.Clear();
            foreach (var actor in remotes.Keys) keys.Add(actor);
            for (int i = 0; i < keys.Count; i++)
                if (Array.BinarySearch(watch, keys[i]) < 0 || hiddenActors.Contains(keys[i])) EndRemote(keys[i], "unwatched");
        }

        void Remotes(double now)
        {
            keys.Clear();
            foreach (var actor in remotes.Keys) keys.Add(actor);
            int count = keys.Count;
            if (count == 0) return;
            int uploads = 0, pixels = 0, begin = uploadCursor % count;
            for (int i = 0; i < count; i++)
            {
                int index = (begin + i) % count, actor = keys[index];
                if (!remotes.TryGetValue(actor, out Remote r)) continue;
                try
                {
                    // KeyReq while the gate waits for a keyframe (rate-limited by the transport, 1 per 2 s).
                    if (r.Gate.Suspended)
                    {
                        if (r.SuspendedSince < 0) r.SuspendedSince = now;
                        else if (!paused && now - r.SuspendedSince > KeyRequestAfter) { transport.RequestKeyframe(actor); keyRequestsAsked++; r.SuspendedSince = now; }
                    }
                    else r.SuspendedSince = -1;
                    // Round-robin upload budget: at most UploadsPerTick textures / UploadPixelsPerTick per frame.
                    if (uploads < UploadsPerTick && pixels < UploadPixelsPerTick && r.Decoder != null
                        && r.Decoder.TryTake(out byte[] rgba, out int w, out int h, out long stream, out _))
                    {
                        r.Presence.Decoded(stream);
                        if (stream == r.Gate.Stream)
                        {
                            r.Texture.UpdateBottomUp(rgba, w, h);
                            r.Uploads++; uploads++; pixels += w * h; uploadCursor = index + 1;
                        }
                    }
                    if (r.Presence.Update(r.Advertised, r.Decoder != null && !r.Decoder.Healthy) == PresenceAction.SoftReset)
                    {
                        r.SoftReset(); r.SoftResets++; decoderRestarts++;
                        if (!paused) { transport.RequestKeyframe(actor); keyRequestsAsked++; }
                        if (r.SoftResets == 1 || r.SoftResets % 10 == 0)
                            log?.Invoke("remote " + actor.ToString(CultureInfo.InvariantCulture) + " decoder rebuilt (" + r.SoftResets.ToString(CultureInfo.InvariantCulture) + "); picture held");
                    }
                }
                catch (Exception ex) { Fault(StageRemotes, ex); }
            }
        }

        void Quality(double now)
        {
            var preset = settings.Preset.Value;
            if (preset != QualityPreset.Auto || lifecycle.Outgoing <= 0) { tiers.Update(now, preset == QualityPreset.Auto ? QualityPreset.Custom : preset, 0, false); return; }
            var drawer = Drawer;
            bool dirty = drawer != null && drawer.VideoDraftDirty;
            int recipients = transport.Recipients;
            if (tiers.Update(now, preset, recipients, dirty))
            {
                requestDirty = true;
                Toasts.Show(Strings.ToastAutoTier(tiers.Tier, recipients));
                log?.Invoke("auto quality -> " + tiers.Tier + " " + tiers.Values + " (recipients " + recipients.ToString(CultureInfo.InvariantCulture) + ")");
            }
        }

        void Rates(double now)
        {
            double dt = rateAt <= 0 ? RateInterval : Math.Max(.01, now - rateAt);
            CaptureRate = (media.Captured - sampleCapture) / dt; EncodeRate = (media.Encoded - sampleEncode) / dt;
            if (rateAt <= 0) { CaptureRate = 0; EncodeRate = 0; }
            sampleCapture = media.Captured; sampleEncode = media.Encoded; rateAt = now; nextRates = now + RateInterval;
            AverageUpdateMs = updateSamples > 0 ? updateTotal / updateSamples : 0; PeakUpdateMs = updatePeak;
            updateSamples = 0; updateTotal = 0; updatePeak = 0;
            // Dropped outgoing frames per minute over a sliding 60 s (HUD / Connection tab).
            dropTime[dropHead] = now; dropCount[dropHead] = transport.Dropped;
            dropHead = (dropHead + 1) % dropTime.Length; if (dropSamples < dropTime.Length) dropSamples++;
            int newest = (dropHead - 1 + dropTime.Length) % dropTime.Length, oldest = newest;
            for (int i = 1; i < dropSamples; i++)
            {
                int index = (newest - i + dropTime.Length) % dropTime.Length;
                if (now - dropTime[index] > 60) break;
                oldest = index;
            }
            double span = dropTime[newest] - dropTime[oldest];
            long delta = dropCount[newest] - dropCount[oldest];
            dropsPerMinute = span < 1 || delta <= 0 ? 0 : (int)Math.Round(delta * 60 / Math.Max(span, 10));
        }

        // ------------------------------------------------------------------ receive

        void OnFrame(int actor, EncodedFrame frame)
        {
            if (disposed || frame == null) return;
            try
            {
                if (!settings.Receive.Value || hiddenActors.Contains(actor) || Array.BinarySearch(watch, actor) < 0) return;
                if (!remotes.TryGetValue(actor, out Remote r))
                {
                    if (remotes.Count >= settings.MaxRemote.Value) return;
                    r = new Remote(actor, presenceClock) { Advertised = frame.Stream };
                    string id;
                    if (ids.TryGetValue(actor, out id)) r.Scale = prefs.ScaleOf(id);
                    remotes[actor] = r; newRemotes++;
                    log?.Invoke("remote " + actor.ToString(CultureInfo.InvariantCulture) + " subscribed; first frame of stream " + frame.Stream.ToString(CultureInfo.InvariantCulture));
                }
                r.Presence.Activity();
                long before = r.Gate.Stream;
                var decision = r.Gate.Accept(frame.Stream, frame.Sequence, frame.Keyframe);
                if (decision == FrameDecision.Skip)
                {
                    long gaps = r.Gate.Gaps;
                    if (gaps >= r.LoggedGaps + 25) { r.LoggedGaps = gaps; log?.Invoke("remote " + actor.ToString(CultureInfo.InvariantCulture) + " frame gaps=" + gaps.ToString(CultureInfo.InvariantCulture) + "; picture held until the next keyframe"); }
                    return;
                }
                if (decision == FrameDecision.Restart)
                {
                    r.Presence.StreamStarted(frame.Stream);
                    if (frame.Stream != before)
                    {
                        // A new stream id needs a new decoder (DecoderPipe is per stream). The texture and the
                        // billboard keep the old picture until the new stream decodes (Switching).
                        r.SoftReset();
                        if (before != 0) log?.Invoke("remote " + actor.ToString(CultureInfo.InvariantCulture) + " new stream " + frame.Stream.ToString(CultureInfo.InvariantCulture) + ", previous picture held");
                    }
                    if (!frame.Keyframe) return;
                }
                if (string.IsNullOrEmpty(executable)) return;
                if (r.Decoder == null)
                {
                    if (!r.Presence.DecoderAllowed) return;
                    r.Decoder = new DecoderPipe(executable, log);
                }
                if (r.Decoder.Offer(frame)) r.Presence.Fed(frame.Keyframe, frame.SourceStale);
            }
            catch (Exception ex) { Fault(StageReceive, ex); }
        }

        // Stop received, player left, room changed, or the sender advertised 0 for > 3 s: the remote and
        // its texture go at once (PEAK Director must never keep a camera that was turned off).
        void OnEnded(int actor)
        {
            try { EndRemote(actor, "ended"); } catch (Exception ex) { Fault(StageReceive, ex); }
        }

        void EndRemote(int actor, string reason)
        {
            if (!remotes.TryGetValue(actor, out Remote r)) return;
            remotes.Remove(actor);
            closedGaps += r.Gate.Gaps; closedRenumbers += r.Gate.Renumbers; closedFreezes += r.Presence.Freezes;
            closedWatchdogs += r.Presence.Watchdogs; closedLosses += r.Presence.DecoderLosses;
            endedRemotes++;
            r.Dispose();
            log?.Invoke("remote " + actor.ToString(CultureInfo.InvariantCulture) + " removed (" + reason + ")");
        }

        void ClearRemote()
        {
            keys.Clear();
            foreach (var actor in remotes.Keys) keys.Add(actor);
            for (int i = 0; i < keys.Count; i++) EndRemote(keys[i], "room changed");
            remotes.Clear();
            watchGate.Clear(); watch = NoActors;
            oldToasted.Clear(); ids.Clear(); views.Clear(); hiddenActors.Clear();
            nextScan = 0; nextPeers = 0;
        }

        // ------------------------------------------------------------------ billboards

        public void LateTick()
        {
            if (disposed) return;
            try { RenderVisibility.GameCamera = CurrentCamera(); } catch (Exception ex) { Fault(StageSelf, ex); }
            try { SelfBillboard(MediaClock.Now); } catch (Exception ex) { Fault(StageSelf, ex); }
            try { RemoteBillboards(); } catch (Exception ex) { Fault(StageBillboards, ex); }
        }

        void SelfBillboard(double now)
        {
            var local = Character.localCharacter;
            bool show = lifecycle.Active && settings.ShowSelf.Value && preview.Texture != null && local != null && now - lastLocal < SelfHoldSeconds;
            if (!show) { self?.Hide(); return; }
            float size = settings.DisplaySize.Value;
            if (!Anchor(local, size, out Vector3 anchor)) { self?.Hide(); return; }
            if (self == null) self = new HeadBillboard("PEAK Webcam local", true);
            self.Configure(preview.Texture, anchor, size, settings.Shape.Value);
            self.SetDim(now - lastLocal > RemotePresence.LiveWindow ? RemotePresence.DimBrightness : 1f);
        }

        void RemoteBillboards()
        {
            int created = 0;
            bool receive = settings.Receive.Value;
            var shape = settings.Shape.Value;
            foreach (var pair in remotes)
            {
                var r = pair.Value;
                var character = receive ? roster.Find(pair.Key) : null;
                float size = settings.DisplaySize.Value * r.Scale;
                Vector3 anchor;
                if (character == null || !Anchor(character, size, out anchor)) { r.Billboard?.Hide(); continue; }
                if (r.Presence.Visible && r.Texture.Texture != null)
                {
                    if (r.Billboard == null)
                    {
                        // Spread a room join's new billboards over a few frames.
                        if (created >= NewBillboardsPerFrame) continue;
                        created++;
                        r.Billboard = new HeadBillboard(r.Name, false);
                    }
                    r.Billboard.Configure(r.Texture.Texture, anchor, size, shape);
                    r.Billboard.SetDim(r.Presence.Brightness);
                }
                else if (r.Presence.State == RemoteState.Stalled) r.Billboard?.Collapse(anchor);
                else r.Billboard?.Hide();
            }
        }

        bool Anchor(Character character, float size, out Vector3 anchor)
        {
            if (!roster.TryGetHeadTop(character, out Vector3 head)) { anchor = default; return false; }
            anchor = head + Vector3.up * (size * .5f + settings.HeadGap.Value);
            return true;
        }

        // ------------------------------------------------------------------ peers and health (<= 4 Hz)

        void BuildPeers(double now)
        {
            peers.Clear(); seenActors.Clear(); onlineIds.Clear();
            var room = transport.InRoom ? PhotonNetwork.CurrentRoom : null;
            var localPlayer = PhotonNetwork.LocalPlayer;
            int local = localPlayer != null ? localPlayer.ActorNumber : 0;
            selfView.Actor = room != null ? local : 0;
            selfView.Name = localPlayer != null ? localPlayer.NickName ?? "" : "";
            selfView.UserId = localPlayer != null ? IdOf(localPlayer) : "";
            selfView.Build = buildFull; selfView.Distance = 0;
            peers.Add(selfView);
            int inRoom = room != null ? 1 : 0, withMod = inRoom, oldVersion = 0, otherBuild = 0, streaming = 0;
            bool receive = settings.Receive.Value;
            float radius = settings.MaxDisplayDistance.Value;
            if (room != null)
                foreach (var pair in room.Players)
                {
                    var p = pair.Value;
                    if (p == null || p.ActorNumber == local || p.ActorNumber <= 0) continue;
                    int actor = p.ActorNumber;
                    string id = IdOf(p);
                    var info = PhotonEventTransport.Peer(p);
                    var character = roster.Find(actor);
                    bool hasRemote = remotes.TryGetValue(actor, out Remote r);
                    float distance = character != null && viewerKnown ? Vector3.Distance(PlayerRoster.PresenceCenter(character), viewerOrigin) : -1f;
                    bool hidden = prefs.IsHidden(id), watched = Array.BinarySearch(watch, actor) >= 0;
                    bool inRadius = distance >= 0 && distance <= radius;
                    var facts = new PeerFacts
                    {
                        Protocol = info.Protocol,
                        Hidden = hidden,
                        ReceiveOn = receive,
                        Streaming = info.Stream > 0,
                        HasCharacter = character != null,
                        Watched = watched,
                        InRadius = inRadius,
                        OverLimit = inRadius && !watched,
                        HasRemote = hasRemote
                    };
                    if (hasRemote)
                    {
                        facts.Presence = r.Presence.State; facts.PresenceSeconds = r.Presence.StateSeconds; facts.FreezesPerMinute = r.Presence.FreezesPerMinute;
                        r.Advertised = info.Stream; r.Scale = prefs.ScaleOf(id);
                    }
                    var derived = PeerStates.Derive(facts);
                    if (!views.TryGetValue(actor, out PeerView v)) { v = new PeerView { Actor = actor }; views[actor] = v; }
                    v.Name = Nick(p); v.UserId = id; v.IsSelf = false;
                    v.State = derived.State; v.StateSeconds = derived.Seconds; v.FreezesPerMinute = facts.FreezesPerMinute;
                    v.SeesMe = Array.IndexOf(transport.RecipientActors, actor) >= 0;
                    v.Hidden = hidden; v.Scale = prefs.ScaleOf(id); v.Build = info.Build ?? ""; v.Protocol = info.Protocol;
                    v.OtherBuild = info.Protocol == PeerProperties.CurrentProtocol && v.Build.Length > 0 && !string.Equals(v.Build, buildFull, StringComparison.Ordinal);
                    v.Distance = distance;
                    peers.Add(v); seenActors.Add(actor); onlineIds.Add(id);
                    inRoom++;
                    if (info.Protocol == PeerProperties.CurrentProtocol) { withMod++; if (v.OtherBuild) otherBuild++; if (info.Stream > 0) streaming++; }
                    else if (info.Protocol > 0) oldVersion++;
                    if (hidden) prefs.Remember(id, v.Name);
                }
            // Remotes whose player is gone advertise nothing.
            foreach (var pair in remotes) if (!seenActors.Contains(pair.Key)) pair.Value.Advertised = 0;
            staleViews.Clear();
            foreach (var pair in views) if (!seenActors.Contains(pair.Key)) staleViews.Add(pair.Key);
            for (int i = 0; i < staleViews.Count; i++) views.Remove(staleViews[i]);

            // Hidden players who are not in the room: listed so they can be shown again.
            if (offlineVersion != prefsVersion)
            {
                offlineVersion = prefsVersion; offlineHidden.Clear();
                foreach (var entry in prefs.Entries) if (entry.Value.Hidden) offlineHidden.Add(entry);
            }
            staleOffline.Clear();
            foreach (var pair in offlineViews) staleOffline.Add(pair.Key);
            for (int i = 0; i < offlineHidden.Count; i++)
            {
                var entry = offlineHidden[i];
                if (onlineIds.Contains(entry.Key) || !prefs.IsHidden(entry.Key)) continue;
                if (!offlineViews.TryGetValue(entry.Key, out PeerView v)) { v = new PeerView { Actor = 0, UserId = entry.Key }; offlineViews[entry.Key] = v; }
                v.Name = entry.Value.Name ?? ""; v.Hidden = true; v.State = PeerState.Hidden; v.Protocol = PeerStates.CurrentProtocol; v.Scale = entry.Value.Scale;
                peers.Add(v); staleOffline.Remove(entry.Key);
            }
            for (int i = 0; i < staleOffline.Count; i++) offlineViews.Remove(staleOffline[i]);

            var st = transport.Stats;
            health.InRoom = room != null;
            try { health.Region = room != null ? PhotonNetwork.CloudRegion ?? "" : ""; } catch { health.Region = ""; }
            health.PingMs = room != null ? st.RoundTripTime : -1;
            health.DedicatedChannel = transport.DedicatedChannel;
            health.SendKbps = st.SendKbps; health.ReceiveKbps = st.ReceiveKbps;
            health.SentChunks = transport.Sent; health.ReceivedChunks = transport.Received;
            // Overload = chunks refused by the per-sender budgets / sender cap ("too many cameras").
            health.RejectedChunks = st.OverBudget + st.TooManySenders;
            health.DroppedFrames = transport.Dropped; health.DropsPerMinute = dropsPerMinute;
            health.QueuedOutgoing = st.QueuedOutgoing; health.QueuedIncoming = st.QueuedIncoming; health.ResentReliable = st.ResentReliable;
            health.PeersInRoom = inRoom; health.PeersWithMod = withMod; health.OldVersionPeers = oldVersion; health.OtherBuildPeers = otherBuild;
            health.Viewers = transport.Recipients; health.Watching = watch.Length;
            var values = ActiveValues;
            // Rough room-wide video message rate: every streaming mod player (me included) fans out to
            // everyone else with the mod; my own fan-out uses my real recipient count.
            double perStream = QualityTiers.EstimateChunksPerSecond(values, settings.Fec.Value == FecMode.All);
            health.EstimatedRoomMessagesPerSecond = (lifecycle.Outgoing > 0 ? perStream * transport.Recipients : 0) + perStream * streaming * Math.Max(0, withMod - 1);
            var w = diag.Last;
            health.ModAverageMs = w.ModAverageMs; health.ModPeakMs = w.ModPeakMs; health.WorstFrameMs = w.WorstMs;
            health.HitchesPerMinute = w.HitchesPerMinute; health.GcPerMinute = w.GcPerMinute;
            health.ActiveTier = ActiveTier; health.ActiveValues = values;
        }

        // Persistent identity for hide/size: Photon UserId, then the "UserID" property, then the nickname.
        string IdOf(Photon.Realtime.Player p)
        {
            int actor = p.ActorNumber;
            if (ids.TryGetValue(actor, out string cached) && !ReferenceEquals(cached, p.NickName)) return cached;
            string id = p.UserId;
            if (string.IsNullOrEmpty(id))
            {
                object custom = p.CustomProperties != null ? p.CustomProperties["UserID"] : null;
                id = custom as string;
                if (string.IsNullOrEmpty(id) && custom != null) id = Convert.ToString(custom, CultureInfo.InvariantCulture);
            }
            if (string.IsNullOrEmpty(id)) id = p.NickName ?? "";
            ids[actor] = id;
            return id;
        }

        static string Nick(Photon.Realtime.Player p) => string.IsNullOrEmpty(p.NickName) ? L.T("Игрок ", "Player ", "Гравець ") + p.ActorNumber.ToString(CultureInfo.InvariantCulture) : p.NickName;

        int ModPeersInRoom()
        {
            var room = transport.InRoom ? PhotonNetwork.CurrentRoom : null;
            if (room == null) return 0;
            int local = PhotonNetwork.LocalPlayer != null ? PhotonNetwork.LocalPlayer.ActorNumber : 0, count = 0;
            foreach (var pair in room.Players)
                if (pair.Value != null && pair.Value.ActorNumber != local && PhotonEventTransport.Peer(pair.Value).Protocol == PeerProperties.CurrentProtocol) count++;
            return count;
        }

        // ------------------------------------------------------------------ stop / shutdown

        void StopAll(string reason)
        {
            try { transport.StopBroadcast(); } catch (Exception ex) { Fault(StageTransport, ex); }
            try { media.Request(null); requested = 0; } catch (Exception ex) { Fault(StageCapture, ex); }
            lifecycle.Halt();
            ClearPreview();
            log?.Invoke("capture stop (" + reason + ")");
        }

        // Kept for RuntimeAudit and 0.4.x callers: stops capture and broadcast now; the next Tick starts a
        // new stream id if the camera is still enabled.
        public void Shutdown() => StopAll("shutdown");

        void ClearPreview()
        {
            self?.Dispose(); self = null;
            preview.Dispose(); lastLocal = 0;
        }

        // ------------------------------------------------------------------ reports

        long LiveSum(int what)
        {
            long n = 0;
            foreach (var r in remotes.Values)
                switch (what)
                {
                    case 0: n += r.Gate.Gaps; break;
                    case 1: n += r.Gate.Renumbers; break;
                    case 2: n += r.Presence.Freezes; break;
                    case 3: n += r.Presence.Watchdogs; break;
                    default: n += r.Presence.DecoderLosses; break;
                }
            return n;
        }

        // One invariant-culture line every 15 s (Plugin appends Diagnostics and the Photon line).
        public string Report()
        {
            var c = CultureInfo.InvariantCulture;
            var b = new StringBuilder(1536);
            var v = ActiveValues;
            b.Append("camera=").Append(Status).Append(" device=").Append(CameraDevice)
             .Append(" captureFps=").Append(CaptureRate.ToString("F1", c)).Append(" encodeFps=").Append(EncodeRate.ToString("F1", c))
             .Append(" avgMs=").Append(AverageUpdateMs.ToString("F2", c)).Append(" peakMs=").Append(PeakUpdateMs.ToString("F2", c))
             .Append(" stream=").Append(lifecycle.Outgoing.ToString(c)).Append(" streamIds=").Append(lifecycle.Started.ToString(c))
             .Append(" preview=").Append(previewOnly ? "only" : "no").Append(" previewUploads=").Append(previewUploads.ToString(c))
             .Append(" preset=").Append(settings.Preset.Value.ToString()).Append(" tier=").Append(ActiveTier.ToString()).Append(' ').Append(v.ToString())
             .Append(" retry=").Append(media.RetryAttempt.ToString(c)).Append('/').Append(media.RetryMax.ToString(c))
             .Append(" net=").Append(transport.Status).Append(" recipients=").Append(transport.Recipients.ToString(c))
             .Append(" sentChunks=").Append(transport.Sent.ToString(c)).Append(" receivedChunks=").Append(transport.Received.ToString(c))
             .Append(" rejected=").Append(transport.Rejected.ToString(c)).Append(" droppedFrames=").Append(transport.Dropped.ToString(c))
             .Append(" dropsPerMin=").Append(dropsPerMinute.ToString(c))
             .Append(" remote=").Append(remotes.Count.ToString(c)).Append(" newRemotes=").Append(newRemotes.ToString(c)).Append(" endedRemotes=").Append(endedRemotes.ToString(c))
             .Append(" streamSwitches=").Append(streamSwitches.ToString(c))
             .Append(" gateGaps=").Append((closedGaps + LiveSum(0)).ToString(c)).Append(" renumbers=").Append((closedRenumbers + LiveSum(1)).ToString(c))
             .Append(" freezes=").Append((closedFreezes + LiveSum(2)).ToString(c)).Append(" watchdogs=").Append((closedWatchdogs + LiveSum(3)).ToString(c))
             .Append(" decoderLosses=").Append((closedLosses + LiveSum(4)).ToString(c)).Append(" decoderRestarts=").Append(decoderRestarts.ToString(c))
             .Append(" keyReqAsked=").Append(keyRequestsAsked.ToString(c)).Append(" keyReqFromViewers=").Append(keyRequestsFromViewers.ToString(c))
             .Append(" paused=").Append(paused ? "1" : "0").Append(" watch=[").Append(Join(watch)).Append(']')
             .Append(" faults=").Append(FaultTotal().ToString(c)).Append(" logDropped=").Append(SessionLog.Dropped.ToString(c));
            foreach (var pair in remotes)
            {
                var r = pair.Value; var p = r.Presence;
                b.Append(" a").Append(pair.Key.ToString(c)).Append('[').Append(p.State.ToString()).Append(' ').Append(p.StateSeconds.ToString("F0", c)).Append("s fpm=")
                 .Append(p.FreezesPerMinute.ToString(c)).Append(" freezes=").Append(p.Freezes.ToString(c)).Append(" hidden=").Append(p.HiddenSeconds.ToString("F0", c))
                 .Append("s wd=").Append(p.Watchdogs.ToString(c)).Append(" lost=").Append(p.DecoderLosses.ToString(c))
                 .Append(" dec=").Append((r.Decoder != null ? r.Decoder.Decoded : 0).ToString(c)).Append(" up=").Append(r.Uploads.ToString(c))
                 .Append(" gaps=").Append(r.Gate.Gaps.ToString(c)).Append(" skips=").Append(r.Gate.Skips.ToString(c)).Append(']');
            }
            b.Append(" error=").Append(Error).Append(" | ").Append(transport.Stats.Summary());
            return b.ToString();
        }

        // "Copy report": a summary in the menu language for the chat plus the technical lines.
        public string BuildReport()
        {
            var b = new StringBuilder(4096);
            var cam = Camera;
            b.Append("PEAK Webcam ").Append(BuildInfo.Full).Append(L.T(" · протокол ", " · protocol ", " · протокол ")).Append(Strings.Int(WebcamProtocol.Version)).Append('\n');
            b.Append(L.T("Камера: ", "Camera: ", "Камера: ")).Append(settings.Enabled.Value ? L.T("включена", "on", "увімкнена") : previewOnly ? L.T("проверка (без эфира)", "test (not live)", "перевірка (без етеру)") : L.T("выключена", "off", "вимкнена"));
            string state = Strings.StateText(media.State);
            if (state.Length > 0) b.Append(" · ").Append(state);
            if (!string.IsNullOrEmpty(cam.Device)) b.Append(" · ").Append(cam.Device);
            b.Append(L.T(" · захват ", " · capture ", " · захоплення ")).Append(Strings.Decimal(CaptureRate, 1)).Append(L.T(", сжатие ", ", encoding ", ", стиснення ")).Append(Strings.Decimal(EncodeRate, 1)).Append(L.T(" кадров/с\n", " fps\n", " кадрів/с\n"));
            if ((cam.Phase == CameraPhase.Error || cam.Phase == CameraPhase.Retrying) && !string.IsNullOrEmpty(cam.RawError))
                b.Append(L.T("Ошибка камеры: ", "Camera error: ", "Помилка камери: ")).Append(Strings.TranslateError(cam.RawError)).Append('\n');
            var v = ActiveValues;
            b.Append(L.T("Качество: ", "Quality: ", "Якість: ")).Append(Strings.TierName(settings.Preset.Value));
            if (settings.Preset.Value == QualityPreset.Auto) b.Append(" → ").Append(Strings.TierName(ActiveTier));
            b.Append(" (").Append(Strings.Int(v.Size)).Append(" × ").Append(Strings.Int(v.Size)).Append(", ").Append(Strings.FramesPerSecond(v.Fps)).Append(", ").Append(Strings.Int(v.Kbps)).Append(L.T(" кбит/с)\n", " kbps)\n", " кбіт/с)\n"));
            // Ukrainian needs verb agreement: «вас бачить 1 гравець», «вас бачать 2 гравці».
            string seenBy = L.Current == L.En ? "yes, seen by "
                : L.Current == L.Uk ? "йде, вас " + L.Plural(transport.Recipients, "видят", "видят", "видят", "see", "see", "бачить", "бачать", "бачать") + " "
                : "идёт, вас видят ";
            b.Append(L.T("Эфир: ", "Live: ", "Етер: ")).Append(cam.Broadcasting ? seenBy + Strings.Players(transport.Recipients) : L.T("нет", "no", "немає")).Append('\n');
            if (transport.InRoom)
                b.Append(L.Current == L.En ? "Room: " + Strings.Int(health.PeersInRoom) + (health.PeersInRoom == 1 ? " player, " : " players, ") + Strings.Int(health.PeersWithMod) + " with the mod"
                        : L.Current == L.Uk ? "Кімната: гравців " + Strings.Int(health.PeersInRoom) + ", з модом " + Strings.Int(health.PeersWithMod)
                        : "Комната: игроков " + Strings.Int(health.PeersInRoom) + ", с модом " + Strings.Int(health.PeersWithMod))
                 .Append(L.T(", пинг ", ", ping ", ", пінг ")).Append(health.PingMs >= 0 ? Strings.Int(health.PingMs) + L.T(" мс", " ms", " мс") : "—").Append(L.T(", канал видео: ", ", video channel: ", ", канал відео: ")).Append(transport.DedicatedChannel ? L.T("отдельный (3)", "dedicated (3)", "окремий (3)") : L.T("общий (0)", "shared (0)", "спільний (0)")).Append('\n');
            else b.Append(L.T("Комната: вы не в комнате\n", "Room: you're not in a room\n", "Кімната: ви не в кімнаті\n"));
            for (int i = 0; i < peers.Count; i++)
            {
                var p = peers[i];
                if (p == null || p.IsSelf) continue;
                b.Append("• ").Append(string.IsNullOrEmpty(p.Name) ? L.T("Игрок", "Player", "Гравець") : p.Name).Append(" — ").Append(p.Actor > 0 ? PeerStates.Pill(p.State, p.Protocol) : L.T("НЕ В КОМНАТЕ", "NOT IN THE ROOM", "НЕ В КІМНАТІ"))
                 .Append(": ").Append(p.Actor > 0 ? PeerStates.Explain(p, settings) : L.T("камера скрыта вами", "you hid this camera", "ви приховали цю камеру"));
                if (p.SeesMe) b.Append(L.T(" Видит вас.", " Sees you.", " Бачить вас."));
                if (p.OtherBuild) b.Append(L.T(" Другая сборка: ", " Different build: ", " Інша збірка: ")).Append(p.Build).Append('.');
                b.Append('\n');
            }
            b.Append(L.T("\n--- технические данные ---\n", "\n--- technical data ---\n", "\n--- технічні дані ---\n")).Append(Report()).Append('\n')
             .Append(diag.Last.Format()).Append('\n').Append(DiagnosticsProbe.PhotonLine()).Append('\n')
             .Append(L.T("Лог: ", "Log: ", "Лог: ")).Append(SessionLog.File ?? "—");
            return b.ToString();
        }

        static string Join(int[] actors)
        {
            if (actors == null || actors.Length == 0) return "";
            var b = new StringBuilder(actors.Length * 4);
            for (int i = 0; i < actors.Length; i++) { if (i > 0) b.Append(','); b.Append(actors[i].ToString(CultureInfo.InvariantCulture)); }
            return b.ToString();
        }

        static bool SameSet(int[] a, int[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        long FaultTotal() { long n = 0; for (int i = 0; i < StageCount; i++) n += faultCount[i]; return n; }

        // Rate-limited (one line per stage per 10 s); never touches the camera.
        void Fault(int stage, Exception ex)
        {
            faultCount[stage]++;
            double now = MediaClock.Now;
            if (now < faultNext[stage]) return;
            faultNext[stage] = now + FaultLogInterval;
            log?.Invoke("runtime error in " + StageNames[stage] + " (" + faultCount[stage].ToString(CultureInfo.InvariantCulture) + " so far): " + ex);
        }

        public static UnityEngine.Camera CurrentCamera() => MainCamera.instance != null ? MainCamera.instance.GetComponent<UnityEngine.Camera>() : UnityEngine.Camera.main;

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            try { transport.StopBroadcast(); } catch (Exception ex) { log?.Invoke("dispose: " + ex.Message); }
            try { media.Request(null); } catch (Exception ex) { log?.Invoke("dispose: " + ex.Message); }
            try { transport.Dispose(); } catch (Exception ex) { log?.Invoke("dispose: " + ex.Message); }
            try { ClearRemote(); } catch (Exception ex) { log?.Invoke("dispose: " + ex.Message); }
            try { media.Dispose(); } catch (Exception ex) { log?.Invoke("dispose: " + ex.Message); }
            try { ClearPreview(); } catch (Exception ex) { log?.Invoke("dispose: " + ex.Message); }
            try { prefs.Save(); } catch (Exception ex) { log?.Invoke("dispose: " + ex.Message); }
        }
    }
}
