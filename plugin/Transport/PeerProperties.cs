using System;
using System.Text;
using ExitGames.Client.Photon;

namespace PeakWebcam
{
    // Player custom properties of protocol 3. Pure: works on Photon's Hashtable only.
    public static class PeerProperties
    {
        public const string Protocol = "pwc3", Channels = "pwc3c", Stream = "pwc3s", Watch = "pwc3w", Build = "pwcv", LegacyProtocol = "pwc2";
        public const int CurrentProtocol = 3, MaxWatch = 32, MaxBuild = 32;

        public static PeerInfo Read(Hashtable props, int localActor)
        {
            var info = new PeerInfo { Build = "" };
            if (props == null) return info;
            if (props[Protocol] is int version) info.Protocol = version;
            else if (props[LegacyProtocol] is int legacy && legacy == 2) info.Protocol = 2;
            if (props[Build] is string build) info.Build = build.Length > MaxBuild ? build.Substring(0, MaxBuild) : build;
            if (props[Stream] is long stream && stream > 0) info.Stream = stream;
            if (props[Channels] is int channels && channels > 0) info.Channels = channels;
            if (localActor > 0 && props[Watch] is int[] watch && watch.Length <= MaxWatch && Array.IndexOf(watch, localActor) >= 0) info.WatchesLocal = true;
            return info;
        }

        // After leaving a room: reset the room-specific keys in the local cached table (no network
        // call). PUN sends this table with the next join, which then advertises no watch and no stream.
        public static void ForgetRoomState(Hashtable cache)
        {
            if (cache == null) return;
            if (cache.ContainsKey(Watch)) cache[Watch] = new int[0];
            if (cache.ContainsKey(Stream)) cache[Stream] = 0L;
        }
    }

    // Publishes only the keys that changed and repairs keys whose server echo stays
    // different from the intent for RepairAfter seconds (PEAK's Player.Awake re-sends the
    // whole cached table and can overwrite a pending change with a stale value). Never writes pwc2*.
    public sealed class PropertySync
    {
        public const double VerifyInterval = 1, RepairAfter = 2;
        int channels;
        long stream;
        int[] watch = Array.Empty<int>();
        string build = "";
        bool sentProtocol, sentChannelsKnown, sentStreamKnown, sentBuildKnown;
        int sentChannels;
        long sentStream;
        int[] sentWatch;
        string sentBuild;
        double nextVerify, mismatchSince = -1;
        public long Repairs { get; private set; }
        public string LastRepairKeys { get; private set; } = "";

        // watch must be sorted and distinct; the array is kept by reference and never modified.
        public void SetIntent(int liveChannels, long streamId, int[] watching, string buildText)
        {
            channels = liveChannels; stream = Math.Max(0, streamId); watch = watching ?? Array.Empty<int>(); build = buildText ?? "";
        }

        // New room: the server holds whatever PUN sent at join (the cached local table).
        public void Reset(Hashtable echo)
        {
            object protocol = echo?[PeerProperties.Protocol], channelCount = echo?[PeerProperties.Channels], streamId = echo?[PeerProperties.Stream];
            sentProtocol = protocol is int p && p == PeerProperties.CurrentProtocol;
            sentChannelsKnown = channelCount is int; sentChannels = sentChannelsKnown ? (int)channelCount : 0;
            sentStreamKnown = streamId is long; sentStream = sentStreamKnown ? (long)streamId : 0;
            sentWatch = echo?[PeerProperties.Watch] as int[];
            sentBuild = echo?[PeerProperties.Build] as string; sentBuildKnown = sentBuild != null;
            mismatchSince = -1; nextVerify = 0;
        }

        // Keys whose intent differs from what was last sent, or null. Marks them as sent.
        public Hashtable Changes()
        {
            Hashtable diff = null;
            if (!sentProtocol) { (diff ??= new Hashtable())[PeerProperties.Protocol] = PeerProperties.CurrentProtocol; sentProtocol = true; }
            if (!sentChannelsKnown || sentChannels != channels) { (diff ??= new Hashtable())[PeerProperties.Channels] = channels; sentChannels = channels; sentChannelsKnown = true; }
            if (!sentStreamKnown || sentStream != stream) { (diff ??= new Hashtable())[PeerProperties.Stream] = stream; sentStream = stream; sentStreamKnown = true; }
            if (!SameWatch(sentWatch, watch)) { (diff ??= new Hashtable())[PeerProperties.Watch] = watch; sentWatch = watch; }
            if (!sentBuildKnown || sentBuild != build) { (diff ??= new Hashtable())[PeerProperties.Build] = build; sentBuild = build; sentBuildKnown = true; }
            if (diff != null) mismatchSince = -1;
            return diff;
        }

        // PUN's message queue is paused (loading): no echo can arrive and repairs would only queue up.
        // Restarts the mismatch timer, so a repair needs a full RepairAfter of mismatch after the
        // queue resumes, which leaves time for the echoes held during the load to be dispatched.
        public void Hold(double now) { mismatchSince = -1; nextVerify = now + RepairAfter; }

        // Compares the server echo with the intent once per VerifyInterval. Returns the keys to
        // publish again after a mismatch that lasted RepairAfter seconds, else null.
        public Hashtable Verify(double now, Hashtable echo)
        {
            if (now < nextVerify) return null;
            nextVerify = now + VerifyInterval;
            bool protocolOk = echo != null && echo[PeerProperties.Protocol] is int p && p == PeerProperties.CurrentProtocol;
            bool channelsOk = echo != null && echo[PeerProperties.Channels] is int c && c == channels;
            bool streamOk = echo != null && echo[PeerProperties.Stream] is long s && s == stream;
            bool watchOk = echo != null && SameWatch(echo[PeerProperties.Watch] as int[], watch);
            bool buildOk = echo != null && echo[PeerProperties.Build] is string b && b == build;
            if (protocolOk && channelsOk && streamOk && watchOk && buildOk) { mismatchSince = -1; return null; }
            if (mismatchSince < 0) { mismatchSince = now; return null; }
            if (now - mismatchSince < RepairAfter) return null;
            mismatchSince = now; Repairs++;
            var diff = new Hashtable(); var keys = new StringBuilder();
            if (!protocolOk) { diff[PeerProperties.Protocol] = PeerProperties.CurrentProtocol; keys.Append(PeerProperties.Protocol).Append(' '); }
            if (!channelsOk) { diff[PeerProperties.Channels] = channels; keys.Append(PeerProperties.Channels).Append(' '); }
            if (!streamOk) { diff[PeerProperties.Stream] = stream; keys.Append(PeerProperties.Stream).Append(' '); }
            if (!watchOk) { diff[PeerProperties.Watch] = watch; keys.Append(PeerProperties.Watch).Append(' '); }
            if (!buildOk) { diff[PeerProperties.Build] = build; keys.Append(PeerProperties.Build).Append(' '); }
            LastRepairKeys = keys.ToString().TrimEnd();
            sentProtocol = true; sentChannels = channels; sentChannelsKnown = true; sentStream = stream; sentStreamKnown = true; sentWatch = watch; sentBuild = build; sentBuildKnown = true;
            return diff;
        }

        static bool SameWatch(int[] a, int[] b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }
    }
}
