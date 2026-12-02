using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using UnityEngine;
using PeakWebcam.Media;

// Cross-module contracts. Media, transport, runtime and UI are developed against
// these types; change them only together with every consumer.
namespace PeakWebcam
{
    public enum DisplayShape { Square, Circle }

    public enum QualityPreset { Auto, Quality, Standard, Group, LowBandwidth, Custom }
    public enum CaptureModeSetting { Auto, Requested }
    public enum VideoChannelMode { Auto, Shared }
    public enum FecMode { Keyframes, All }
    public enum HudMode { Off, Problems, Always }
    public enum HudCorner { TopRight, TopLeft, BottomRight, BottomLeft }
    public enum MenuDock { Right, Center }

    public struct QualityValues
    {
        public int Size, Fps, Kbps;
        public QualityValues(int size, int fps, int kbps) { Size = size; Fps = fps; Kbps = kbps; }
        public override string ToString() => Size + "x" + Size + "/" + Fps + "fps/" + Kbps + "k";
    }

    // Fixed preset table. Auto resolves to one of the four fixed tiers at runtime.
    public static class Presets
    {
        public static readonly QualityValues Quality = new QualityValues(360, 15, 450);
        public static readonly QualityValues Standard = new QualityValues(320, 15, 300);
        public static readonly QualityValues Group = new QualityValues(240, 10, 150);
        public static readonly QualityValues LowBandwidth = new QualityValues(160, 10, 120);
        public static bool TryGet(QualityPreset preset, out QualityValues values)
        {
            switch (preset)
            {
                case QualityPreset.Quality: values = Quality; return true;
                case QualityPreset.Standard: values = Standard; return true;
                case QualityPreset.Group: values = Group; return true;
                case QualityPreset.LowBandwidth: values = LowBandwidth; return true;
                default: values = default; return false;
            }
        }
        // Inverse used by the Schema 7 migration: exact triple -> preset, else Custom.
        // 240/10/180 (the 0.4.x group preset) maps to Group.
        public static QualityPreset Infer(int size, int fps, int kbps)
        {
            if (size == 360 && fps == 15 && kbps == 450) return QualityPreset.Quality;
            if (size == 320 && fps == 15 && kbps == 300) return QualityPreset.Standard;
            if (size == 240 && fps == 10 && (kbps == 150 || kbps == 180)) return QualityPreset.Group;
            if (size == 160 && fps == 10 && kbps == 120) return QualityPreset.LowBandwidth;
            return QualityPreset.Custom;
        }
    }

    // Presence of one remote webcam.
    public enum RemoteState { Connecting, Live, Frozen, Switching, Stalled, Ended }

    // Local camera phase as the UI shows it (mapped from CaptureService.State plus settings).
    public enum CameraPhase { Off, Stopping, Starting, Searching, Opening, Running, Retrying, Error }

    public struct CameraStatus
    {
        public CameraPhase Phase;
        public string Device;          // friendly name of the device in use ("" if none)
        public string RawError;        // untranslated error text from the media layer ("" if none)
        public int RetryAttempt, RetryMax;
        public double NextRetryIn;     // seconds until the next background retry, 0 = none scheduled
        public double CaptureFps, EncodeFps;
        public bool Broadcasting;      // publishing a stream id to the room
        public bool PreviewOnly;       // "check camera" mode: capture runs, nothing is sent
        public bool BroadcastSetting;  // [Webcam] Broadcast
        public bool InRoom;
    }

    // Why a player's webcam is (not) visible; derived in priority order by PeerStates.Derive.
    public enum PeerState { Self, NoMod, OldVersion, Hidden, ReceiveOff, CameraOff, Loading, Connecting, Stalled, Freezing, Live, Far, Limit }

    // Raw facts about one other player, gathered by the runtime each UI refresh.
    public struct PeerFacts
    {
        public bool IsSelf;
        public int Protocol;              // 0 = no mod, 2 = 0.4.x, 3 = current
        public bool Hidden;               // hidden by the local player
        public bool ReceiveOn;            // local [Network] Receive
        public bool Streaming;            // peer advertises a stream id > 0
        public bool HasCharacter;
        public bool Watched;              // in the local watch list (subscribed)
        public bool InRadius;
        public bool OverLimit;            // in radius but cut by MaxRemote
        public bool HasRemote;            // a Remote object exists
        public RemoteState Presence;      // valid when HasRemote
        public double PresenceSeconds;    // time spent in the current presence state
        public int FreezesPerMinute;
    }

    // One row of the Players tab / Connection tab. Built by the runtime, read by the UI.
    public sealed class PeerView
    {
        public int Actor;
        public string Name = "";
        public string UserId = "";        // persistent identity key for hide/size prefs
        public bool IsSelf;
        public PeerState State;
        public double StateSeconds;       // e.g. seconds without picture for Stalled
        public int FreezesPerMinute;
        public bool SeesMe;               // this player currently receives my stream
        public bool Hidden;
        public float Scale = 1f;          // per-player billboard size multiplier
        public string Build = "";         // "0.5.0+abcd1234", "" if unknown
        public bool OtherBuild;           // protocol-compatible but a different build
        public float Distance = -1f;      // metres from my camera, -1 = unknown
        public int Protocol;
    }

    // Snapshot for the Connection tab. All rates are per second unless named.
    public sealed class NetworkHealth
    {
        public bool InRoom;
        public string Region = "";
        public int PingMs = -1;
        public bool DedicatedChannel;     // video on its own Photon channel
        public double SendKbps, ReceiveKbps;
        public long SentChunks, ReceivedChunks, RejectedChunks, DroppedFrames;
        public int DropsPerMinute;
        public int QueuedOutgoing, QueuedIncoming;
        public long ResentReliable;
        public int PeersInRoom, PeersWithMod, OldVersionPeers, OtherBuildPeers;
        public int Viewers, Watching;
        public double EstimatedRoomMessagesPerSecond;
        public double ModAverageMs, ModPeakMs;    // plugin main-thread cost
        public double WorstFrameMs;               // whole-window worst frame
        public int HitchesPerMinute;              // frames over 50 ms
        public int GcPerMinute;
        public QualityPreset ActiveTier;
        public QualityValues ActiveValues;
    }

    // Everything the settings UI / HUD needs from the runtime. Implemented by WebcamRuntime.
    public interface IWebcamUi
    {
        WebcamSettings Settings { get; }

        // Local camera
        CameraStatus Camera { get; }
        Texture SelfPreview { get; }                 // ordinary bottom-up Texture2D, null when none
        CameraDevice[] Devices { get; }
        bool RefreshingDevices { get; }
        string EnumerationError { get; }             // "" if none
        void SetCamera(bool on);                     // master switch (F3)
        void ApplyVideo();                           // restart capture/encode with current settings (soft switch, no Stop)
        void RetryCamera();
        void RefreshDevices();
        bool PreviewOnly { get; set; }               // capture without broadcasting (menu "check camera")

        // Room / players
        IReadOnlyList<PeerView> Peers { get; }       // self first, then others; refreshed <= 4 Hz
        NetworkHealth Health { get; }
        QualityPreset ActiveTier { get; }            // resolved tier (never Auto)
        QualityValues ActiveValues { get; }
        void SetHidden(PeerView peer, bool hidden);  // persisted by UserId
        void SetPeerScale(PeerView peer, float scale);
        void SetAllHidden(bool hidden);

        // Tools
        string BuildReport();                        // summary in the menu language + technical report for clipboard
        void OpenLogFolder();
        void ShowInspect(float seconds);             // temporary third-person view, never persisted
        bool InspectActive { get; }
    }

    public static class BuildInfo
    {
        public const string Version = "0.6.0";
        static string build;
        // First 8 hex chars of the SHA-256 of the loaded plugin DLL; identifies the exact build.
        public static string Build
        {
            get
            {
                if (build != null) return build;
                try
                {
                    string path = typeof(BuildInfo).Assembly.Location;
                    using (var sha = SHA256.Create())
                    using (var stream = File.OpenRead(path))
                    {
                        byte[] hash = sha.ComputeHash(stream);
                        var text = new System.Text.StringBuilder(8);
                        for (int i = 0; i < 4; i++) text.Append(hash[i].ToString("x2"));
                        build = text.ToString();
                    }
                }
                catch { build = "dev"; }
                return build;
            }
        }
        public static string Full => Version + "+" + Build;
    }
}
