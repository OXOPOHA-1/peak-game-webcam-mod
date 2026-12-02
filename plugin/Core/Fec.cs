using System;

namespace PeakWebcam
{
    // XOR parity over groups of `span` consecutive data chunks. Group g covers data
    // chunks [g*span, min((g+1)*span, dataChunks)). Each data payload counts as zero-padded, so
    // the parity is as long as the group's first (longest) chunk. One parity per group rebuilds
    // exactly one lost data chunk of that group.
    public static class Fec
    {
        public const int KeyframeSpan = 4;
        const int Payload = WebcamProtocol.MaxChunkPayload;

        public static int Groups(int dataChunks, int span) => span <= 0 || dataChunks <= 0 ? 0 : (dataChunks + span - 1) / span;
        public static int GroupOf(int index, int span) => index / span;
        public static int GroupSize(int dataChunks, int group, int span) => Math.Min(span, dataChunks - group * span);
        public static int ParityLength(int total, int group, int span) => WebcamProtocol.ChunkLength(total, group * span);

        // Writes the parity of `group` to dst[offset..] and returns its length.
        public static int Encode(byte[] data, int total, int group, int span, byte[] dst, int offset)
        {
            int first = group * span, count = GroupSize(WebcamProtocol.Chunks(total), group, span), length = ParityLength(total, group, span);
            Buffer.BlockCopy(data, first * Payload, dst, offset, length);
            for (int i = first + 1; i < first + count; i++) Xor(data, i * Payload, dst, offset, WebcamProtocol.ChunkLength(total, i));
            return length;
        }

        // Rebuilds data chunk `missing` of `frame` in place from the parity and the other chunks of its group,
        // which must all be present.
        public static void Rebuild(byte[] frame, int total, int span, int missing, byte[] parity, int parityOffset)
        {
            int group = missing / span, first = group * span, count = GroupSize(WebcamProtocol.Chunks(total), group, span);
            int length = WebcamProtocol.ChunkLength(total, missing), at = missing * Payload;
            Buffer.BlockCopy(parity, parityOffset, frame, at, length);
            for (int i = first; i < first + count; i++)
            {
                if (i == missing) continue;
                Xor(frame, i * Payload, frame, at, Math.Min(length, WebcamProtocol.ChunkLength(total, i)));
            }
        }

        static void Xor(byte[] source, int sourceOffset, byte[] target, int targetOffset, int count)
        {
            for (int k = 0; k < count; k++) target[targetOffset + k] ^= source[sourceOffset + k];
        }
    }
}
