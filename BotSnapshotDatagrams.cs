using System;
using System.Net;
using System.Net.Sockets;

internal sealed class BotSnapshotDatagrams
{
    private const uint FragmentMagic = 0x31504652; // RFP1
    private const uint WideFragmentMagic = 0x32504652; // RFP2
    private const int LegacyHeaderBytes = 11;
    private const int WideHeaderBytes = 13;
    private const int PayloadBytes = 1024;
    private IPEndPoint source;
    private byte[] snapshot;
    private uint sequence;
    private int received;
    private bool[] seen;

    public static void Send(UdpClient udp, IPEndPoint destination, byte[] packet, int length)
        => Send(packet, length, (data, count) => udp.Send(data, count, destination));

    public static void Send(byte[] packet, int length, Action<byte[], int> send)
    {
        if (length <= PayloadBytes)
        {
            send(packet, length);
            return;
        }

        bool wide = length > ushort.MaxValue;
        int headerBytes = wide ? WideHeaderBytes : LegacyHeaderBytes;
        var fragment = new byte[headerBytes + PayloadBytes];
        Buffer.BlockCopy(BitConverter.GetBytes(wide ? WideFragmentMagic : FragmentMagic), 0, fragment, 0, 4);
        Buffer.BlockCopy(packet, 4, fragment, 4, 4);
        if (wide)
            Buffer.BlockCopy(BitConverter.GetBytes(length), 0, fragment, 8, 4);
        else
            Buffer.BlockCopy(BitConverter.GetBytes((ushort)length), 0, fragment, 8, 2);
        for (int index = 0; index * PayloadBytes < length; index++)
        {
            int offset = index * PayloadBytes;
            int bytes = Math.Min(PayloadBytes, length - offset);
            fragment[headerBytes - 1] = (byte)index;
            Buffer.BlockCopy(packet, offset, fragment, headerBytes, bytes);
            send(fragment, headerBytes + bytes);
        }
    }

    // Only complete snapshots are passed on. A newer sequence replaces a missing fragment.
    public byte[] Accept(byte[] packet, IPEndPoint remote)
    {
        if (packet.Length < 4)
            return packet;
        uint magic = BitConverter.ToUInt32(packet, 0);
        bool wide = magic == WideFragmentMagic;
        if (!wide && magic != FragmentMagic)
            return packet;
        int headerBytes = wide ? WideHeaderBytes : LegacyHeaderBytes;
        if (packet.Length < headerBytes)
            return null;

        uint number = BitConverter.ToUInt32(packet, 4);
        int total = wide ? BitConverter.ToInt32(packet, 8) : BitConverter.ToUInt16(packet, 8);
        int index = packet[headerBytes - 1];
        int offset = index * PayloadBytes;
        if (total <= PayloadBytes || total > RealBotSnapshot.MaxPacketBytes || offset >= total ||
            packet.Length != headerBytes + Math.Min(PayloadBytes, total - offset))
            return null;

        bool sameSource = source != null && source.Equals(remote);
        int delta = unchecked((int)(number - sequence));
        if (sameSource && delta < 0)
            return null;
        if (!sameSource || delta > 0)
        {
            source = new IPEndPoint(remote.Address, remote.Port);
            sequence = number;
            snapshot = new byte[total];
            seen = new bool[(total + PayloadBytes - 1) / PayloadBytes];
            received = 0;
        }

        if (snapshot.Length != total || seen[index])
            return null;
        Buffer.BlockCopy(packet, headerBytes, snapshot, offset, packet.Length - headerBytes);
        seen[index] = true;
        received++;
        if (received != seen.Length || RealBotSnapshot.GetRecordBytes(BitConverter.ToUInt32(snapshot, 0)) == 0 ||
            BitConverter.ToUInt32(snapshot, 4) != sequence)
            return null;

        return snapshot;
    }

    public void Reset()
    {
        source = null;
        snapshot = null;
        seen = null;
    }
}
