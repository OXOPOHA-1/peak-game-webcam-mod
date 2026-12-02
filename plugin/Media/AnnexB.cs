using System;

namespace PeakWebcam.Media
{
    public static class AnnexB
    {
        public static bool Has(byte[] data, int type)
        {
            for (int i = 0; i + 3 < data.Length; i++)
            {
                if (data[i] != 0 || data[i + 1] != 0) continue;
                int n = data[i + 2] == 1 ? i + 3 : i + 4 < data.Length && data[i + 2] == 0 && data[i + 3] == 1 ? i + 4 : -1;
                if (n >= 0 && (data[n] & 31) == type) return true;
            }
            return false;
        }
        public static bool IsRandomAccess(byte[] data) => Has(data, 5) && Has(data, 7) && Has(data, 8);
    }

    // Splits an Annex-B byte stream into access units at AUD (type 9) NAL units. Contiguous buffer
    // and a scan that resumes where the previous Push stopped: O(n) per byte instead of a full
    // rescan per read, one copy per emitted AU. Output is byte-identical to the 0.4.x List<byte>
    // parser for every chunking (MediaSuite "access unit parser ... byte-identical").
    public sealed class AccessUnitParser
    {
        public const int Limit = 128 * 1024;
        readonly byte[] buffer = new byte[Limit * 2];
        int length, resume, first = -1, firstEnd;
        public void Push(byte[] bytes, int count, Action<byte[]> emit)
        {
            if (length + count > Limit * 2) throw new InvalidOperationException("H264 access unit exceeds bound");
            Buffer.BlockCopy(bytes, 0, buffer, length, count); length += count;
            for (int i = resume; i + 3 < length; i++)
            {
                if (buffer[i] != 0 || buffer[i + 1] != 0) continue;
                int n = buffer[i + 2] == 1 ? i + 3 : i + 4 < length && buffer[i + 2] == 0 && buffer[i + 3] == 1 ? i + 4 : -1;
                if (n < 0 || (buffer[n] & 31) != 9) continue;
                if (first < 0) { first = i; firstEnd = n; i = n; continue; }
                var au = new byte[i];
                Buffer.BlockCopy(buffer, 0, au, 0, i);
                Buffer.BlockCopy(buffer, i, buffer, 0, length - i); length -= i;
                emit(au); i = -1; first = -1;
            }
            // The last four positions were inconclusive (a 4-byte start code may straddle reads);
            // positions inside the recorded first AUD were skipped by the scan and stay skipped.
            resume = Math.Max(0, length - 4);
            if (first >= 0 && resume <= firstEnd) resume = firstEnd + 1;
            if (length > Limit) throw new InvalidOperationException("H264 frame too large");
        }
        public void Complete(Action<byte[]> emit)
        {
            if (length == 0) return;
            var au = new byte[length]; Buffer.BlockCopy(buffer, 0, au, 0, length);
            length = 0; resume = 0; first = -1; emit(au);
        }
    }
}
