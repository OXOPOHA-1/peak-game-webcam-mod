using System;
using System.Collections;
using System.Reflection;
using ExitGames.Client.Photon;
using Photon.Pun;

namespace PeakWebcam
{
    // Channel ownership: 0 = PEAK/PUN, 1 = PEAK Director (another mod by the same author), 2 = spare, 3 = webcam.
    // ChannelCount is read only when PhotonPeer.Connect rebuilds EnetPeer.channelArray, so it may be
    // raised only while disconnected, and channel 3 may be used only when the LIVE array has it:
    // a channel >= the live count either throws inside RaiseEvent or puts the client into
    // Disconnecting (SendError), which refuses every game operation.
    public static class PhotonChannels
    {
        public const byte VideoChannel = 3, RequiredChannels = 4;
        static readonly FieldInfo PeerBase = typeof(PhotonPeer).GetField("peerBase", BindingFlags.Instance | BindingFlags.NonPublic);
        static Type arrayOwner;
        static FieldInfo channelArray;
        static Type channelType;
        static FieldInfo outgoingReliable, outgoingUnreliable;

        // Plugin.Awake (before PEAK's first connect) and every Tick while disconnected. Only raises.
        public static void RequestChannels()
        {
            try
            {
                var peer = PhotonNetwork.NetworkingClient?.LoadBalancingPeer;
                if (peer != null && peer.PeerState == PeerStateValue.Disconnected && peer.ChannelCount < RequiredChannels)
                    peer.ChannelCount = (byte)Math.Max(peer.ChannelCount, RequiredChannels);
            }
            catch (Exception) { }
        }

        // Channels of the current connection (EnetPeer.channelArray minus the control slot); 0 when
        // unknown or not UDP (TPeer has no channel array).
        public static int LiveChannels(PhotonPeer peer)
        {
            try
            {
                object core = peer == null ? null : PeerBase?.GetValue(peer);
                if (core == null) return 0;
                var type = core.GetType();
                if (type != arrayOwner) { arrayOwner = type; channelArray = type.GetField("channelArray", BindingFlags.Instance | BindingFlags.NonPublic); }
                return channelArray?.GetValue(core) is Array array ? Math.Max(0, array.Length - 1) : 0;
            }
            catch (Exception) { return 0; }
        }

        // Outgoing commands (reliable + unreliable) waiting on one channel of the live connection:
        // EnetChannel.outgoingReliableCommandsList / outgoingUnreliableCommandsList, the per-channel
        // part of QueuedOutgoingCommands. -1 when unknown (TCP, reflection failure, channel not live).
        // Main thread; reads two Queue.Count values without Photon's lock (an int read, never torn).
        public static int QueuedOnChannel(PhotonPeer peer, int channel)
        {
            try
            {
                object core = peer == null || channel < 0 ? null : PeerBase?.GetValue(peer);
                if (core == null) return -1;
                var type = core.GetType();
                if (type != arrayOwner) { arrayOwner = type; channelArray = type.GetField("channelArray", BindingFlags.Instance | BindingFlags.NonPublic); }
                // The last slot is the control channel (255), so `channel` must be below Length-1.
                if (!(channelArray?.GetValue(core) is Array array) || channel >= array.Length - 1) return -1;
                object item = array.GetValue(channel);
                if (item == null) return -1;
                var itemType = item.GetType();
                if (itemType != channelType)
                {
                    channelType = itemType;
                    outgoingReliable = itemType.GetField("outgoingReliableCommandsList", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                    outgoingUnreliable = itemType.GetField("outgoingUnreliableCommandsList", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                }
                if (outgoingReliable == null || outgoingUnreliable == null) return -1;
                if (!(outgoingReliable.GetValue(item) is ICollection reliable) || !(outgoingUnreliable.GetValue(item) is ICollection unreliable)) return -1;
                return reliable.Count + unreliable.Count;
            }
            catch (Exception) { return -1; }
        }

        public static bool VideoChannelLive(PhotonPeer peer, int liveChannels) =>
            peer != null && peer.UsedProtocol == ConnectionProtocol.Udp && peer.ChannelCount > VideoChannel && liveChannels > VideoChannel;
    }
}
