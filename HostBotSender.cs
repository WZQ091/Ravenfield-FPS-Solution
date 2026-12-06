using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace Ravenfield.BotDiagnostics
{
    internal sealed class HostBotSender : IDisposable
    {
        private readonly UdpClient udp;
        private readonly IPEndPoint destination;
        private readonly ManualLogSource log;
        private readonly Actor[] tracked;
        private readonly Dictionary<Animator, NativeBonePose> nativePoses = new Dictionary<Animator, NativeBonePose>();
        private static readonly byte[] EmptyNativePose = new byte[RealBotSnapshot.NativePoseBytes];
        private readonly MemoryStream snapshot = new MemoryStream(RealBotSnapshot.MaxPacketBytes);
        private readonly BinaryWriter writer;
        private ActorManager previousManager;
        private int previousCount = -1;
        private float nextSend;
        private float nextFlagSend;
        private readonly ScoreboardLink scoreboard = new ScoreboardLink();
        private const float SnapshotInterval = 0.1f;
        private uint flagSequence;
        private uint vehicleSequence;
        private readonly byte[] flagPacket = new byte[TacticalFlagLink.PacketBytes];
        private readonly byte[] vehiclePacket = new byte[VehicleVisualLink.PacketBytes];
        private readonly List<(byte[] Packet, float Until)> wreckNotices = new List<(byte[], float)>();
        private uint sequence;
        private readonly byte[] timedDatagram = new byte[2048];
        public HostCombatStream Combat { get; }

        public HostBotSender(string address, int port, ManualLogSource log)
        {
            if (!IPAddress.TryParse(address, out IPAddress ip) || ip.AddressFamily != AddressFamily.InterNetwork)
                throw new ArgumentException("TargetIPv4 must contain an IPv4 address.");
            if (port < 1 || port > 65535)
                throw new ArgumentOutOfRangeException(nameof(port));
            tracked = new Actor[RealBotSnapshot.MaxBots];
            writer = new BinaryWriter(snapshot);
            Combat = new HostCombatStream(Send);
            destination = new IPEndPoint(ip, port);
            udp = new UdpClient(AddressFamily.InterNetwork);
            udp.Client.Blocking = false;
            this.log = log;
            log.LogInfo($"Real Bot telemetry target: {destination}; automatically tracks the host roster, up to {tracked.Length} Bots.");
        }

        public void Update()
        {
            float now = Time.realtimeSinceStartup;
            if (now < nextSend)
                return;
            const float interval = SnapshotInterval;
            nextSend = Mathf.Max(now - interval * 0.25f, nextSend) + interval;

            var manager = ActorManager.instance;
            if (manager == null || manager.actors == null)
                return;

            if (!ReferenceEquals(previousManager, manager))
            {
                previousManager = manager;
                wreckNotices.Clear();
                Combat.Reset();
                nativePoses.Clear();
                previousCount = -1;
                Array.Clear(tracked, 0, tracked.Length);
            }

            SendSnapshot(manager);
            scoreboard.Send(manager, now, Send);
            if (now >= nextFlagSend)
            {
                nextFlagSend = now + 0.25f;
                SendFlags(manager);
                MatchScoreLink.Send(Send);
            }
            SendVehicles(manager);
            Combat.Flush(now);
            for (int i = wreckNotices.Count - 1; i >= 0; --i)
            {
                var wreck = wreckNotices[i];
                if (now > wreck.Until)
                    wreckNotices.RemoveAt(i);
                else
                    Send(wreck.Packet, wreck.Packet.Length);
            }
        }

        private void SendFlags(ActorManager manager)
        {
            if (manager.spawnPoints == null)
                return;
            Buffer.BlockCopy(BitConverter.GetBytes(TacticalFlagLink.Magic), 0, flagPacket, 0, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(flagSequence++), 0, flagPacket, 4, 4);
            int count = 0;
            foreach (SpawnPoint point in manager.spawnPoints)
            {
                if (point == null)
                    continue;
                int offset = TacticalFlagLink.HeaderBytes + count * TacticalFlagLink.RecordBytes;
                WriteVector(flagPacket, offset, point.transform.position);
                flagPacket[offset + 12] = (byte)(Mathf.Clamp(point.owner, -1, 1) + 1);
                if (point is CapturePoint capture)
                {
                    flagPacket[offset + 13] = (byte)(Mathf.Clamp(capture.pendingOwner, -1, 1) + 1);
                    flagPacket[offset + 14] = (byte)(Mathf.Clamp(capture.dominantTeam, -1, 1) + 1);
                    flagPacket[offset + 15] = (byte)(capture.isContested ? 1 : 0);
                    flagPacket[offset + 16] = (byte)Mathf.RoundToInt(Mathf.Clamp01(capture.control) * 255f);
                }
                else
                {
                    flagPacket[offset + 13] = flagPacket[offset + 12];
                    flagPacket[offset + 14] = flagPacket[offset + 15] = 0;
                    flagPacket[offset + 16] = point.owner >= 0 ? (byte)255 : (byte)0;
                }
                if (++count == TacticalFlagLink.BatchSize)
                {
                    SendFlagBatch(count);
                    count = 0;
                }
            }
            if (count > 0)
                SendFlagBatch(count);
        }

        private void SendFlagBatch(int count)
        {
            flagPacket[8] = (byte)count;
            Send(flagPacket, TacticalFlagLink.HeaderBytes + count * TacticalFlagLink.RecordBytes);
        }

        private void SendVehicles(ActorManager manager)
        {
            if (manager.vehicles == null)
                return;

            int count = 0;
            bool sentFullBatch = false;
            int offset = VehicleVisualLink.HeaderBytes;
            Buffer.BlockCopy(BitConverter.GetBytes(VehicleVisualLink.Magic), 0, vehiclePacket, 0, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(vehicleSequence++), 0, vehiclePacket, 5, 4);
            foreach (Vehicle vehicle in manager.vehicles)
            {
                if (vehicle == null)
                    continue;
                WriteVehicle(vehiclePacket, offset, vehicle, vehicle.dead);
                if (!vehicle.dead)
                    Combat.Turrets(vehicle);
                offset += VehicleVisualLink.RecordBytes;
                if (++count == VehicleVisualLink.BatchSize)
                {
                    vehiclePacket[4] = (byte)count;
                    Send(vehiclePacket, offset);
                    sentFullBatch = true;
                    count = 0;
                    offset = VehicleVisualLink.HeaderBytes;
                }
            }
            if (count != 0 || !sentFullBatch)
            {
                vehiclePacket[4] = (byte)count;
                Send(vehiclePacket, offset);
            }
        }

        public void RecordVehicleDestroyed(Vehicle vehicle)
        {
            if (vehicle == null)
                return;
            var packet = new byte[VehicleVisualLink.HeaderBytes + VehicleVisualLink.RecordBytes];
            Buffer.BlockCopy(BitConverter.GetBytes(VehicleVisualLink.Magic), 0, packet, 0, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(vehicleSequence++), 0, packet, 5, 4);
            packet[4] = 1;
            WriteVehicle(packet, VehicleVisualLink.HeaderBytes, vehicle, true);
            if (wreckNotices.Count >= 64)
                wreckNotices.RemoveAt(0);
            wreckNotices.Add((packet, Time.realtimeSinceStartup + 1f));
            Send(packet, packet.Length);
        }

        private static void WriteVehicle(byte[] packet, int offset, Vehicle vehicle, bool dead)
        {
            Buffer.BlockCopy(BitConverter.GetBytes(vehicle.GetInstanceID()), 0, packet, offset, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(VehicleVisualLink.ModelKey(vehicle)), 0, packet, offset + 4, 4);
            int team = vehicle.ownerTeam == 0 || vehicle.ownerTeam == 1 ? vehicle.ownerTeam : -1;
            packet[offset + 8] = (byte)((dead ? 1 : 0) | (vehicle.spawner != null ? 2 : 0) | ((team + 1) << 2) |
                (!dead && !vehicle.IsEmpty() ? 16 : 0) | (!dead && vehicle.burning ? 32 : 0) | (vehicle.isTurret ? 64 : 0));
            WriteVector(packet, offset + 9, vehicle.transform.position);
            Quaternion rotation = vehicle.transform.rotation;
            WriteVector(packet, offset + 21, new Vector3(rotation.x, rotation.y, rotation.z));
            Buffer.BlockCopy(BitConverter.GetBytes(rotation.w), 0, packet, offset + 33, 4);
            WriteVector(packet, offset + 37, vehicle.spawner != null ? vehicle.spawner.transform.position : vehicle.transform.position);
            float power = !dead && vehicle.engine != null ? Mathf.Clamp01(vehicle.engine.power) : 0f;
            Buffer.BlockCopy(BitConverter.GetBytes(power), 0, packet, offset + 49, 4);
            WriteVector(packet, offset + 53, dead && vehicle.rigidbody != null ? vehicle.rigidbody.velocity : Vector3.zero);
            WriteVector(packet, offset + 65, dead && vehicle.rigidbody != null ? vehicle.rigidbody.angularVelocity : Vector3.zero);
        }

        private void SendSnapshot(ActorManager manager)
        {
            int count = 0;
            foreach (Actor actor in manager.actors)
            {
                if (actor == null || (!actor.aiControlled && actor != manager.player) || actor.controller == null || BotDiagnosticsPlugin.IsLinkedRemoteActor(actor) ||
                    actor.actorIndex < 0 || actor.actorIndex > RealBotSnapshot.ActorIdMask)
                    continue;

                tracked[count++] = actor;
                if (count == tracked.Length)
                    break;
            }

            if (count == 0 && previousCount <= 0)
                return;
            if (count != previousCount)
                log.LogInfo($"Sending real Bot snapshots with {count} actor(s).");
            previousCount = count;

            snapshot.SetLength(0);
            writer.Write(RealBotSnapshot.LiveRagdollMagic);
            writer.Write(sequence++);
            writer.Write((ushort)count);
            for (int i = 0; i < count; i++)
            {
                Actor actor = tracked[i];
                long recordStart = snapshot.Position;
                Vector3 position = actor.dead ? Vector3.zero : actor.Position();
                Vector3 forward = actor.dead ? Vector3.forward : actor.controller.FacingDirection();
                Animator animator = actor.dead ? null : actor.animator;
                Seat seat = actor.dead ? null : actor.seat;
                Vehicle seatVehicle = seat != null ? seat.vehicle : null;
                if (seat != null)
                {
                    forward = seatVehicle != null && seatVehicle.isTurret ? actor.transform.forward : seat.transform.forward;
                    if (seatVehicle != null && seatVehicle.isTurret &&
                        VehicleVisualLink.TryGetNativeTurretPivots(seat.activeWeapon, out Transform bearing, out _))
                    {
                        Vector3 aim = Vector3.ProjectOnPlane(bearing.forward, Vector3.up);
                        if (aim.sqrMagnitude > 0.001f)
                            forward = aim;
                    }
                }
                int state = actor.actorIndex | (actor.team == 1 ? RealBotSnapshot.RedTeam : 0) |
                    (actor.dead ? RealBotSnapshot.Dead : 0) |
                    (actor.stance == Actor.Stance.Crouch ? RealBotSnapshot.Crouched : 0) |
                    (actor.stance == Actor.Stance.Prone ? RealBotSnapshot.Prone : 0) |
                    (animator != null && animator.GetBool(Actor.ANIM_PAR_MOVING) ? RealBotSnapshot.Moving : 0) |
                    (animator != null && animator.GetBool(Actor.ANIM_PAR_SPRINTING) ? RealBotSnapshot.Sprinting : 0) |
                    (seat != null ? RealBotSnapshot.Seated : 0) |
                    (seat != null && seat.enclosed && !seat.enclosedDamagedByDirectFire ? RealBotSnapshot.EnclosedSeat : 0) |
                    (!actor.dead && actor.activeWeapon?.GetActiveSubWeapon()?.reloading == true ? RealBotSnapshot.Reloading : 0) |
                    (!actor.dead && actor.parachuteDeployed ? RealBotSnapshot.Parachuting : 0) |
                    (animator != null && animator.GetBool(Actor.ANIM_PAR_FALLING) ? RealBotSnapshot.Falling : 0) |
                    (!actor.dead && actor.IsHighlighted() ? RealBotSnapshot.Highlighted : 0) |
                    (!actor.dead && actor.IsAiming() ? RealBotSnapshot.Aiming : 0);
                writer.Write(state);
                writer.Write(position.x);
                writer.Write(position.y);
                writer.Write(position.z);
                float yaw = Mathf.Atan2(forward.x, forward.z) * Mathf.Rad2Deg;
                writer.Write(yaw);
                writer.Write(animator == null ? 0f : Mathf.Clamp(animator.GetFloat(Actor.ANIM_PAR_MOVEMENT_X), -10f, 10f));
                writer.Write(animator == null ? 0f : Mathf.Clamp(animator.GetFloat(Actor.ANIM_PAR_MOVEMENT_Y), -10f, 10f));
                writer.Write(actor.dead || actor.activeWeapon == null || actor.activeWeapon is MountedWeapon
                    ? 0u : RemoteWeaponVisual.Key(actor.activeWeapon.weaponEntry));
                writer.Write((byte)(actor.dead ? (actor.CanSpawnAmmoReserve() ? 1 : 0) :
                    animator != null && animator.layerCount > 1
                        ? Mathf.RoundToInt(Mathf.Clamp01(animator.GetLayerWeight(1)) * 255f) : 0));
                writer.Write(seat != null ? (byte)seat.animation : (byte)0);
                writer.Write(actor.deathTimestamp);
                writer.Write(seatVehicle != null ? seatVehicle.GetInstanceID() : 0);
                writer.Write((short)(seatVehicle?.seats?.IndexOf(seat) ?? -1));
                if (animator == null)
                    writer.Write(EmptyNativePose);
                else
                {
                    if (!nativePoses.TryGetValue(animator, out NativeBonePose pose))
                        nativePoses.Add(animator, pose = new NativeBonePose(animator));
                    if (actor.ragdoll != null && actor.ragdoll.IsRenderingRagdollTransforms() &&
                        pose.TryWriteRagdoll(writer, actor.ragdoll, position, Quaternion.Euler(0f, yaw, 0f)))
                    {
                        long nextRecord = snapshot.Position;
                        snapshot.Position = recordStart;
                        writer.Write(state | RealBotSnapshot.LiveRagdoll);
                        snapshot.Position = nextRecord;
                    }
                    else
                        pose.Write(writer);
                }
            }
            Send(snapshot.GetBuffer(), (int)snapshot.Length);
        }

        private void Send(byte[] packet, int length)
        {
            try
            {
                BotSnapshotDatagrams.Send(packet, length, SendTimedDatagram);
            }
            catch (SocketException ex)
            {
                log.LogDebug($"Real Bot telemetry send failed: {ex.SocketErrorCode}");
            }
        }

        private static void WriteVector(byte[] packet, int offset, Vector3 value)
        {
            Buffer.BlockCopy(BitConverter.GetBytes(value.x), 0, packet, offset, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(value.y), 0, packet, offset + 4, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(value.z), 0, packet, offset + 8, 4);
        }

        private void SendTimedDatagram(byte[] packet, int length)
        {
            Buffer.BlockCopy(BitConverter.GetBytes(SnapshotTimeline.TimedDatagram), 0, timedDatagram, 0, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(Time.realtimeSinceStartup), 0, timedDatagram, 4, 4);
            Buffer.BlockCopy(packet, 0, timedDatagram, SnapshotTimeline.HeaderBytes, length);
            udp.Send(timedDatagram, length + SnapshotTimeline.HeaderBytes, destination);
        }

        public void Dispose()
        {
            udp.Dispose();
            writer.Dispose();
        }
    }
}


