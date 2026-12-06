using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using BepInEx.Logging;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Ravenfield.BotDiagnostics
{
    internal sealed class RemoteBotReceiver : IDisposable
    {
        private readonly MatchScoreLink scores = new MatchScoreLink();
        internal readonly ScoreboardLink Scoreboard = new ScoreboardLink();
        private const int HeaderBytes = 14;
        private const int RecordBytes = 20;
        private const uint Magic = 0x31534652; // RFS1
        private readonly UdpClient udp;
        private readonly ManualLogSource log;
        private readonly Dictionary<int, Proxy> proxies = new Dictionary<int, Proxy>();
        private readonly HashSet<int> snapshotIds = new HashSet<int>();
        private readonly List<int> removedIds = new List<int>();
        private readonly BotSnapshotDatagrams datagrams = new BotSnapshotDatagrams();
        private readonly SnapshotTimeline timeline = new SnapshotTimeline();
        private readonly Queue<(byte[] Packet, float Time)> combatFrames = new Queue<(byte[], float)>();
        private IPEndPoint sender;
        private GameObject root;
        private Material markerMaterial;
        private Material blueUniform;
        private Material redUniform;
        private Material equipment;
        private readonly Queue<GameObject> corpses = new Queue<GameObject>();
        private uint lastSequence;
        private float lastPacketTime;
        private int rosterSize;
        private bool worldCoordinates;
        private bool receivedBotSequence;
        private bool reportedNativeModel;
        private bool reportedFallbackModel;
        private readonly RemoteCombatVisual combat;
        private readonly VehicleVisualLink vehicles = new VehicleVisualLink();
        private readonly TacticalFlagLink flags = new TacticalFlagLink();
        private float nextMapUpdate;

        public bool HasRemoteFlags => flags.Active;
        public bool HasRemoteVehicles => vehicles.HasSnapshot;
        internal VehicleVisualLink RemoteVehicles => vehicles;

        public int Count => proxies.Count;

        public RemoteBotReceiver(int port, ManualLogSource log)
        {
            this.log = log;
            combat = new RemoteCombatVisual(log);
            udp = new UdpClient(new IPEndPoint(IPAddress.Any, port));
            udp.Client.ReceiveBufferSize = 1024 * 1024;
            log.LogInfo($"Listening for Bot states on UDP port {port}.");
        }

        public void Update(bool battleActive)
        {
            float now = Time.realtimeSinceStartup;
            if (sender != null && (now - lastPacketTime > 2f || root == null))
                Clear();

            try
            {
                for (int budget = 160; budget > 0 && udp.Available > 0; budget--)
                {
                    IPEndPoint remote = null;
                    byte[] packet = udp.Receive(ref remote);
                    if (battleActive)
                        ApplyDatagram(packet, remote, now);
                }
            }
            catch (SocketException ex)
            {
                log.LogDebug($"Bot UDP receive error: {ex.SocketErrorCode}");
            }

            float blend = 1f - Mathf.Exp(-20f * Time.unscaledDeltaTime);
            float renderTime = timeline.RenderTime(now);
            if (root != null)
            {
                while (combatFrames.Count != 0 && combatFrames.Peek().Time <= renderTime)
                    combat.Receive(combatFrames.Dequeue().Packet, root.transform, now, vehicles, ApplyActorTrigger);
                combat.Update(root.transform, now, vehicles);
            }
            bool updateMap = now >= nextMapUpdate;
            if (updateMap)
                nextMapUpdate = now + 0.1f;
            vehicles.Update(now, renderTime, blend, updateMap);
            Scoreboard.RefreshSquad();
            foreach (var entry in proxies)
            {
                Proxy proxy = entry.Value;
                if (proxy.VehicleId != 0 && vehicles.TryGetSeatPose(proxy.VehicleId, proxy.SeatIndex,
                    out Vector3 seatPosition, out Quaternion seatRotation))
                    proxy.Transform.SetPositionAndRotation(seatPosition,
                        vehicles.IsFixedTurret(proxy.VehicleId) ? proxy.Rotation : seatRotation);
                else if (proxy.Pose != null)
                    proxy.Pose.Apply(proxy.Transform, renderTime);
                else
                {
                    proxy.Transform.localPosition = Vector3.Lerp(proxy.Transform.localPosition, proxy.Position, blend);
                    proxy.Transform.localRotation = Quaternion.Slerp(proxy.Transform.localRotation, proxy.Rotation, blend);
                }
                if (updateMap && proxy.MapBlip != null && MinimapUi.instance != null)
                {
                    int team = (proxy.State & RealBotSnapshot.RedTeam) != 0 ? 1 : 0;
                    bool visible = (proxy.State & RealBotSnapshot.Seated) == 0 &&
                        (team == GameManager.PlayerTeam() || (proxy.State & RealBotSnapshot.Highlighted) != 0 || GameManager.IsSpectating());
                    proxy.MapBlip.Update(proxy.Transform.position, proxy.Transform.eulerAngles.y, team,
                        MinimapUi.instance.infantryBlipTexture, visible);
                }
                proxy.Soldier?.Animate(renderTime, proxy.State, proxy.HostMovement, proxy.AimLayer, proxy.SeatPose);
                if ((proxy.State & RealBotSnapshot.EnclosedSeat) == 0 &&
                    (proxy.State & (RealBotSnapshot.Seated | RealBotSnapshot.Prone | RealBotSnapshot.LiveRagdoll)) != 0)
                    proxy.Soldier?.AlignOccupantHitbox(proxy.DamageTarget);
                Scoreboard.UpdateSquadPose(entry.Key, proxy.Transform.position, proxy.Transform.rotation);
            }
        }

        private void ApplyDatagram(byte[] packet, IPEndPoint remote, float arrival)
        {
            if (sender != null && !sender.Equals(remote))
                return;
            if (packet.Length > SnapshotTimeline.HeaderBytes &&
                BitConverter.ToUInt32(packet, 0) == SnapshotTimeline.TimedDatagram)
            {
                float time = timeline.MapHostTime(BitConverter.ToSingle(packet, 4), arrival);
                var payload = new byte[packet.Length - SnapshotTimeline.HeaderBytes];
                Buffer.BlockCopy(packet, SnapshotTimeline.HeaderBytes, payload, 0, payload.Length);
                ApplyPacket(payload, remote, time);
                return;
            }
            ApplyPacket(packet, remote, arrival);
        }

        private void ApplyPacket(byte[] packet, IPEndPoint remote, float now)
        {
            if (sender != null && !sender.Equals(remote))
                return;
            if (packet.Length >= 5 && BitConverter.ToUInt32(packet, 0) == ScoreboardLink.Magic)
            {
                if (worldCoordinates && sender != null)
                    Scoreboard.Receive(packet);
                return;
            }
            if ((packet.Length == MatchScoreLink.Bytes && BitConverter.ToUInt32(packet, 0) == MatchScoreLink.Magic) ||
                (packet.Length >= 11 && packet.Length <= AdvancedMatchScore.MaxBytes &&
                 BitConverter.ToUInt32(packet, 0) == AdvancedMatchScore.Magic))
            {
                if (worldCoordinates && sender != null)
                    scores.Receive(packet);
                return;
            }
            if (packet.Length >= TacticalFlagLink.HeaderBytes && BitConverter.ToUInt32(packet, 0) == TacticalFlagLink.Magic)
            {
                if ((sender == null || worldCoordinates) && flags.Receive(packet, now))
                {
                    if (root == null)
                        root = new GameObject("Remote battle proxies");
                    sender = remote;
                    worldCoordinates = true;
                    lastPacketTime = now;
                }
                return;
            }

            if (packet.Length >= VehicleVisualLink.HeaderBytes && BitConverter.ToUInt32(packet, 0) == VehicleVisualLink.Magic)
            {
                int vehicleCount = packet[4];
                if (vehicleCount > VehicleVisualLink.BatchSize ||
                    packet.Length != VehicleVisualLink.HeaderBytes + vehicleCount * VehicleVisualLink.RecordBytes ||
                    (sender != null && !worldCoordinates))
                    return;
                if (root == null)
                {
                    root = new GameObject("Remote battle proxies");
                    sender = remote;
                    worldCoordinates = true;
                }
                lastPacketTime = now;
                vehicles.Receive(packet, root.transform, now);
                return;
            }

            if (packet.Length >= CombatFrame.HeaderBytes && BitConverter.ToUInt32(packet, 0) == CombatFrame.Magic)
            {
                if (worldCoordinates && sender != null && root != null && combatFrames.Count < 256)
                    combatFrames.Enqueue((packet, now));
                return;
            }

            packet = datagrams.Accept(packet, remote);
            if (packet == null)
                return;

            if (packet.Length < HeaderBytes || BitConverter.ToUInt32(packet, 0) != Magic)
            {
                if (sender != null && !worldCoordinates)
                    return;
                if (RealBotSnapshot.TryRead(packet, out uint snapshotSequence, out int snapshotCount))
                    ApplyRealSnapshot(packet, remote, now, snapshotSequence, snapshotCount);
                else if (RealBotSample.TryParse(packet, out RealBotSample sample))
                    ApplyRealSample(sample, remote, now);
                return;
            }

            if (worldCoordinates)
                return;

            uint sequence = BitConverter.ToUInt32(packet, 4);
            int total = BitConverter.ToUInt16(packet, 8);
            int start = BitConverter.ToUInt16(packet, 10);
            int count = BitConverter.ToUInt16(packet, 12);
            if (total < 1 || total > 1000 || count < 1 || count > 64 || start + count > total ||
                packet.Length != HeaderBytes + count * RecordBytes ||
                (sender != null && (total != rosterSize || unchecked((int)(sequence - lastSequence)) < 0)))
                return;

            if (root == null)
            {
                Camera camera = Camera.main;
                if (camera == null)
                    return;

                root = new GameObject("Remote Bot Test Proxies");
                PlaceProxies(camera);
                sender = remote;
                rosterSize = total;
                log.LogInfo($"Receiving {total} simulated Bot(s) from {remote}.");
            }

            lastPacketTime = now;
            lastSequence = sequence;
            for (int i = 0; i < count; i++)
            {
                int offset = HeaderBytes + i * RecordBytes;
                int id = BitConverter.ToInt32(packet, offset);
                if (id != start + i)
                    continue;

                var position = new Vector3(BitConverter.ToSingle(packet, offset + 4),
                    BitConverter.ToSingle(packet, offset + 8), BitConverter.ToSingle(packet, offset + 12));
                float yaw = BitConverter.ToSingle(packet, offset + 16);
                if (!(position.sqrMagnitude <= 10000f && Math.Abs(yaw) <= 360f))
                    continue;

                SetProxy(id, position, yaw);
            }
        }

        private void ApplyRealSample(RealBotSample sample, IPEndPoint remote, float now)
        {
            if (receivedBotSequence && unchecked((int)(sample.Sequence - lastSequence)) <= 0)
                return;

            var position = new Vector3(sample.X, sample.Y, sample.Z);
            if (root == null)
            {
                root = new GameObject("Real Bot Replay Proxies");
                sender = remote;
                worldCoordinates = true;
                log.LogInfo($"Receiving real Bot states from {remote}, actor={sample.ActorId}, first world position={position}.");
            }

            // A single-actor telemetry stream may select a replacement when the tracked Bot dies.
            if (proxies.Count > 0 && !proxies.ContainsKey(sample.ActorId))
            {
                foreach (Proxy proxy in proxies.Values)
                {
                    proxy.MapBlip?.Clear();
                    Object.Destroy(proxy.Transform.gameObject);
                }
                proxies.Clear();
            }
            lastPacketTime = now;
            lastSequence = sample.Sequence;
            receivedBotSequence = true;
            SetProxy(sample.ActorId, position, sample.Yaw);
        }

        private void ApplyRealSnapshot(byte[] packet, IPEndPoint remote, float now, uint sequence, int count)
        {
            if (receivedBotSequence && unchecked((int)(sequence - lastSequence)) <= 0)
                return;

            if (root == null)
            {
                if (count == 0)
                    return;
                root = new GameObject("Real Bot Snapshot Proxies");
                sender = remote;
                worldCoordinates = true;
                log.LogInfo($"Receiving real Bot snapshots from {remote}, first snapshot has {count} actor(s).");
            }

            lastPacketTime = now;
            lastSequence = sequence;
            receivedBotSequence = true;
            timeline.Observe(now);
            snapshotIds.Clear();
            int recordBytes = RealBotSnapshot.GetRecordBytes(BitConverter.ToUInt32(packet, 0));
            bool hasAnimation = recordBytes >= RealBotSnapshot.AnimationRecordBytes;
            uint format = BitConverter.ToUInt32(packet, 0);
            bool hasNativePose = format == RealBotSnapshot.NativePoseMagic || format == RealBotSnapshot.LiveRagdollMagic;
            bool hasTacticalState = hasNativePose || format == RealBotSnapshot.TacticalMagic || format == RealBotSnapshot.VehicleSeatMagic;
            for (int i = 0; i < count; i++)
            {
                int offset = RealBotSnapshot.HeaderBytes + i * recordBytes;
                int state = BitConverter.ToInt32(packet, offset);
                int id = state & RealBotSnapshot.ActorIdMask;
                bool liveRagdoll = (state & RealBotSnapshot.LiveRagdoll) != 0;
                if (liveRagdoll)
                    state &= ~(RealBotSnapshot.Seated | RealBotSnapshot.EnclosedSeat);
                var position = new Vector3(BitConverter.ToSingle(packet, offset + 4),
                    BitConverter.ToSingle(packet, offset + 8), BitConverter.ToSingle(packet, offset + 12));
                if ((state & RealBotSnapshot.Dead) != 0)
                {
                    Scoreboard.RemoveSquadMember(id);
                    if (proxies.TryGetValue(id, out Proxy deadProxy) && deadProxy.Soldier != null)
                    {
                        if (deadProxy.DamageTarget != null)
                            deadProxy.DamageTarget.gameObject.SetActive(false);
                        deadProxy.MapBlip?.Clear();
                        proxies.Remove(id);
                        while (corpses.Count >= 16)
                            Object.Destroy(corpses.Dequeue());
                        deadProxy.Soldier.BeginLocalRagdoll(hasAnimation && packet[offset + 32] == 1);
                        corpses.Enqueue(deadProxy.Transform.gameObject);
                        Object.Destroy(deadProxy.Transform.gameObject, 8f);
                    }
                    continue;
                }
                snapshotIds.Add(id);
                SetProxy(id, position, BitConverter.ToSingle(packet, offset + 16),
                    (state & RealBotSnapshot.RedTeam) != 0 ? 1 : 0);
                Proxy proxy = proxies[id];
                proxy.State = state;
                int vehicleId = !liveRagdoll && recordBytes >= RealBotSnapshot.VehicleSeatRecordBytes ? BitConverter.ToInt32(packet, offset + 38) : 0;
                if (proxy.Pose == null || proxy.VehicleId != vehicleId)
                    proxy.Pose = new BufferedPose();
                proxy.VehicleId = vehicleId;
                proxy.Pose.Set(now, position, Quaternion.Euler(0f, BitConverter.ToSingle(packet, offset + 16), 0f), 20f);
                proxy.SeatIndex = recordBytes >= RealBotSnapshot.VehicleSeatRecordBytes ? BitConverter.ToInt16(packet, offset + 42) : -1;
                if (hasNativePose && BitConverter.ToUInt32(packet, offset + RealBotSnapshot.VehicleSeatRecordBytes + 6) != 0)
                    proxy.Soldier?.ReceiveNativePose(packet, offset + RealBotSnapshot.VehicleSeatRecordBytes, now, liveRagdoll);
                if (hasTacticalState && proxy.MapBlip == null)
                    proxy.MapBlip = new TacticalMapBlip();
                if (hasAnimation)
                {
                    proxy.HostMovement = new Vector2(BitConverter.ToSingle(packet, offset + 20),
                        BitConverter.ToSingle(packet, offset + 24));
                    proxy.AimLayer = packet[offset + 32] / 255f;
                    proxy.SeatPose = recordBytes >= RealBotSnapshot.SeatRecordBytes ? packet[offset + 33] : 0;
                    proxy.Soldier?.SetWeapon(BitConverter.ToUInt32(packet, offset + 28));
                }
                if (recordBytes >= RealBotSnapshot.DamageRecordBytes)
                {
                    float timestamp = BitConverter.ToSingle(packet, offset + 34);
                    if (proxy.DamageTarget == null)
                        proxy.DamageTarget = RemoteBotDamageTarget.Create(proxy.Transform, id,
                            (state & RealBotSnapshot.RedTeam) != 0 ? 1 : 0);
                    proxy.DamageTarget.UpdateState(timestamp, state);
                }
            }

            removedIds.Clear();
            foreach (int id in proxies.Keys)
                if (!snapshotIds.Contains(id))
                    removedIds.Add(id);
            foreach (int id in removedIds)
            {
                Scoreboard.RemoveSquadMember(id);
                proxies[id].MapBlip?.Clear();
                Object.Destroy(proxies[id].Transform.gameObject);
                proxies.Remove(id);
            }
        }

        private void SetProxy(int id, Vector3 position, float yaw, int team = -1)
        {
            var rotation = Quaternion.Euler(0, yaw, 0);
            if (!proxies.TryGetValue(id, out Proxy proxy))
            {
                if (team >= 0)
                {
                    if (blueUniform == null)
                    {
                        Shader shader = Shader.Find("Standard") ?? Shader.Find("Unlit/Color");
                        blueUniform = new Material(shader) { color = new Color(0.19f, 0.39f, 0.77f) };
                        redUniform = new Material(shader) { color = new Color(0.76f, 0.21f, 0.15f) };
                        equipment = new Material(shader) { color = new Color(0.19f, 0.21f, 0.20f) };
                    }
                    var soldier = new RemoteSoldier(root.transform, team, team == 1 ? redUniform : blueUniform, equipment);
                    if (soldier.UsesNativeModel && !reportedNativeModel)
                    {
                        reportedNativeModel = true;
                        log.LogInfo("Remote soldier using Ravenfield's built-in skinned model.");
                    }
                    else if (!soldier.UsesNativeModel && !reportedFallbackModel)
                    {
                        reportedFallbackModel = true;
                        log.LogWarning("Remote soldier rig not available; using the simplified fallback model.");
                    }
                    soldier.Transform.localPosition = position;
                    soldier.Transform.localRotation = rotation;
                    proxies.Add(id, new Proxy
                    {
                        Transform = soldier.Transform, Soldier = soldier, Position = position, Rotation = rotation
                    });
                    return;
                }
                var capsule = GameObject.CreatePrimitive(PrimitiveType.Capsule);
                Object.Destroy(capsule.GetComponent("Collider"));
                if (markerMaterial == null)
                {
                    Shader shader = Shader.Find("Unlit/Color");
                    if (shader != null)
                        markerMaterial = new Material(shader) { color = new Color(1f, 0.15f, 0.7f) };
                }
                if (markerMaterial != null)
                    capsule.GetComponent<Renderer>().sharedMaterial = markerMaterial;
                capsule.transform.SetParent(root.transform, false);
                capsule.transform.localPosition = position;
                capsule.transform.localRotation = rotation;
                proxy = new Proxy { Transform = capsule.transform };
                proxies.Add(id, proxy);
            }

            proxy.Position = position;
            proxy.Rotation = rotation;
        }

        private void PlaceProxies(Camera camera)
        {
            Vector3 forward = Vector3.ProjectOnPlane(camera.transform.forward, Vector3.up).normalized;
            root.transform.position = camera.transform.position + forward * 9f - Vector3.up * 0.6f;
        }

        private void ApplyActorTrigger(int id, int trigger)
        {
            if (proxies.TryGetValue(id, out Proxy proxy))
                proxy.Soldier?.ApplyActorTrigger(trigger);
        }

        internal void ApplyExplosion(ExplosionInfo explosion)
        {
            if (explosion.sourceActor == null || explosion.sourceActor != ActorManager.instance?.player)
                return;

            vehicles.ApplyExplosion(explosion);
            foreach (GameObject corpse in corpses)
            {
                var identity = corpse != null ? corpse.GetComponentInChildren<RemoteCorpseIdentity>(true) : null;
                if (identity != null)
                    identity.ApplyExplosion(explosion);
            }
            foreach (Proxy proxy in proxies.Values)
            {
                RemoteBotDamageTarget target = proxy.DamageTarget;
                if (target == null || !target.isActiveAndEnabled)
                    continue;

                Vector3 point = target.DamageCenter;
                float radius = explosion.configuration.damageRange;
                if ((point - explosion.point).sqrMagnitude > radius * radius)
                    continue;
                target.Damage(ActorManager.EvaluateExplosionDamage(explosion, point, false));
            }
        }

        internal void ResolveExposedPassengerHit(Ray ray, ref RaycastHit hit)
        {
            if (hit.collider == null || !(hit.collider.GetComponentInParent<RemoteVehicleDamageTarget>() is RemoteVehicleDamageTarget hull) ||
                !hull.TryResolveHullHit(ray, ref hit))
                return;

            // A coarse hull collider may overlap the exposed rider. Require a hit on
            // that vehicle's occupant capsule close to the original hull contact.
            float distance = hit.distance + 0.85f;
            foreach (Proxy proxy in proxies.Values)
            {
                if (proxy.VehicleId != hull.VehicleId || proxy.DamageTarget == null ||
                    (proxy.State & (RealBotSnapshot.Seated | RealBotSnapshot.EnclosedSeat)) != RealBotSnapshot.Seated ||
                    !proxy.DamageTarget.Raycast(ray, distance, out RaycastHit passengerHit))
                    continue;
                hit = passengerHit;
                distance = passengerHit.distance;
            }
        }

        private void Clear()
        {
            if (root != null)
                Object.Destroy(root);
            root = null;
            sender = null;
            datagrams.Reset();
            timeline.Clear();
            combatFrames.Clear();
            worldCoordinates = false;
            receivedBotSequence = false;
            foreach (Proxy proxy in proxies.Values)
                proxy.MapBlip?.Clear();
            proxies.Clear();
            corpses.Clear();
            combat.Clear();
            vehicles.Clear();
            flags.Clear();
            scores.Clear();
            Scoreboard.Clear();
        }

        public void Dispose()
        {
            udp.Dispose();
            Clear();
            if (markerMaterial != null)
                Object.Destroy(markerMaterial);
            if (blueUniform != null)
                Object.Destroy(blueUniform);
            if (redUniform != null)
                Object.Destroy(redUniform);
            if (equipment != null)
                Object.Destroy(equipment);
        }

        private sealed class Proxy
        {
            public Transform Transform;
            public Vector3 Position;
            public Quaternion Rotation;
            public RemoteSoldier Soldier;
            public int State;
            public Vector2? HostMovement;
            public float AimLayer;
            public int SeatPose;
            public int VehicleId;
            public int SeatIndex;
            public RemoteBotDamageTarget DamageTarget;
            public TacticalMapBlip MapBlip;
            public BufferedPose Pose;
        }
    }
}


