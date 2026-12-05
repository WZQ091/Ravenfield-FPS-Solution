using System;
using System.IO;
using UnityEngine;

namespace Ravenfield.BotDiagnostics
{
    internal enum CombatEvent : byte
    {
        Launch = 1, Motion, End, Explosion, WeaponClip, WeaponLoop, StopLoop, Muzzle, VehicleExplosion, Impact, Throwable, ActorTrigger, Supply, NativeDecal, TurretPose
    }

    internal struct CombatFrame
    {
        public const uint Magic = 0x31434652; // RFC1
        public const int HeaderBytes = 5;
        public const int RecordBytes = 41;
        public const int BatchSize = 24;
        public CombatEvent Kind;
        public int Id;
        public uint Asset;
        public Vector3 Position;
        public Vector3 Vector;
        public float A;
        public float B;

        public void Write(BinaryWriter writer)
        {
            writer.Write((byte)Kind);
            writer.Write(Id);
            writer.Write(Asset);
            WriteVector(writer, Position);
            WriteVector(writer, Vector);
            writer.Write(A);
            writer.Write(B);
        }

        public static CombatFrame Read(byte[] packet, int offset) => new CombatFrame
        {
            Kind = (CombatEvent)packet[offset],
            Id = BitConverter.ToInt32(packet, offset + 1),
            Asset = BitConverter.ToUInt32(packet, offset + 5),
            Position = ReadVector(packet, offset + 9),
            Vector = ReadVector(packet, offset + 21),
            A = BitConverter.ToSingle(packet, offset + 33),
            B = BitConverter.ToSingle(packet, offset + 37)
        };

        public bool Valid => Kind >= CombatEvent.Launch && Kind <= CombatEvent.TurretPose &&
            Position.sqrMagnitude <= 1e10f && Vector.sqrMagnitude <= 1e9f &&
            Mathf.Abs(A) <= 10000f && Mathf.Abs(B) <= 10000f;

        private static void WriteVector(BinaryWriter writer, Vector3 value)
        {
            writer.Write(value.x);
            writer.Write(value.y);
            writer.Write(value.z);
        }

        private static Vector3 ReadVector(byte[] packet, int offset) => new Vector3(
            BitConverter.ToSingle(packet, offset), BitConverter.ToSingle(packet, offset + 4),
            BitConverter.ToSingle(packet, offset + 8));
    }
}
