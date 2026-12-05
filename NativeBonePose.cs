using System;
using System.IO;
using UnityEngine;

namespace Ravenfield.BotDiagnostics
{
    internal sealed class NativeBonePose
    {
        private static readonly HumanBodyBones[] Bones =
        {
            HumanBodyBones.Hips, HumanBodyBones.Spine, HumanBodyBones.Chest, HumanBodyBones.UpperChest,
            HumanBodyBones.Neck, HumanBodyBones.Head, HumanBodyBones.LeftShoulder, HumanBodyBones.RightShoulder,
            HumanBodyBones.LeftUpperArm, HumanBodyBones.RightUpperArm, HumanBodyBones.LeftLowerArm, HumanBodyBones.RightLowerArm,
            HumanBodyBones.LeftHand, HumanBodyBones.RightHand, HumanBodyBones.LeftUpperLeg, HumanBodyBones.RightUpperLeg,
            HumanBodyBones.LeftLowerLeg, HumanBodyBones.RightLowerLeg, HumanBodyBones.LeftFoot, HumanBodyBones.RightFoot
        };
        private readonly Transform[] joints = new Transform[Bones.Length];
        private readonly Sample[] samples = new Sample[16];
        private int cursor;
        private int count;

        public NativeBonePose(Animator animator)
        {
            if (animator != null && animator.avatar != null && animator.avatar.isValid && animator.isHuman)
                for (int i = 0; i < joints.Length; i++)
                    joints[i] = animator.GetBoneTransform(Bones[i]);
        }

        public void Write(BinaryWriter writer)
        {
            Vector3 hips = joints[0] == null ? Vector3.zero : joints[0].localPosition;
            writer.Write(QuantizeDistance(hips.x));
            writer.Write(QuantizeDistance(hips.y));
            writer.Write(QuantizeDistance(hips.z));
            foreach (Transform joint in joints)
                writer.Write(joint == null ? 0u : Pack(joint.localRotation));
        }

        public void Push(byte[] packet, int offset, float time)
        {
            samples[cursor] = new Sample { Packet = packet, Offset = offset, Time = time };
            cursor = (cursor + 1) % samples.Length;
            count = Mathf.Min(count + 1, samples.Length);
        }

        public void Apply(float time)
        {
            if (count == 0)
                return;
            Sample before = samples[(cursor + samples.Length - count) % samples.Length];
            Sample after = before;
            for (int i = 1; i < count && after.Time < time; i++)
            {
                before = after;
                after = samples[(cursor + samples.Length - count + i) % samples.Length];
            }
            float blend = after.Time > before.Time ? Mathf.InverseLerp(before.Time, after.Time, time) : 0f;
            if (joints[0] != null && BitConverter.ToUInt32(before.Packet, before.Offset + 6) != 0 &&
                BitConverter.ToUInt32(after.Packet, after.Offset + 6) != 0)
                joints[0].localPosition = Vector3.Lerp(ReadHips(before), ReadHips(after), blend);
            for (int i = 0; i < joints.Length; i++)
            {
                Transform joint = joints[i];
                if (joint == null)
                    continue;
                uint left = BitConverter.ToUInt32(before.Packet, before.Offset + 6 + 4 * i);
                uint right = BitConverter.ToUInt32(after.Packet, after.Offset + 6 + 4 * i);
                if (left != 0 && right != 0)
                    joint.localRotation = Quaternion.Slerp(Unpack(left), Unpack(right), blend);
            }
        }

        private static short QuantizeDistance(float value) => (short)Mathf.Clamp(Mathf.RoundToInt(value * 4096f), short.MinValue, short.MaxValue);

        private static Vector3 ReadHips(Sample sample) => new Vector3(BitConverter.ToInt16(sample.Packet, sample.Offset),
            BitConverter.ToInt16(sample.Packet, sample.Offset + 2), BitConverter.ToInt16(sample.Packet, sample.Offset + 4)) / 4096f;

        private static uint Pack(Quaternion rotation)
        {
            int largest = 0;
            for (int i = 1; i < 4; i++)
                if (Mathf.Abs(rotation[i]) > Mathf.Abs(rotation[largest]))
                    largest = i;
            float sign = rotation[largest] < 0f ? -1f : 1f;
            uint packed = (uint)largest << 30;
            int shift = 0;
            for (int i = 0; i < 4; i++)
            {
                if (i == largest)
                    continue;
                uint component = (uint)Mathf.Clamp(Mathf.RoundToInt((rotation[i] * sign * 1.41421356f + 1f) * 511.5f), 0, 1023);
                packed |= component << shift;
                shift += 10;
            }
            return packed;
        }

        private static Quaternion Unpack(uint packed)
        {
            int largest = (int)(packed >> 30);
            var rotation = new Quaternion();
            float sum = 0f;
            for (int i = 0; i < 4; i++)
            {
                if (i == largest)
                    continue;
                float value = (((packed & 1023u) / 511.5f) - 1f) * 0.70710678f;
                packed >>= 10;
                rotation[i] = value;
                sum += value * value;
            }
            rotation[largest] = Mathf.Sqrt(Mathf.Max(0f, 1f - sum));
            return rotation;
        }

        private struct Sample
        {
            public byte[] Packet;
            public int Offset;
            public float Time;
        }
    }
}
