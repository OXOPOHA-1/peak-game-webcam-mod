using System;
namespace PeakWebcam.Media
{
    public static class Pixels
    {
        // Wire/capture/codec: RGBA top-down. Unity texture storage: bottom-up.
        public static void ToUnity(byte[] source, byte[] target, int w, int h)
        {
            int stride = checked(w * 4), count = checked(stride * h);
            if (source.Length != count || target.Length != count) throw new ArgumentException("Frame size mismatch");
            for (int row = 0; row < h; row++) Buffer.BlockCopy(source, row * stride, target, (h - 1 - row) * stride, stride);
        }
    }
}
