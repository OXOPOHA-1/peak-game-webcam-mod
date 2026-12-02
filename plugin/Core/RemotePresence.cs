using System;

namespace PeakWebcam
{
    // Aging clock shared by every RemotePresence. It advances only while the local message queue
    // runs, and a single long frame (scene load, hitch) ages at most MaxStep: no video can
    // arrive while the main thread is blocked, so that time must not count against a sender.
    public sealed class PresenceClock
    {
        public const double MaxStep = 1;
        double now, wall = double.NaN;
        bool paused;
        public double Now => now;
        public bool Paused => paused;
        // Once per frame on the main thread, before any RemotePresence call of that frame.
        public void Advance(double wallNow, bool pausedNow)
        {
            if (!double.IsNaN(wall) && !paused && !pausedNow) now += Math.Min(MaxStep, Math.Max(0, wallNow - wall));
            wall = wallNow; paused = pausedNow;
        }
    }

    public enum PresenceAction { None, SoftReset }

    // What one remote webcam should look like right now. Pure; one per Remote.
    // The picture is held through gaps instead of blinking: Live -> Frozen (dimmed) -> Stalled
    // (hidden). Only End() (Stop, mute, unsubscribe, player left) removes it at once.
    public sealed class RemotePresence
    {
        public const double LiveWindow = 2, StallAfter = 12, SwitchLimit = 10, KeyframeWatchdog = 3, DecoderCooldown = .5, FreezeGap = .75;
        public const float DimBrightness = .6f;
        const int FreezeHistory = 32;
        readonly PresenceClock clock;
        readonly double[] freezes = new double[FreezeHistory];
        RemoteState state = RemoteState.Connecting;
        double stateSince, lastDecoded, lastActivity, keyFedAt = -1, switchAt, restartAt, updatedAt;
        long stream, pictureStream;
        bool hasPicture, stale, freezeCounted;
        int freezeCursor;

        public RemotePresence(PresenceClock clock)
        {
            this.clock = clock ?? throw new ArgumentNullException(nameof(clock));
            stateSince = lastActivity = updatedAt = clock.Now;
            for (int i = 0; i < FreezeHistory; i++) freezes[i] = double.NegativeInfinity;
        }

        public RemoteState State => state;
        public double StateSeconds => clock.Now - stateSince;
        public bool HasPicture => hasPicture;
        public long Stream => stream;                 // newest stream id seen from the sender
        public long PictureStream => pictureStream;   // stream of the picture on screen
        public double PictureAge => hasPicture ? clock.Now - lastDecoded : double.PositiveInfinity;
        public double SilenceSeconds => clock.Now - lastActivity;
        public bool Visible => state == RemoteState.Live || state == RemoteState.Frozen || state == RemoteState.Switching;
        public bool Ended => state == RemoteState.Ended;
        public float Brightness
        {
            get
            {
                if (state == RemoteState.Frozen) return DimBrightness;
                if (state == RemoteState.Switching) return PictureAge > LiveWindow ? DimBrightness : 1f;
                return state == RemoteState.Live && stale ? DimBrightness : 1f;
            }
        }
        public bool DecoderAllowed => clock.Now >= restartAt;
        public long Freezes { get; private set; }
        public long Watchdogs { get; private set; }
        public long DecoderLosses { get; private set; }
        public double HiddenSeconds { get; private set; }  // time spent hidden (Connecting/Stalled) while not Ended
        public int FreezesPerMinute
        {
            get
            {
                int count = 0; double now = clock.Now;
                for (int i = 0; i < FreezeHistory; i++) if (now - freezes[i] <= 60) count++;
                return count;
            }
        }

        // Any accepted chunk or frame from this sender.
        public void Activity() { lastActivity = clock.Now; }

        // The frame gate restarted on a different stream id (soft switch or first stream).
        public void StreamStarted(long id)
        {
            if (state == RemoteState.Ended || id == stream) return;
            stream = id; stale = false; keyFedAt = -1; lastActivity = clock.Now;
            if (state == RemoteState.Switching) return; // the first switch's deadline still holds
            if (state == RemoteState.Live || state == RemoteState.Frozen) { switchAt = clock.Now; Enter(RemoteState.Switching); }
            else Enter(RemoteState.Connecting);
        }

        // A frame was handed to the decoder.
        public void Fed(bool keyframe, bool sourceStale)
        {
            if (state == RemoteState.Ended) return;
            lastActivity = clock.Now; stale = sourceStale;
            if (keyframe && keyFedAt < 0) keyFedAt = clock.Now;
        }

        // A decoded frame of `id` was taken from the decoder. Call it for every frame taken,
        // whether or not it was uploaded, or the keyframe watchdog fires.
        public void Decoded(long id)
        {
            if (state == RemoteState.Ended || id != stream || id == 0) return;
            lastDecoded = clock.Now; pictureStream = id; hasPicture = true; keyFedAt = -1; freezeCounted = false;
            if (state != RemoteState.Live) Enter(RemoteState.Live);
        }

        public void End() { if (state != RemoteState.Ended) Enter(RemoteState.Ended); }

        // Once per frame after PresenceClock.Advance. `advertised` is the sender's published stream id
        // (0 = not broadcasting). Returns SoftReset when the decoder must be rebuilt (the texture and
        // billboard are never touched by these watchdogs).
        public PresenceAction Update(long advertised, bool decoderUnhealthy)
        {
            double now = clock.Now;
            if (state == RemoteState.Ended) { updatedAt = now; return PresenceAction.None; }
            if (!Visible) HiddenSeconds += Math.Max(0, now - updatedAt);
            updatedAt = now;
            var action = PresenceAction.None;
            if (decoderUnhealthy) { DecoderLosses++; restartAt = now + DecoderCooldown; keyFedAt = -1; action = PresenceAction.SoftReset; }
            else if (keyFedAt >= 0 && now - keyFedAt > KeyframeWatchdog) { Watchdogs++; keyFedAt = -1; action = PresenceAction.SoftReset; }

            double silence = now - lastActivity;
            switch (state)
            {
                case RemoteState.Switching:
                    if (now - switchAt > SwitchLimit || silence > StallAfter) Enter(RemoteState.Stalled);
                    break;
                case RemoteState.Connecting:
                    if (now - stateSince > StallAfter || silence > StallAfter) Enter(RemoteState.Stalled);
                    break;
                case RemoteState.Live:
                case RemoteState.Frozen:
                    double age = now - lastDecoded;
                    if (age >= FreezeGap && !freezeCounted) { freezeCounted = true; Freezes++; freezes[freezeCursor] = now; freezeCursor = (freezeCursor + 1) % FreezeHistory; }
                    if (age < LiveWindow) break;
                    bool held = age <= StallAfter && silence <= StallAfter && advertised > 0 && advertised >= pictureStream;
                    Enter(held ? RemoteState.Frozen : RemoteState.Stalled);
                    break;
            }
            return action;
        }

        void Enter(RemoteState next) { if (state == next) return; state = next; stateSince = clock.Now; }
    }
}
