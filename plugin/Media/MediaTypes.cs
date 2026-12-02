using System;
using System.Diagnostics;
using System.Threading;

namespace PeakWebcam.Media
{
    public static class MediaClock
    {
        public static double Now => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
    }

    // Ownership of the arrays transfers to the receiver. Published frames are immutable.
    public sealed class RawFrame
    {
        public readonly byte[] Rgba;
        public readonly int Width, Height;
        public readonly long Generation;
        public readonly double At;
        public RawFrame(byte[] rgba, int width, int height, long generation)
        { Rgba = rgba; Width = width; Height = height; Generation = generation; At = MediaClock.Now; }
    }

    public sealed class EncodedFrame
    {
        public readonly byte[] Data;
        public readonly int Width, Height, Fps;
        public readonly uint Sequence;
        public readonly bool Keyframe;
        // The encoder re-submitted the previous camera frame because the camera delivered
        // nothing new (keeps the GOP time-stable). Receivers may dim the picture.
        public readonly bool SourceStale;
        public readonly long Stream;
        public readonly double At;
        public EncodedFrame(byte[] data, int width, int height, int fps, long stream, uint sequence, bool keyframe, bool sourceStale = false)
        { Data = data; Width = width; Height = height; Fps = fps; Stream = stream; Sequence = sequence; Keyframe = keyframe; SourceStale = sourceStale; At = MediaClock.Now; }
    }

    // One per capture request (stream id). Every EncoderPipe created for the request -
    // including retries after a camera stall - stamps frames from the same counter, so the
    // sequence never goes backwards inside a stream id. A new encoder calls Skip(1) first so
    // receivers see a gap and resynchronise at that encoder's first keyframe.
    public sealed class SequenceCounter
    {
        long value;
        public uint Next() => unchecked((uint)Interlocked.Increment(ref value));
        public void Skip(int count) { Interlocked.Add(ref value, Math.Max(0, count)); }
        public uint Current => unchecked((uint)Interlocked.Read(ref value));
    }

    public sealed class Latest<T> where T : class
    {
        T value;
        public void Put(T item) { Interlocked.Exchange(ref value, item); }
        public T Take() => Interlocked.Exchange(ref value, null);
        public void Clear() { Interlocked.Exchange(ref value, null); }
    }

    public sealed class Cadence
    {
        double next;
        public bool Due(double now, int fps)
        {
            if (now + 0.0001 < next) return false;
            double step = 1.0 / Math.Max(1, fps);
            next = next <= 0 || now - next > step * 2 ? now + step : next + step;
            return true;
        }
    }

    public sealed class MediaRequest
    {
        public string Executable, Device = "";
        // Friendly name saved with Device (DeviceLabel). Only a fallback match for a replugged camera
        // whose id changed; not part of Key.
        public string DeviceLabel = "";
        // Optional separate executable for the x264 encoder (tests run a fake camera binary as
        // Executable while still encoding with real ffmpeg). null = Executable.
        public string EncoderExecutable;
        public int CaptureWidth = 640, CaptureHeight = 480, CaptureFps = 30, Size = 320, Fps = 15, Bitrate = 300;
        public bool Mirror = true, Flip, Broadcast = true;
        public bool AutoFallback = true;
        // true = "Auto" capture mode: virtual cameras (OBS etc.) open in their native mode first
        // and the mode that worked is remembered per device. false = always request
        // CaptureWidth x CaptureHeight @ CaptureFps first.
        public bool CaptureModeAuto = true;
        public long Generation;
        public string SyntheticInput;
        public const string ImagePrefix = "image:";
        public string Key => string.Join("|", Executable, EncoderExecutable, CameraCatalog.Canonical(Device), CaptureWidth, CaptureHeight, CaptureFps, Size, Fps, Bitrate, Mirror, Flip, Broadcast, AutoFallback, CaptureModeAuto, SyntheticInput);
    }

    public sealed class CameraDevice
    {
        public string Name, Id;
        public bool Virtual;
        public override string ToString() => Name;
    }
}
