namespace PeakWebcam
{
    public enum FrameDecision { Restart, Skip, Feed }

    // Continuity for one incoming stream. A lost unreliable frame must never blank the
    // picture: the decoder simply pauses until the next random-access frame arrives.
    // Call Accept exactly once per delivered frame. Restart means "new decoder": feed the frame
    // to it when it is a keyframe (a P-frame Restart leaves the gate suspended).
    public sealed class FrameGate
    {
        // A keyframe this far below the last sequence is a renumbered stream (an old sender that
        // restarted its counter), not a late duplicate.
        public const uint RenumberDistance = 64;
        long stream;
        uint last;
        bool suspended = true;
        public long Stream => stream;
        public uint Last => last;
        public bool Suspended => suspended;
        public long Gaps { get; private set; }      // frames lost inside a stream
        public long Feeds { get; private set; }     // frames handed to the decoder
        public long Skips { get; private set; }     // frames withheld (duplicates, waiting for a keyframe)
        public long Switches { get; private set; }  // stream id changes after the first stream
        public long Renumbers { get; private set; }

        public FrameDecision Accept(long id, uint sequence, bool keyframe)
        {
            if (id != stream)
            {
                if (stream != 0) Switches++;
                stream = id; last = sequence; suspended = !keyframe;
                if (keyframe) Feeds++;
                return FrameDecision.Restart;
            }
            if (sequence == 0) { suspended = true; Skips++; return FrameDecision.Skip; }
            if (keyframe && (ulong)sequence + RenumberDistance < last)
            {
                last = sequence; suspended = false; Gaps++; Feeds++; Renumbers++;
                return FrameDecision.Restart;
            }
            if (sequence <= last) { Skips++; return FrameDecision.Skip; }
            bool contiguous = sequence == last + 1;
            last = sequence;
            if (suspended)
            {
                if (!keyframe) { if (!contiguous) Gaps++; Skips++; return FrameDecision.Skip; }
                suspended = false; Feeds++; return FrameDecision.Feed;
            }
            if (contiguous) { Feeds++; return FrameDecision.Feed; }
            Gaps++;
            if (keyframe) { Feeds++; return FrameDecision.Feed; }
            suspended = true; Skips++; return FrameDecision.Skip;
        }

        public void Reset() { stream = 0; last = 0; suspended = true; }
        public bool BelongsTo(long id) => stream == id;
    }
}
