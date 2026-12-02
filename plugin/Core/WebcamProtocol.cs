using System;
using PeakWebcam.Media;

namespace PeakWebcam
{
    // One parsed event-199 packet. The payload stays inside Buffer at WebcamProtocol.HeaderSize.
    public struct VideoChunk
    {
        public byte Kind, FecSpan;
        public bool Keyframe, SourceStale;
        public int Width, Height, Fps, TotalLength, Index, DataChunks, Length, SendTime;
        public long Stream;
        public uint Sequence;
        public byte[] Buffer;
        public int ChunkIndex => Index;
        public int ChunkCount => DataChunks;
    }

    // Protocol 3 wire format. All integers little-endian.
    //  0 'PWC' | 3 version | 4 kind | 5 flags | 6 fps | 7 fecSpan | 8 stream i64 | 16 sequence u32
    // 20 sendTime i32 | 24 width u16 | 26 height u16 | 28 totalLength u32 | 32 index u16 | 34 dataChunks u16 | 36 payload
    public static class WebcamProtocol
    {
        public const byte Version = 3, Video = 1, Parity = 2, Stop = 3, KeyReq = 4;
        public const byte FlagKeyframe = 1, FlagSourceStale = 2, KnownFlags = FlagKeyframe | FlagSourceStale;
        public const int HeaderSize = 36, MaxChunkPayload = 1000, MaxPacket = HeaderSize + MaxChunkPayload;
        public const int MaxFrameBytes = 128 * 1024, MinDimension = 64, MaxDimension = 480, MaxFps = 30, MaxFecSpan = 16;
        public static readonly int MaxChunks = Chunks(MaxFrameBytes);

        public static void I32(byte[] b, int o, uint n) { for (int i = 0; i < 4; i++) b[o + i] = (byte)(n >> (8 * i)); }
        public static uint U32(byte[] b, int o) => (uint)(b[o] | b[o + 1] << 8 | b[o + 2] << 16 | b[o + 3] << 24);
        static void I64(byte[] b, int o, long n) { for (int i = 0; i < 8; i++) b[o + i] = (byte)(n >> (8 * i)); }
        static long R64(byte[] b, int o) { ulong n = 0; for (int i = 0; i < 8; i++) n |= (ulong)b[o + i] << (8 * i); return (long)n; }
        static void U16(byte[] b, int o, int n) { b[o] = (byte)n; b[o + 1] = (byte)(n >> 8); }
        static int R16(byte[] b, int o) => b[o] | b[o + 1] << 8;

        public static bool SizeValid(int w, int h) => w >= MinDimension && h >= MinDimension && w <= MaxDimension && h <= MaxDimension && (w & 1) == 0 && (h & 1) == 0;
        public static int Chunks(int size) => (size + MaxChunkPayload - 1) / MaxChunkPayload;
        public static int ChunkLength(int total, int index) => Math.Min(MaxChunkPayload, total - index * MaxChunkPayload);
        public static bool ValidFrame(EncodedFrame f) => f != null && f.Data != null && SizeValid(f.Width, f.Height) && f.Data.Length > 0 && f.Data.Length <= MaxFrameBytes && f.Fps >= 1 && f.Fps <= MaxFps && f.Stream > 0 && f.Sequence != 0;

        static void Header(byte[] b, byte kind, long stream)
        {
            b[0] = 80; b[1] = 87; b[2] = 67; b[3] = Version; b[4] = kind;
            for (int i = 5; i < HeaderSize; i++) b[i] = 0;
            I64(b, 8, stream);
        }
        static void FrameHeader(byte[] b, byte kind, EncodedFrame f, int sendTime, int fecSpan, int index)
        {
            if (!ValidFrame(f)) throw new ArgumentException("Invalid video frame");
            if (fecSpan < 0 || fecSpan > MaxFecSpan) throw new ArgumentOutOfRangeException(nameof(fecSpan));
            if (b == null || b.Length < MaxPacket) throw new ArgumentException("Packet buffer too small");
            Header(b, kind, f.Stream);
            b[5] = (byte)((f.Keyframe ? FlagKeyframe : 0) | (f.SourceStale ? FlagSourceStale : 0)); b[6] = (byte)f.Fps; b[7] = (byte)fecSpan;
            I32(b, 16, f.Sequence); I32(b, 20, unchecked((uint)sendTime)); U16(b, 24, f.Width); U16(b, 26, f.Height);
            I32(b, 28, (uint)f.Data.Length); U16(b, 32, index); U16(b, 34, Chunks(f.Data.Length));
        }

        // Writes data chunk `index` into dst (>= MaxPacket bytes) and returns the packet length.
        public static int WriteVideo(EncodedFrame f, int index, int sendTime, int fecSpan, byte[] dst)
        {
            FrameHeader(dst, Video, f, sendTime, fecSpan, index);
            int chunks = Chunks(f.Data.Length); if (index < 0 || index >= chunks) throw new ArgumentOutOfRangeException(nameof(index));
            int length = ChunkLength(f.Data.Length, index);
            Buffer.BlockCopy(f.Data, index * MaxChunkPayload, dst, HeaderSize, length);
            return HeaderSize + length;
        }
        // Writes the XOR parity of parity group `group` into dst and returns the packet length.
        public static int WriteParity(EncodedFrame f, int group, int sendTime, int fecSpan, byte[] dst)
        {
            if (fecSpan < 1) throw new ArgumentOutOfRangeException(nameof(fecSpan));
            FrameHeader(dst, Parity, f, sendTime, fecSpan, group);
            if (group < 0 || group >= Fec.Groups(Chunks(f.Data.Length), fecSpan)) throw new ArgumentOutOfRangeException(nameof(group));
            return HeaderSize + Fec.Encode(f.Data, f.Data.Length, group, fecSpan, dst, HeaderSize);
        }
        // Header-only Stop / KeyReq. For KeyReq `sequence` is the last good sequence (0 = none).
        public static int WriteControl(byte kind, long stream, uint sequence, byte[] dst)
        {
            if (kind != Stop && kind != KeyReq) throw new ArgumentOutOfRangeException(nameof(kind));
            if (stream <= 0) throw new ArgumentOutOfRangeException(nameof(stream));
            if (kind == Stop) sequence = 0;
            Header(dst, kind, stream); I32(dst, 16, sequence);
            return HeaderSize;
        }

        // Allocating conveniences for tests and tools; the send path uses the Write* methods.
        public static byte[] Build(EncodedFrame f, int index, int sendTime = 0, int fecSpan = 0) { var b = new byte[MaxPacket]; int n = WriteVideo(f, index, sendTime, fecSpan, b); Array.Resize(ref b, n); return b; }
        public static byte[] BuildParity(EncodedFrame f, int group, int fecSpan, int sendTime = 0) { var b = new byte[MaxPacket]; int n = WriteParity(f, group, sendTime, fecSpan, b); Array.Resize(ref b, n); return b; }
        public static byte[] StopPacket(long stream) { var b = new byte[HeaderSize]; WriteControl(Stop, stream, 0, b); return b; }
        public static byte[] KeyRequestPacket(long stream, uint lastGood) { var b = new byte[HeaderSize]; WriteControl(KeyReq, stream, lastGood, b); return b; }

        public static bool Parse(byte[] b, out VideoChunk c)
        {
            c = default;
            if (b == null || b.Length < HeaderSize || b.Length > MaxPacket || b[0] != 80 || b[1] != 87 || b[2] != 67 || b[3] != Version) return false;
            byte kind = b[4], flags = b[5]; long stream = R64(b, 8);
            if (stream <= 0 || (flags & ~KnownFlags) != 0) return false;
            if (kind == Stop || kind == KeyReq)
            {
                // Header-only envelopes: every frame field must be zero.
                if (b.Length != HeaderSize || flags != 0 || b[6] != 0 || b[7] != 0 || U32(b, 20) != 0 || U32(b, 24) != 0 || U32(b, 28) != 0 || U32(b, 32) != 0) return false;
                uint seq = U32(b, 16); if (kind == Stop && seq != 0) return false;
                c.Kind = kind; c.Stream = stream; c.Sequence = seq; c.Buffer = b;
                return true;
            }
            if (kind != Video && kind != Parity) return false;
            int fps = b[6], span = b[7], w = R16(b, 24), h = R16(b, 26), index = R16(b, 32), count = R16(b, 34);
            uint size = U32(b, 28), sequence = U32(b, 16);
            if (fps < 1 || fps > MaxFps || span > MaxFecSpan || !SizeValid(w, h) || size == 0 || size > MaxFrameBytes || sequence == 0) return false;
            int total = (int)size;
            if (count != Chunks(total)) return false;
            int length;
            if (kind == Video)
            {
                if (index >= count) return false;
                length = ChunkLength(total, index);
            }
            else
            {
                if (span < 1 || index >= Fec.Groups(count, span)) return false;
                length = Fec.ParityLength(total, index, span);
            }
            if (b.Length != HeaderSize + length) return false;
            c.Kind = kind; c.Stream = stream; c.Sequence = sequence; c.Keyframe = (flags & FlagKeyframe) != 0; c.SourceStale = (flags & FlagSourceStale) != 0;
            c.Fps = fps; c.FecSpan = (byte)span; c.SendTime = unchecked((int)U32(b, 20)); c.Width = w; c.Height = h; c.TotalLength = total;
            c.Index = index; c.DataChunks = count; c.Length = length; c.Buffer = b;
            return true;
        }
    }
}
