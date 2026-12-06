using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace Ravenfield.BotDiagnostics
{
    internal sealed partial class PlayerPositionLink
    {
        private const uint SquadCommandMagic = 0x31514650; // PFQ1
        private Squad linkedSquad;
        private uint? lastSquadOrder;

        internal enum SquadCommand { Recruit, Regroup, Move, EnterVehicle, ExitVehicle }

        internal void SendSquadVehicleOrder(SquadCommand command, Vehicle vehicle)
        {
            int id = vehicleVisuals?.SquadVehicleId(vehicle) ?? 0;
            if (id != 0)
                SendSquadCommand(command, Vector3.zero, Vector3.zero, id);
        }

        internal bool IsLinkedSquadMember(Actor actor) =>
            actor != null && actor != remoteHostActor && linkedSquad != null &&
            linkedSquad.members.Contains(actor.controller);

        internal bool SendSquadCommand(SquadCommand command, Vector3 point, Vector3 direction, int vehicleId = 0)
        {
            if (!isClient || clientLife == 0 || clientActor == null || pendingDamage.Count >= PendingDamageLimit)
                return false;
            uint sequence = nextDamageSequence++;
            var packet = new byte[DamageClaimBytes];
            using (var message = new BinaryWriter(new MemoryStream(packet)))
            {
                message.Write(SquadCommandMagic);
                message.Write(sequence);
                message.Write(clientLife);
                message.Write((int)command);
                message.Write(point.x);
                message.Write(point.y);
                message.Write(point.z);
                message.Write(direction.x);
                message.Write(direction.y);
                message.Write(direction.z);
                message.Write(vehicleId);
            }
            pendingDamage.Add(sequence, new PendingDamage { Packet = packet, ExpiresAt = Time.realtimeSinceStartup + 3f });
            return true;
        }

        private void ApplySquadCommand(Actor player, byte[] packet, uint sequence)
        {
            if (player.dead || player != remoteHostActor || !(player.controller is AiActorController leader))
                return;
            var command = (SquadCommand)BitConverter.ToInt32(packet, 12);
            var point = new Vector3(BitConverter.ToSingle(packet, 16), BitConverter.ToSingle(packet, 20),
                BitConverter.ToSingle(packet, 24));
            if (command == SquadCommand.Recruit)
            {
                var direction = new Vector3(BitConverter.ToSingle(packet, 28), BitConverter.ToSingle(packet, 32),
                    BitConverter.ToSingle(packet, 36));
                RecruitSquadMember(player, leader, point, direction);
                return;
            }

            if (linkedSquad == null || linkedSquad.Leader() != leader ||
                (lastSquadOrder.HasValue && unchecked((int)(sequence - lastSquadOrder.Value)) <= 0))
                return;
            if (command == SquadCommand.Regroup)
                linkedSquad.Regroup();
            else if (command == SquadCommand.Move && point.sqrMagnitude <= 100000000f)
            {
                linkedSquad.Ungroup();
                linkedSquad.PlayerOrderMoveTo(point);
            }
            else if (command == SquadCommand.EnterVehicle || command == SquadCommand.ExitVehicle)
            {
                int id = BitConverter.ToInt32(packet, 40);
                Vehicle vehicle = activeManager?.vehicles?.Find(candidate => candidate != null &&
                    candidate.GetInstanceID() == id && !candidate.dead);
                if (vehicle == null || (vehicle.transform.position - player.Position()).sqrMagnitude > 40000f)
                    return;
                if (command == SquadCommand.ExitVehicle)
                    linkedSquad.PlayerOrderExitVehicle(vehicle);
                else if (linkedSquad.PlayerOrderEnterVehicle(vehicle))
                    linkedSquad.PlayerSquadTakeOverSquadVehicle(vehicle);
            }
            else
                return;
            lastSquadOrder = sequence;
        }

        private void RecruitSquadMember(Actor player, AiActorController leader, Vector3 point, Vector3 direction)
        {
            if (!((point - player.CenterPosition()).sqrMagnitude <= 100f &&
                direction.sqrMagnitude >= 0.95f && direction.sqrMagnitude <= 1.05f))
                return;

            // Match the original CallToSquad ray against the actors on this machine.
            AiActorController recruit = null;
            float nearest = 60f;
            foreach (Actor actor in ActorManager.AliveActorsOnTeam(player.team))
            {
                if (actor == null || actor == player || !(actor.controller is AiActorController ai) ||
                    !ai.modifier.canJoinPlayerSquad || (linkedSquad != null && linkedSquad.members.Contains(ai)))
                    continue;
                Vector3 center = actor.CenterPosition();
                float distance = SMath.LineVsPointClosestT(point, direction, center);
                if (distance > 0.5f && distance < nearest &&
                    (point + direction * distance - center).sqrMagnitude < 4f && !Physics.Linecast(point, center, 1))
                {
                    nearest = distance;
                    recruit = ai;
                }
            }
            if (recruit == null)
                return;
            if (linkedSquad == null || linkedSquad.Leader() != leader)
            {
                leader.GetSquad()?.DropMember(leader);
                linkedSquad = new Squad(new List<ActorController> { leader }, null, null, null, 0f)
                {
                    autoAssignNewOrders = false,
                    allowRequestNewOrders = false
                };
                linkedSquad.Regroup();
            }
            recruit.ChangeToSquad(linkedSquad);
            log.LogInfo($"PC1 recruited Bot into native squad | bot={recruit.actor.actorIndex}");
        }
    }
}
