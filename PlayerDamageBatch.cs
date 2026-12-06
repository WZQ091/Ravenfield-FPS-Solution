using System;
using System.Collections.Generic;
using System.Net;

namespace Ravenfield.BotDiagnostics
{
    internal sealed partial class PlayerPositionLink
    {
        private const uint DamageBatchMagic = 0x31434650; // PFC1
        private const uint DamageReplyMagic = 0x31454650; // PFE1
        private const int BatchHeaderBytes = 12;
        private const int BatchMaxClaims = 24;
        private const int BatchMaxBytes = 1200;
        private const int PendingDamageLimit = 512;
        private readonly byte[] claimBatch = new byte[BatchHeaderBytes + BatchMaxClaims * DamageClaimBytes];
        private readonly byte[] replyBatch = new byte[BatchMaxBytes];
        private readonly List<uint> readyDamage = new List<uint>();
        private IPEndPoint replyRecipient;
        private int replyBytes;
        private int replyCount;

        private static bool IsDamageAction(uint magic) =>
            magic == DamageClaimMagic || magic == VehicleDamageClaimMagic || magic == SquadCommandMagic;

        private static bool IsClaimBatch(byte[] packet)
        {
            if (packet.Length < BatchHeaderBytes)
                return false;
            int count = BitConverter.ToInt32(packet, 4);
            return count > 0 && count <= BatchMaxClaims &&
                packet.Length == BatchHeaderBytes + count * DamageClaimBytes;
        }

        private void SendDamageBatches(float now)
        {
            for (int start = 0; start < readyDamage.Count; start += BatchMaxClaims)
            {
                int count = Math.Min(BatchMaxClaims, readyDamage.Count - start);
                WriteBatchHeader(claimBatch, DamageBatchMagic, count, clientLife);
                for (int i = 0; i < count; i++)
                {
                    PendingDamage pending = pendingDamage[readyDamage[start + i]];
                    Buffer.BlockCopy(pending.Packet, 0, claimBatch, BatchHeaderBytes + i * DamageClaimBytes, DamageClaimBytes);
                }
                udp.Send(claimBatch, BatchHeaderBytes + count * DamageClaimBytes, peer);
                for (int i = 0; i < count; i++)
                    pendingDamage[readyDamage[start + i]].RetryAt = now + 0.15f;
            }
        }

        private void ApplyClaimBatch(ActorManager manager, Actor source, byte[] packet, IPEndPoint sender)
        {
            uint life = BitConverter.ToUInt32(packet, 8);
            if (!clientOwnsDamage || life == 0 || life != hostLife || !sender.Equals(activeClientEndpoint))
                return;

            for (int offset = BatchHeaderBytes; offset < packet.Length; offset += DamageClaimBytes)
                if (!IsDamageAction(BitConverter.ToUInt32(packet, offset)) ||
                    BitConverter.ToUInt32(packet, offset + 8) != life)
                    return;

            replyRecipient = sender;
            replyBytes = BatchHeaderBytes;
            replyCount = 0;
            try
            {
                var claim = new byte[DamageClaimBytes];
                for (int offset = BatchHeaderBytes; offset < packet.Length; offset += DamageClaimBytes)
                {
                    Buffer.BlockCopy(packet, offset, claim, 0, DamageClaimBytes);
                    ApplyDamageClaim(manager, source, claim, sender);
                }
                FlushDamageReplies();
            }
            finally
            {
                replyRecipient = null;
            }
        }

        private void SendDamageReply(byte[] packet, int length, IPEndPoint sender)
        {
            if (replyRecipient == null || !replyRecipient.Equals(sender))
            {
                udp.Send(packet, length, sender);
                return;
            }
            if (replyBytes + 2 + length > replyBatch.Length)
                FlushDamageReplies();
            replyBatch[replyBytes++] = (byte)length;
            replyBatch[replyBytes++] = (byte)(length >> 8);
            Buffer.BlockCopy(packet, 0, replyBatch, replyBytes, length);
            replyBytes += length;
            replyCount++;
        }

        private void FlushDamageReplies()
        {
            if (replyCount == 0)
                return;
            WriteBatchHeader(replyBatch, DamageReplyMagic, replyCount, hostLife);
            udp.Send(replyBatch, replyBytes, replyRecipient);
            replyBytes = BatchHeaderBytes;
            replyCount = 0;
        }

        private void ReadDamageReplies(byte[] packet, float now)
        {
            if (packet.Length > BatchMaxBytes)
                return;
            int count = BitConverter.ToInt32(packet, 4);
            if (count <= 0 || count > BatchMaxClaims * 2)
                return;
            int offset = BatchHeaderBytes;
            for (int i = 0; i < count; i++)
            {
                if (offset + 2 > packet.Length)
                    return;
                int length = BitConverter.ToUInt16(packet, offset);
                offset += 2;
                if (length < DamageAckBytes || offset + length > packet.Length ||
                    BitConverter.ToUInt32(packet, offset + 8) != clientLife)
                    return;
                uint kind = BitConverter.ToUInt32(packet, offset);
                if (kind == DamageAckMagic && length == DamageAckBytes)
                    pendingDamage.Remove(BitConverter.ToUInt32(packet, offset + 4));
                else if ((kind == HitMagic || kind == VehicleHitMagic) && length >= HitBytes)
                {
                    var hit = new byte[length];
                    Buffer.BlockCopy(packet, offset, hit, 0, length);
                    ReadCombatResult(kind, hit, now);
                }
                offset += length;
            }
        }

        private static void WriteBatchHeader(byte[] packet, uint magic, int count, uint life)
        {
            Buffer.BlockCopy(BitConverter.GetBytes(magic), 0, packet, 0, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(count), 0, packet, 4, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(life), 0, packet, 8, 4);
        }
    }
}
