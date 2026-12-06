using System;
using System.Collections.Generic;

internal static class RealBotSnapshot
{
    public const uint Magic = 0x314D4652; // RFM1
    public const uint AnimationMagic = 0x324D4652; // RFM2
    public const uint SeatMagic = 0x334D4652; // RFM3
    public const uint DamageMagic = 0x344D4652; // RFM4
    public const uint TacticalMagic = 0x354D4652; // RFM5
    public const uint VehicleSeatMagic = 0x364D4652; // RFM6
    public const uint NativePoseMagic = 0x374D4652; // RFM7
    public const uint LiveRagdollMagic = 0x384D4652; // RFM8
    public const int HeaderBytes = 10;
    public const int RecordBytes = 20;
    public const int AnimationRecordBytes = 33;
    public const int SeatRecordBytes = 34;
    public const int DamageRecordBytes = 38;
    public const int VehicleSeatRecordBytes = 44;
    public const int NativePoseBytes = 86;
    public const int NativePoseRecordBytes = VehicleSeatRecordBytes + NativePoseBytes;
    public const int MaxBots = 2000;
    public const int MaxPacketBytes = HeaderBytes + MaxBots * NativePoseRecordBytes;
    public const int RedTeam = 1 << 29;
    public const int Dead = 1 << 30;
    public const int LiveRagdoll = unchecked((int)0x80000000);
    public const int Crouched = 1 << 27;
    public const int Aiming = 1 << 28;
    public const int Moving = 1 << 24;
    public const int Sprinting = 1 << 25;
    public const int Prone = 1 << 26;
    public const int Seated = 1 << 23;
    public const int Highlighted = 1 << 22;
    public const int EnclosedSeat = 1 << 21;
    public const int Reloading = 1 << 20;
    public const int Parachuting = 1 << 19;
    public const int Falling = 1 << 18;
    public const int ActorIdMask = Falling - 1;

    public static int GetRecordBytes(uint magic) =>
        (magic == NativePoseMagic || magic == LiveRagdollMagic) ? NativePoseRecordBytes : magic == VehicleSeatMagic ? VehicleSeatRecordBytes :
        magic == DamageMagic || magic == TacticalMagic ? DamageRecordBytes : magic == SeatMagic ? SeatRecordBytes :
        magic == AnimationMagic ? AnimationRecordBytes : magic == Magic ? RecordBytes : 0;

    public static bool TryRead(byte[] packet, out uint sequence, out int count)
    {
        sequence = 0;
        count = 0;
        if (packet.Length < HeaderBytes)
            return false;
        uint magic = BitConverter.ToUInt32(packet, 0);
        int recordBytes = GetRecordBytes(magic);
        if (recordBytes == 0)
            return false;

        sequence = BitConverter.ToUInt32(packet, 4);
        count = BitConverter.ToUInt16(packet, 8);
        if (count > MaxBots || packet.Length != HeaderBytes + count * recordBytes)
            return false;

        var ids = new HashSet<int>();
        for (int i = 0; i < count; i++)
        {
            int offset = HeaderBytes + i * recordBytes;
            int id = BitConverter.ToInt32(packet, offset);
            if ((id < 0 && (magic != LiveRagdollMagic || (id & Dead) != 0)) || !ids.Add(id & ActorIdMask))
                return false;
            for (int field = 4; field < RecordBytes; field += 4)
                if (!(Math.Abs(BitConverter.ToSingle(packet, offset + field)) <= 1000000f))
                    return false;
            if (recordBytes >= AnimationRecordBytes &&
                !(Math.Abs(BitConverter.ToSingle(packet, offset + 20)) <= 10f &&
                  Math.Abs(BitConverter.ToSingle(packet, offset + 24)) <= 10f))
                return false;
        }

        return true;
    }
}
