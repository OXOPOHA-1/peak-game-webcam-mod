using System;
using ExitGames.Client.Photon;
namespace PeakWebcam
{
    public static class PhotonPayload
    {
        // Event payload as an owned byte[] (Photon puts user data in CustomData, parameter 245).
        // Another mod may enable UseByteArraySlicePoolForEvents on the shared PUN peer; a pooled slice
        // is copied out because Photon recycles it after dispatch. Oversized slices are refused here.
        public static byte[] Extract(EventData data)
        {
            if (data.CustomData is byte[] bytes) return bytes;
            if (data.CustomData is ByteArraySlice slice && slice.Buffer != null && slice.Offset >= 0 && slice.Count >= WebcamProtocol.HeaderSize && slice.Count <= WebcamProtocol.MaxPacket && slice.Offset <= slice.Buffer.Length - slice.Count)
            {
                var owned = new byte[slice.Count]; Buffer.BlockCopy(slice.Buffer, slice.Offset, owned, 0, owned.Length); return owned;
            }
            return null;
        }
    }
}
