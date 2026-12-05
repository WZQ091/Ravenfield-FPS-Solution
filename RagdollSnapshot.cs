using System;
using UnityEngine;

namespace Ravenfield.BotDiagnostics
{
    internal static class RagdollSnapshot
    {
        public const uint Magic = 0x31444752;
        public const int HeaderBytes = 12;
        public const int BoneBytes = 28;
        public static readonly HumanBodyBones[] Bones =
        {
            HumanBodyBones.Hips, HumanBodyBones.Spine, HumanBodyBones.Chest, HumanBodyBones.UpperChest,
            HumanBodyBones.Neck, HumanBodyBones.Head,
            HumanBodyBones.LeftShoulder, HumanBodyBones.LeftUpperArm, HumanBodyBones.LeftLowerArm, HumanBodyBones.LeftHand,
            HumanBodyBones.RightShoulder, HumanBodyBones.RightUpperArm, HumanBodyBones.RightLowerArm, HumanBodyBones.RightHand,
            HumanBodyBones.LeftUpperLeg, HumanBodyBones.LeftLowerLeg, HumanBodyBones.LeftFoot,
            HumanBodyBones.RightUpperLeg, HumanBodyBones.RightLowerLeg, HumanBodyBones.RightFoot
        };
        public static int PacketBytes => HeaderBytes + Bones.Length * BoneBytes;

        public static void WriteFloat(byte[] buffer, int offset, float value) =>
            Buffer.BlockCopy(BitConverter.GetBytes(value), 0, buffer, offset, 4);

        public static bool ReadBone(byte[] packet, int index, out Vector3 position, out Quaternion rotation)
        {
            int offset = HeaderBytes + index * BoneBytes;
            position = new Vector3(BitConverter.ToSingle(packet, offset), BitConverter.ToSingle(packet, offset + 4),
                BitConverter.ToSingle(packet, offset + 8));
            rotation = new Quaternion(BitConverter.ToSingle(packet, offset + 12), BitConverter.ToSingle(packet, offset + 16),
                BitConverter.ToSingle(packet, offset + 20), BitConverter.ToSingle(packet, offset + 24));
            float norm = Quaternion.Dot(rotation, rotation);
            return position.sqrMagnitude <= 1e10f && norm >= 0.95f && norm <= 1.05f;
        }
    }
}
