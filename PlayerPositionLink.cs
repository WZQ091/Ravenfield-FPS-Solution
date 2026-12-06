using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Ravenfield.BotDiagnostics
{
    internal sealed partial class PlayerPositionLink : IDisposable
    {
        private const uint PoseMagic = 0x32504650; // PFP2
        private const uint AuthorityPoseMagic = 0x33504650; // PFP3
        private const uint LocalSpawnPoseMagic = 0x34504650; // PFP4
        private const uint DamageClaimMagic = 0x31444650; // PFD1
        private const uint VehicleDamageClaimMagic = 0x31564650; // PFV1
        private const uint DamageAckMagic = 0x314B4650; // PFK1
        private const int DamageClaimBytes = 44;
        private const int DamageAckBytes = 12;
        private const uint HealthMagic = 0x31484650; // PFH1
        private const uint RespawnMagic = 0x324E4650; // PFN2
        private const uint RespawnRequestMagic = 0x33424650; // PFB3
        private const uint RespawnStatusMagic = 0x31574650; // PFW1
        private const int PoseBytes = 32;
        private const int HealingPoseBytes = PoseBytes + sizeof(float);
        private const int WeaponSlots = 5;
        private const int EquippedPoseBytes = HealingPoseBytes + WeaponSlots * sizeof(uint) + 2;
        private const int HealthBytes = 17;
        private const int HealingHealthBytes = HealthBytes + sizeof(float);
        private const int DamageFeedbackBytes = HealingHealthBytes + 25;
        private const int MaxHealthPacketBytes = DamageFeedbackBytes + 120;
        private const int RespawnBytes = 28;
        private const int RespawnRequestBytes = 24;
        private const int RespawnStatusBytes = 16;
        private const uint ShotMagic = 0x31534650; // PFS1
        private const uint ShotResultMagic = 0x31524650; // PFR1
        private const uint HitMagic = 0x31544650; // PFT1
        private const uint VehicleHitMagic = 0x32544650; // PFT2
        private const uint ReloadMagic = 0x314C4650; // PFL1
        private const uint AmmoMagic = 0x31414650; // PFA1
        private const int LegacyShotBytes = 24;
        private const int ShotBytes = 36;
        private const int ShotResultBytes = 13;
        private const int HitBytes = 21;
        private const int ReloadBytes = 12;
        private const int AmmoBytes = 25;
        private const string TestWeapon = "76 Eagle";
        private readonly UdpClient udp;
        private readonly IPEndPoint peer;
        private readonly bool isClient;
        private readonly ManualLogSource log;
        private readonly byte[] outgoing;
        private readonly BinaryWriter writer;
        private readonly VehicleDriverSession vehicles;
        private readonly VehicleVisualLink vehicleVisuals;
        private readonly ScoreboardLink scoreboard;
        private float nextVehicleHealthAt;
        private readonly List<(byte[] Packet, IPEndPoint Sender)> pendingActions = new List<(byte[], IPEndPoint)>();
        private ActorManager activeManager;
        private int activeScene;
        private Actor clientActor;
        private Actor remoteHostActor;
        private bool clientOwnsDamage;
        private float clientHealing;
        private float hostAppliedHealing;
        private DamageInfo latestHostDamage;
        private uint hostDamageFeedback;
        private uint clientDamageFeedback;
        private static readonly AccessTools.FieldRef<AiActorController, Quaternion> RemoteLookRotation =
            AccessTools.FieldRefAccess<AiActorController, Quaternion>("lookRotation");
        private static readonly AccessTools.FieldRef<GameModeBase, TimedAction> RespawnWave =
            AccessTools.FieldRefAccess<GameModeBase, TimedAction>("respawnWaveAction");
        private readonly Dictionary<uint, WeaponManager.WeaponEntry> hostWeapons = new Dictionary<uint, WeaponManager.WeaponEntry>();
        private uint nextDamageSequence;
        private readonly Dictionary<uint, PendingDamage> pendingDamage = new Dictionary<uint, PendingDamage>();
        private readonly List<uint> expiredDamage = new List<uint>();
        private readonly HashSet<uint> receivedDamage = new HashSet<uint>();
        private readonly Queue<uint> receivedDamageOrder = new Queue<uint>();
        private uint clientLife;
        private uint hostLife;
        private uint sendSequence;
        private uint receiveSequence;
        private uint lastHealthSequence;
        private bool receivedHealth;
        private float lastReceivedAt = float.NegativeInfinity;
        private float nextSendAt;
        private float nextStatusAt;
        private float nextTargetCheckAt;
        private bool reportedTarget;
        private IPEndPoint activeClientEndpoint;
        private uint nextActionSequence;
        private uint lastHostAction;
        private bool hostHasAction;
        private uint lastClientAction;
        private float lastClientActionAt = float.NegativeInfinity;
        private uint? reloadSequence;
        private float retryReloadAt;
        private float reloadExpiresAt;
        private bool hasHostAmmo;
        private uint lastAmmoSequence;
        private int hostAmmo;
        private int hostReserve;
        private bool hostReloading;
        private bool hostDeathPending;
        private bool hostRespawnReady;
        private float hostRespawnAt;
        private Vector3 hostSpawnPosition;
        private float hostSpawnYaw;
        private uint nextHealthSequence;
        private float nextDeathNoticeAt;
        private bool clientAwaitingRespawn;
        private bool clientConfirmedRespawn;
        private bool applyingHostSpawn;
        private SpawnPoint clientSpawnPoint;
        private float clientRespawnAt;
        private bool clientSpawnNeedsSync;
        private SpawnPoint hostSelectedSpawn;
        private uint hostRespawnSequence;
        private bool hostAcknowledgedAction;
        private uint hostAcknowledgedSequence;
        private float lastAmmoAt;
        private uint nextHitSequence;
        private uint lastHitSequence;
        private bool receivedHit;
        private readonly HashSet<uint> recentHitResults = new HashSet<uint>();
        private readonly Queue<(byte[] Packet, float SendAt)> repeatKills = new Queue<(byte[], float)>();
        private static readonly System.Reflection.FieldInfo DamageWeaponEntry =
            AccessTools.Field(typeof(DamageInfo), "<sourceWeaponEntry>k__BackingField");
        private float lastHostShotAt = float.NegativeInfinity;
        private Weapon weaponWithShotOrigin;
        private Vector3 hostShotOrigin;
        private bool reportedWrongWeapon;

        public PlayerPositionLink(string address, int port, bool isClient, ManualLogSource log,
            VehicleVisualLink visuals = null, ScoreboardLink scoreboard = null)
        {
            if (!IPAddress.TryParse(address, out IPAddress ip) || ip.AddressFamily != AddressFamily.InterNetwork)
                throw new ArgumentException("PlayerTest.PeerIPv4 must be an IPv4 address.");
            if (port < 1 || port > 65535)
                throw new ArgumentOutOfRangeException(nameof(port));

            this.isClient = isClient;
            this.log = log;
            peer = new IPEndPoint(ip, port);
            udp = isClient ? new UdpClient(AddressFamily.InterNetwork) : new UdpClient(new IPEndPoint(IPAddress.Any, port));
            udp.Client.Blocking = false;
            vehicles = new VehicleDriverSession(udp, peer, visuals, log);
            vehicleVisuals = visuals;
            this.scoreboard = scoreboard;
            outgoing = new byte[MaxHealthPacketBytes];
            writer = new BinaryWriter(new MemoryStream(outgoing));
            log.LogInfo(isClient
                ? $"Player test sending poses to {peer} and listening for host health."
                : $"Player test listening on UDP {port} for {ip}. Health follows the host's spawned player.");
        }

        internal bool OwnsRemoteActor(Actor actor) => remoteHostActor != null && ReferenceEquals(remoteHostActor, actor);
        internal bool AllowLocalSeatEntry(Seat seat) => vehicles.AllowLocalSeatEntry(seat);

        internal bool NeedsRemoteAnimation(Actor actor) =>
            remoteHostActor != null && !remoteHostActor.dead && actor != remoteHostActor &&
            (actor.transform.position - remoteHostActor.transform.position).sqrMagnitude <= 40000f;

        internal void SetClientServerAddress(IPAddress address)
        {
            if (isClient)
            {
                peer.Address = address;
            }
        }

        internal bool OwnsRemoteController(AiActorController controller) =>
            remoteHostActor != null && ReferenceEquals(remoteHostActor.controller, controller);

        internal bool TryGetDriverInput(AiActorController controller, out Vector4 input)
        {
            input = Vector4.zero;
            if (!vehicles.HostDriving || !OwnsRemoteController(controller))
                return false;
            return true;
        }

        public void Update(bool battleActive)
        {
            ActorManager manager = ActorManager.instance;
            float now = Time.realtimeSinceStartup;
            int scene = SceneManager.GetActiveScene().handle;
            if (!ReferenceEquals(activeManager, manager) || scene != activeScene)
            {
                activeManager = manager;
                activeScene = scene;
                vehicles.Reset(clientActor);
                remoteHostActor = null;
                linkedSquad = null;
                hostWeapons.Clear();
                clientOwnsDamage = false;
                pendingDamage.Clear();
                receivedDamage.Clear();
                repeatKills.Clear();
                receivedDamageOrder.Clear();
                clientActor = null;
                clientLife = 0;
                clientAwaitingRespawn = false;
                clientConfirmedRespawn = false;
                clientSpawnPoint = null;
                clientSpawnNeedsSync = false;
                hostSelectedSpawn = null;
                hostLife = 0;
                hostDeathPending = false;
                hostRespawnReady = false;
                nextDeathNoticeAt = now;
                activeClientEndpoint = null;
                hostHasAction = false;
                lastHostShotAt = float.NegativeInfinity;
                reportedTarget = false;
                nextStatusAt = now;
                nextTargetCheckAt = now;
                lastReceivedAt = float.NegativeInfinity;
            }

            Actor player = battleActive && manager != null ? (isClient ? manager.player : remoteHostActor) : null;
            if (player != null && ((isClient && !(player.controller is FpsActorController)) || player.team < 0 || player.team > 1))
                player = null;

            try
            {
                if (isClient)
                    UpdateClient(player, battleActive, now);
                else
                    UpdateHost(player, manager, now, battleActive && manager != null);
            }
            catch (SocketException ex)
            {
                log.LogDebug($"Player test UDP error: {ex.SocketErrorCode}");
            }
        }

        private void UpdateClient(Actor player, bool battleActive, float now)
        {
            if (battleActive && player != null && player.dead && clientLife != 0)
            {
                clientAwaitingRespawn = true;
                var controller = LocalPlayer.controller;
                if (!clientConfirmedRespawn && controller != null && controller.allowAutoWaveRespawn &&
                    controller.hasAcceptedLoadoutAfterDeath && DefaultDeploymentPoint(player) != null)
                    ConfirmDeployment();
            }
            if (battleActive && player != null && player.dead && clientConfirmedRespawn && Time.time >= clientRespawnAt)
                CompleteLocalDeployment(player, now);

            if (player == null || player.dead || clientAwaitingRespawn)
                clientActor = null;
            else if (!ReferenceEquals(clientActor, player))
            {
                clientActor = player;
                clientLife = BitConverter.ToUInt32(Guid.NewGuid().ToByteArray(), 0) | 1u;
                clientSpawnNeedsSync = true;
                pendingDamage.Clear();
                receivedHealth = false;
                clientHealing = 0f;
                clientDamageFeedback = 0;
                receivedHit = false;
                recentHitResults.Clear();
                reportedWrongWeapon = false;
                hasHostAmmo = false;
                reloadSequence = null;
                lastClientActionAt = float.NegativeInfinity;
            }

            vehicles.UpdateClient(clientActor, clientLife, now, battleActive && receivedHealth);
            bool infantry = clientActor != null && !clientActor.IsSeated() && !vehicles.ClientDriving;
            if (infantry && now >= nextSendAt)
            {
                nextSendAt = now + 0.05f;
                var fps = (FpsActorController)clientActor.controller;
                Vector3 position = fps.controller.transform.position;
                Vector3 forward = fps.FacingDirection();
                if (IsValidPosePosition(position))
                {
                    writer.BaseStream.Position = 0;
                    writer.Write(clientSpawnNeedsSync ? LocalSpawnPoseMagic : AuthorityPoseMagic);
                    writer.Write(sendSequence++);
                    writer.Write(clientLife);
                    writer.Write(clientActor.team);
                    writer.Write(position.x);
                    writer.Write(position.y);
                    writer.Write(position.z);
                    writer.Write(Mathf.Atan2(forward.x, forward.z) * Mathf.Rad2Deg);
                    writer.Write(clientHealing);
                    for (int slot = 0; slot < WeaponSlots; slot++)
                        writer.Write(RemoteWeaponVisual.Key(clientActor.weapons[slot]?.weaponEntry));
                    writer.Write((sbyte)Array.IndexOf(clientActor.weapons, clientActor.activeWeapon));
                    writer.Write((byte)clientActor.stance);
                    udp.Send(outgoing, EquippedPoseBytes, peer);
                }
            }
            byte[] newest = null;
            for (int budget = 32; budget > 0 && udp.Available > 0; budget--)
            {
                IPEndPoint remote = null;
                byte[] packet = udp.Receive(ref remote);
                if (!peer.Equals(remote) || packet.Length < 12 || BitConverter.ToUInt32(packet, 8) != clientLife)
                    continue;

                uint kind = BitConverter.ToUInt32(packet, 0);
                if (vehicles.ReceiveClient(player, packet, now))
                    continue;
                if (kind == DamageAckMagic && packet.Length == DamageAckBytes)
                {
                    pendingDamage.Remove(BitConverter.ToUInt32(packet, 4));
                    continue;
                }
                if (kind == DamageReplyMagic)
                {
                    ReadDamageReplies(packet, now);
                    continue;
                }
                if (kind == AmmoMagic && packet.Length == AmmoBytes)
                {
                    ReadHostAmmo(packet, now);
                    continue;
                }
                if (kind != HealthMagic)
                {
                    ReadCombatResult(kind, packet, now);
                    continue;
                }
                if (!infantry && !vehicles.ClientDriving)
                    continue;
                if (kind != HealthMagic || (packet.Length != HealthBytes && packet.Length != HealingHealthBytes &&
                    (packet.Length < DamageFeedbackBytes || packet.Length > MaxHealthPacketBytes)))
                {
                    continue;
                }

                uint sequence = BitConverter.ToUInt32(packet, 4);
                float health = BitConverter.ToSingle(packet, 12);
                float acknowledgedHealing = packet.Length >= HealingHealthBytes ? BitConverter.ToSingle(packet, HealthBytes) : 0f;
                if ((receivedHealth && unchecked((int)(sequence - lastHealthSequence)) <= 0) ||
                    !(health >= 0f && health <= 10000f) || !(acknowledgedHealing >= 0f && acknowledgedHealing <= clientHealing) ||
                    packet[16] > 1)
                    continue;

                receivedHealth = true;
                if (packet[16] == 0)
                    clientSpawnNeedsSync = false;
                lastHealthSequence = sequence;
                newest = packet;
            }

            if (newest != null)
                ApplyHostHealth(clientActor, newest);
            RetryDamage(now);

            if (infantry && !clientActor.dead)
            {
                if (reloadSequence.HasValue && now >= retryReloadAt)
                {
                    if (now >= reloadExpiresAt || !IsTestWeapon(ActiveWeapon(clientActor)))
                        reloadSequence = null;
                    else
                        SendReloadPacket(reloadSequence.Value, now);
                }
                ReconcileAmmo(ActiveWeapon(clientActor), now);
            }
        }

        private void ApplyHostHealth(Actor player, byte[] packet)
        {
            float before = player.health;
            bool dead = packet[16] == 1;
            float pendingHealing = packet.Length >= HealingHealthBytes ? clientHealing - BitConverter.ToSingle(packet, HealthBytes) : 0f;
            float health = Mathf.Min(BitConverter.ToSingle(packet, 12) + pendingHealing, player.maxHealth);
            if (packet.Length >= DamageFeedbackBytes)
                PlayHostDamageFeedback(player, packet, health);
            if (dead)
            {
                clientAwaitingRespawn = true;
                player.Kill(new DamageInfo(DamageInfo.DamageSourceType.Scripted, null, null));
                ShowHostKiller(packet);
            }
            else if (Mathf.Abs(health - before) >= 0.01f)
                player.SetHealth(health);
            else
                return;

            log.LogInfo($"Host health applied | seq={lastHealthSequence} | localHealth={before:F1}->{(dead ? 0f : player.health):F1} | dead={player.dead}");
        }

        private void CompleteLocalDeployment(Actor player, float now)
        {
            SpawnPoint point = clientSpawnPoint;
            clientConfirmedRespawn = false;
            clientSpawnPoint = null;
            if (point == null || point.owner != player.team)
                point = DefaultDeploymentPoint(player);
            if (point == null || point.owner != player.team)
            {
                if (LoadoutUi.instance != null)
                    LoadoutUi.Show(false);
                return;
            }

            Vector3 position = point.GetSpawnPosition();
            applyingHostSpawn = true;
            try { player.SpawnAt(position, point.transform.rotation, null); }
            finally { applyingHostSpawn = false; }

            clientAwaitingRespawn = false;
            clientSpawnNeedsSync = true;
            log.LogInfo($"Client deployed locally | flag={point.name} | position={position}");
        }

        internal bool ConfirmDeployment()
        {
            Actor player = ActorManager.instance?.player;
            if (!isClient || clientLife == 0 || player == null || !player.dead)
                return true;
            if (clientConfirmedRespawn)
                return true;
            // SelectedSpawnPoint() deliberately returns null until the deployment menu closes.
            SpawnPoint point = MinimapUi.instance != null ? MinimapUi.instance.selectedSpawnPoint : null;
            if (point == null || point.owner != player.team)
                point = DefaultDeploymentPoint(player);
            if (point == null || point.owner != player.team)
            {
                return false;
            }
            clientAwaitingRespawn = true;
            clientConfirmedRespawn = true;
            clientSpawnPoint = point;
            clientRespawnAt = Time.time + Mathf.Max(1, NativeRespawnDelay());
            log.LogInfo($"Client confirmed deployment at {point.name}.");
            return true;
        }

        private static SpawnPoint DefaultDeploymentPoint(Actor player)
        {
            SpawnPoint best = null;
            float distance = float.PositiveInfinity;
            var points = ActorManager.instance?.spawnPoints;
            if (points == null)
                return null;
            foreach (SpawnPoint point in points)
            {
                if (point == null || point.owner != player.team || point.isGhostSpawn)
                    continue;
                float candidate = (point.transform.position - player.transform.position).sqrMagnitude;
                if (candidate < distance)
                {
                    distance = candidate;
                    best = point;
                }
            }
            return best;
        }

        internal bool MaySpawnLocally(Actor actor) =>
            !isClient || applyingHostSpawn || clientLife == 0 ||
            actor != ActorManager.instance?.player || !actor.dead;

        private static bool IsValidPosePosition(Vector3 position) =>
            position.sqrMagnitude > 0f && position.sqrMagnitude <= 100000000f;

        private void UpdateHost(Actor player, ActorManager manager, float now, bool battleActive)
        {
            pendingActions.Clear();
            bool infantry = player != null && !player.dead && !player.IsSeated();
            if (player != null && player.dead && activeClientEndpoint != null &&
                !hostDeathPending && !hostRespawnReady)
            {
                hostDeathPending = true;
                nextDeathNoticeAt = now;
                log.LogInfo("Host detected player death; waiting for deployment selection.");
            }
            Vector3 remotePosition = default;
            float yaw = 0f;
            IPEndPoint recipient = null;
            for (int budget = 32; budget > 0 && udp.Available > 0; budget--)
            {
                IPEndPoint remote = null;
                byte[] packet = udp.Receive(ref remote);
                if (!battleActive || !remote.Address.Equals(peer.Address) || packet.Length < 4)
                    continue;

                uint kind = BitConverter.ToUInt32(packet, 0);
                if (vehicles.ReceiveHost(manager, player, packet, remote, activeClientEndpoint, hostLife, now,
                    out bool vehicleActivity))
                {
                    if (vehicleActivity)
                        lastReceivedAt = now;
                    infantry = player != null && !player.dead && !player.IsSeated();
                    continue;
                }
                if (kind == RespawnRequestMagic && packet.Length == RespawnRequestBytes)
                {
                    if (player != null)
                        TryRespawnHost(player, packet, remote);
                    continue;
                }
                if ((IsDamageAction(kind) && packet.Length == DamageClaimBytes) ||
                    (kind == DamageBatchMagic && IsClaimBatch(packet)))
                {
                    pendingActions.Add((packet, remote));
                    continue;
                }
                if (infantry && !hostDeathPending && !hostRespawnReady && ((kind == ShotMagic &&
                    (packet.Length == ShotBytes || packet.Length == LegacyShotBytes)) ||
                    (kind == ReloadMagic && packet.Length == ReloadBytes)))
                {
                    pendingActions.Add((packet, remote));
                    continue;
                }
                if ((kind != PoseMagic && kind != AuthorityPoseMagic && kind != LocalSpawnPoseMagic) ||
                    (packet.Length != PoseBytes && packet.Length != HealingPoseBytes && packet.Length != EquippedPoseBytes))
                    continue;

                int team = BitConverter.ToInt32(packet, 12);
                if (team < 0 || team > 1 || (player != null && team != player.team))
                {
                    if (now >= nextStatusAt)
                    {
                        log.LogInfo("Player test waiting for both players to spawn on the same team.");
                        nextStatusAt = now + 2f;
                    }
                    continue;
                }

                uint sequence = BitConverter.ToUInt32(packet, 4);
                uint life = BitConverter.ToUInt32(packet, 8);
                bool sameEndpoint = remote.Equals(activeClientEndpoint);
                bool newLocalSpawn = kind == LocalSpawnPoseMagic && life != hostLife &&
                    (activeClientEndpoint == null || (sameEndpoint
                        ? unchecked((int)(sequence - receiveSequence)) > 0
                        : now - lastReceivedAt > 3f));
                if (life == 0 ||
                    (!newLocalSpawn && ((player != null && !infantry && !hostRespawnReady) ||
                        (hostDeathPending && !hostRespawnReady) ||
                        (hostRespawnReady && (life == hostLife || !sameEndpoint)))) ||
                    (now - lastReceivedAt <= 1f && unchecked((int)(sequence - receiveSequence)) <= 0))
                    continue;

                var position = new Vector3(BitConverter.ToSingle(packet, 16), BitConverter.ToSingle(packet, 20),
                    BitConverter.ToSingle(packet, 24));
                float heading = BitConverter.ToSingle(packet, 28);
                if (!IsValidPosePosition(position) || !(Mathf.Abs(heading) <= 180.1f))
                    continue;

                if (newLocalSpawn)
                {
                    bool spawnRequired = player == null || player.dead;
                    if (player == null)
                    {
                        player = manager.CreateAIActor(team);
                        if (player == null)
                            continue;
                        remoteHostActor = player;
                    }
                    if (player.IsSeated())
                        player.LeaveSeat(false);
                    vehicles.Reset(null);
                    if (spawnRequired)
                    {
                        var rotation = Quaternion.Euler(0f, heading, 0f);
                        SpawnLinkedPlayer(player, position - Vector3.up * HostCapsuleOffset(manager), rotation, packet);
                    }
                    else
                        player.SetHealth(player.maxHealth);
                    infantry = !player.dead;
                    log.LogInfo($"Host mirrored client deployment | position={position} | dead={player.dead}");
                }
                if (player == null)
                    continue;

                if (hostLife != life || !remote.Equals(activeClientEndpoint))
                {
                    if (hostRespawnReady)
                        log.LogInfo("Host received player poses after respawn.");
                    hostDeathPending = false;
                    hostRespawnReady = false;
                    hostSelectedSpawn = null;
                    hostHasAction = false;
                    receivedDamage.Clear();
                    repeatKills.Clear();
                    receivedDamageOrder.Clear();
                    hostAppliedHealing = 0f;
                    hostDamageFeedback = 0;
                    latestHostDamage = default;
                    lastSquadOrder = null;
                    hasHostAmmo = false;
                    lastHostShotAt = float.NegativeInfinity;
                }
                hostLife = life;
                clientOwnsDamage = kind == AuthorityPoseMagic || kind == LocalSpawnPoseMagic;
                if (clientOwnsDamage && !player.dead && packet.Length >= HealingPoseBytes)
                {
                    float totalHealing = BitConverter.ToSingle(packet, PoseBytes);
                    if (totalHealing > hostAppliedHealing && totalHealing <= 1000000f)
                    {
                        player.SetHealth(Mathf.Min(player.health + totalHealing - hostAppliedHealing, player.maxHealth));
                        hostAppliedHealing = totalHealing;
                    }
                    if (packet.Length == EquippedPoseBytes)
                        UpdateHostEquipment(player, packet);
                }
                activeClientEndpoint = remote;
                receiveSequence = sequence;
                lastReceivedAt = now;
                remotePosition = position;
                yaw = heading;
                recipient = remote;
            }

            if (recipient != null && infantry && !player.IsSeated())
            {
                if (!hostRespawnReady && !hostDeathPending)
                {
                    if (player.controller is AiActorController controller)
                    {
                        float eyeBaseOffset = HostCapsuleOffset(manager);
                        Quaternion rotation = Quaternion.Euler(0f, yaw, 0f);
                        player.SetPositionAndRotation(remotePosition - Vector3.up * eyeBaseOffset, rotation);
                        RemoteLookRotation(controller) = rotation;
                        LogTracking(player, manager, player.transform.position + Vector3.up * eyeBaseOffset, remotePosition, now);
                    }
                    SendHostHealth(player, recipient, false);
                }
            }

            if (player == null)
                return;
            while (repeatKills.Count > 0 && repeatKills.Peek().SendAt <= now)
            {
                byte[] retry = repeatKills.Dequeue().Packet;
                if (activeClientEndpoint != null)
                    try { udp.Send(retry, retry.Length, activeClientEndpoint); }
                    catch (SocketException ex) { log.LogDebug($"Kill result retry failed: {ex.SocketErrorCode}"); }
            }
            vehicles.UpdateHost(player, activeClientEndpoint, hostLife, now);
            if (vehicles.HostDriving && !player.dead && activeClientEndpoint != null && now >= nextVehicleHealthAt)
            {
                nextVehicleHealthAt = now + 0.05f;
                SendHostHealth(player, activeClientEndpoint, false);
            }
            foreach (var action in pendingActions)
            {
                uint kind = BitConverter.ToUInt32(action.Packet, 0);
                if (kind == DamageBatchMagic)
                    ApplyClaimBatch(manager, player, action.Packet, action.Sender);
                else if (IsDamageAction(kind))
                    ApplyDamageClaim(manager, player, action.Packet, action.Sender);
            }
            if (hostDeathPending && !hostRespawnReady && now >= nextDeathNoticeAt)
            {
                nextDeathNoticeAt = now + 0.25f;
                SendHostHealth(player, activeClientEndpoint, true);
            }
            if (hostDeathPending || hostRespawnReady || clientOwnsDamage)
                return;

            foreach (var action in pendingActions)
            {
                if (BitConverter.ToUInt32(action.Packet, 0) == ReloadMagic)
                    TryReloadHostWeapon(player, action.Packet, action.Sender, now);
                else if (BitConverter.ToUInt32(action.Packet, 0) == ShotMagic)
                    TryFireHostWeapon(player, action.Packet, action.Sender, now);
            }

            if (recipient != null && infantry)
                SendHostAmmo(ActiveWeapon(player), recipient);
        }

        internal bool SendBotDamage(int actorIndex, float deathTimestamp, DamageInfo info) =>
            SendDamage(DamageClaimMagic, actorIndex, deathTimestamp, info);

        internal void RecordLocalHealing(Actor actor, float before)
        {
            float gained = actor.health - before;
            if (actor == clientActor && !actor.dead && gained > 0f && gained <= 30.01f)
                clientHealing += gained;
        }

        internal bool SendVehicleDamage(int vehicle, DamageInfo info) =>
            SendDamage(VehicleDamageClaimMagic, vehicle, 0f, info);

        internal void ShareLocalVehicleDamage(Vehicle vehicle, DamageInfo info, float previousHealth)
        {
            int id = vehicles.NativeVehicleId(vehicle);
            Actor player = activeManager?.player;
            float lost = previousHealth - vehicle.health;
            if (id == 0 || player == null || !(lost > 0f))
                return;
            bool alreadyShown = info.sourceActor == player;
            info.sourceActor = player;
            info.healthDamage = lost;
            SendDamage(VehicleDamageClaimMagic, id, alreadyShown ? -1f : 0f, info);
        }

        private bool SendDamage(uint magic, int target, float deathTimestamp, DamageInfo info)
        {
            Actor player = activeManager?.player;
            if (!isClient || clientLife == 0 || player == null ||
                (info.sourceActor != player && info.sourceWeapon?.user != player && info.sourceWeapon?.killCredit != player &&
                    (!(info.sourceWeapon is MountedWeapon mounted) || mounted.seat?.occupant != player)) ||
                !(info.healthDamage > 0f && !float.IsInfinity(info.healthDamage)) || pendingDamage.Count >= PendingDamageLimit)
                return false;

            uint sequence = nextDamageSequence++;
            var packet = new byte[DamageClaimBytes];
            using (var claim = new BinaryWriter(new MemoryStream(packet)))
            {
                claim.Write(magic);
                claim.Write(sequence);
                claim.Write(clientLife);
                claim.Write(target);
                claim.Write(deathTimestamp);
                claim.Write(info.healthDamage);
                claim.Write(RemoteWeaponVisual.Key(info.sourceWeaponEntry ?? info.sourceWeapon?.weaponEntry));
                claim.Write((int)info.type);
                claim.Write(info.direction.x);
                claim.Write(info.direction.y);
                claim.Write(info.direction.z);
            }
            float now = Time.realtimeSinceStartup;
            pendingDamage.Add(sequence, new PendingDamage { Packet = packet, ExpiresAt = now + 3f });
            return true;
        }

        private void RetryDamage(float now)
        {
            expiredDamage.Clear();
            readyDamage.Clear();
            foreach (var entry in pendingDamage)
            {
                PendingDamage damage = entry.Value;
                if (now >= damage.ExpiresAt)
                    expiredDamage.Add(entry.Key);
                else if (now >= damage.RetryAt)
                    readyDamage.Add(entry.Key);
            }
            foreach (uint sequence in expiredDamage)
                pendingDamage.Remove(sequence);
            readyDamage.Sort((left, right) => unchecked((int)(left - right)));
            SendDamageBatches(now);
        }

        private void ApplyDamageClaim(ActorManager manager, Actor source, byte[] packet, IPEndPoint sender)
        {
            if (!clientOwnsDamage || hostLife == 0 || !sender.Equals(activeClientEndpoint) ||
                BitConverter.ToUInt32(packet, 8) != hostLife)
                return;

            uint sequence = BitConverter.ToUInt32(packet, 4);
            if (receivedDamage.Add(sequence))
            {
                receivedDamageOrder.Enqueue(sequence);
                if (receivedDamageOrder.Count > 2048)
                    receivedDamage.Remove(receivedDamageOrder.Dequeue());

                if (BitConverter.ToUInt32(packet, 0) == SquadCommandMagic)
                {
                    ApplySquadCommand(source, packet, sequence);
                    AcknowledgeAction(sequence, sender);
                    return;
                }

                int actorIndex = BitConverter.ToInt32(packet, 12);
                float deathTimestamp = BitConverter.ToSingle(packet, 16);
                float damage = BitConverter.ToSingle(packet, 20);
                uint weaponKey = BitConverter.ToUInt32(packet, 24);
                int type = BitConverter.ToInt32(packet, 28);
                if (damage > 0f && !float.IsInfinity(damage) && type >= 0 && type <= 10)
                {
                    if (BitConverter.ToUInt32(packet, 0) == VehicleDamageClaimMagic)
                        ApplyVehicleDamage(manager, source, packet, actorIndex, damage, type);
                    else
                    {
                        Actor target = FindDamageActor(manager, actorIndex);
                        if (target != null && target != source && (target.aiControlled || target == manager.player) &&
                            !target.dead && target.deathTimestamp == deathTimestamp)
                        {
                            Weapon weapon = ActiveWeapon(source);
                            if (weapon == null || RemoteWeaponVisual.Key(weapon.weaponEntry) != weaponKey)
                                weapon = null;
                            var hit = new DamageInfo((DamageInfo.DamageSourceType)type, source, weapon)
                            {
                                healthDamage = damage,
                                point = target.Position(),
                                direction = new Vector3(BitConverter.ToSingle(packet, 32),
                                    BitConverter.ToSingle(packet, 36), BitConverter.ToSingle(packet, 40))
                            };
                            if (!(hit.direction.sqrMagnitude <= 4f))
                                hit.direction = Vector3.zero;
                            if (target.Damage(hit) || target.dead)
                                PublishBotHit(target, target.dead ? 0f : Mathf.Max(0f, target.health), hit);
                        }
                    }
                }
            }

            AcknowledgeAction(sequence, sender);
        }

        private static Actor FindDamageActor(ActorManager manager, int index)
        {
            if (index < 0 || index > RealBotSnapshot.ActorIdMask)
                return null;
            if (index < manager.actors.Count)
            {
                Actor candidate = manager.actors[index];
                if (candidate != null && candidate.actorIndex == index)
                    return candidate;
            }
            foreach (Actor actor in manager.actors)
                if (actor != null && actor.actorIndex == index)
                    return actor;
            return null;
        }

        private void AcknowledgeAction(uint sequence, IPEndPoint sender)
        {
            writer.BaseStream.Position = 0;
            writer.Write(DamageAckMagic);
            writer.Write(sequence);
            writer.Write(hostLife);
            SendDamageReply(outgoing, DamageAckBytes, sender);
        }

        private void ApplyVehicleDamage(ActorManager manager, Actor source, byte[] packet, int id, float damage, int type)
        {
            if (manager?.vehicles == null)
                return;
            Vehicle vehicle = manager.vehicles.Find(candidate => candidate != null && !candidate.dead && candidate.GetInstanceID() == id);
            if (vehicle == null)
                return;
            var direction = new Vector3(BitConverter.ToSingle(packet, 32), BitConverter.ToSingle(packet, 36),
                BitConverter.ToSingle(packet, 40));
            var hit = new DamageInfo((DamageInfo.DamageSourceType)type, source, null)
            {
                healthDamage = damage,
                point = vehicle.transform.position,
                direction = direction.sqrMagnitude <= 4f ? direction : Vector3.zero
            };
            float previousHealth = vehicle.health;
            bool wasBurning = vehicle.burning;
            vehicle.Damage(hit);
            float applied = previousHealth - vehicle.health;
            if (applied > 0f && BitConverter.ToSingle(packet, 16) != -1f)
            {
                try
                {
                    WriteHit(VehicleHitMagic, id, applied, vehicle.dead ? (byte)2 : !wasBurning && vehicle.burning ? (byte)1 : (byte)0);
                    SendDamageReply(outgoing, HitBytes, activeClientEndpoint);
                }
                catch (SocketException ex)
                {
                    log.LogDebug($"Vehicle hit result send failed: {ex.SocketErrorCode}");
                }
            }
        }

        private sealed class PendingDamage
        {
            public byte[] Packet;
            public float ExpiresAt;
            public float RetryAt;
        }

        private static float HostCapsuleOffset(ActorManager manager)
        {
            var fps = manager.player != null ? manager.player.controller as FpsActorController : null;
            var capsule = fps != null ? fps.GetComponent<CharacterController>() : null;
            return capsule != null ? capsule.height * 0.5f : 0.9f;
        }

        private void SpawnLinkedPlayer(Actor player, Vector3 position, Quaternion rotation, byte[] packet)
        {
            WeaponManager.LoadoutSet loadout = null;
            if (packet != null && packet.Length == EquippedPoseBytes)
            {
                IndexHostWeapons();
                var slots = new WeaponManager.WeaponEntry[WeaponSlots];
                for (int slot = 0; slot < slots.Length; slot++)
                    hostWeapons.TryGetValue(BitConverter.ToUInt32(packet, HealingPoseBytes + slot * sizeof(uint)), out slots[slot]);
                loadout = new WeaponManager.LoadoutSet
                {
                    primary = slots[0], secondary = slots[1], gear1 = slots[2], gear2 = slots[3], gear3 = slots[4]
                };
            }
            player.SpawnAt(position, rotation, loadout ?? new WeaponManager.LoadoutSet());
        }

        private void IndexHostWeapons()
        {
            if (hostWeapons.Count != 0 || WeaponManager.instance?.allWeapons == null)
                return;
            foreach (WeaponManager.WeaponEntry weapon in WeaponManager.instance.allWeapons)
            {
                uint key = RemoteWeaponVisual.Key(weapon);
                if (key != 0)
                    hostWeapons[key] = weapon;
            }
        }
        private void UpdateHostEquipment(Actor player, byte[] packet)
        {
            if (player.IsSeated() || player.weapons == null)
                return;
            IndexHostWeapons();

            for (int slot = 0; slot < WeaponSlots; slot++)
            {
                uint key = BitConverter.ToUInt32(packet, HealingPoseBytes + slot * sizeof(uint));
                Weapon current = player.weapons[slot];
                if (RemoteWeaponVisual.Key(current?.weaponEntry) == key)
                    continue;
                if (key == 0)
                {
                    if (current == player.activeWeapon)
                        player.HolsterActiveWeapon();
                    player.DropWeapon(slot);
                }
                else if (hostWeapons.TryGetValue(key, out var weapon))
                    player.EquipNewWeaponEntry(weapon, slot, false);
            }

            int activeSlot = unchecked((sbyte)packet[EquippedPoseBytes - 2]);
            if (activeSlot >= 0 && activeSlot < WeaponSlots && player.weapons[activeSlot] != null &&
                player.activeWeapon != player.weapons[activeSlot])
                player.SwitchWeapon(activeSlot);
            var stance = (Actor.Stance)packet[EquippedPoseBytes - 1];
            if ((stance == Actor.Stance.Stand || stance == Actor.Stance.Crouch || stance == Actor.Stance.Prone) &&
                stance != player.stance)
                player.ForceStance(stance);
        }

        private static int NativeRespawnDelay() =>
            Mathf.Max(0, GameModeBase.activeGameMode?.TimeToPlayerRespawn() ?? 6);

        private static int LinkedRespawnDelay(Actor player)
        {
            GameModeBase mode = GameModeBase.activeGameMode;
            if (mode == null)
                return 6;
            float now = Time.time;
            float nextWave = now + RespawnWave(mode).Remaining();
            float interval = Mathf.Max(1f, GameManager.GameParameters().GetRespawnTime());
            for (int i = 0; i < 10 && nextWave <= player.deathTimestamp + 6f; i++)
                nextWave += interval;
            return Mathf.Max(0, Mathf.CeilToInt(nextWave - now));
        }

        private void SendHostHealth(Actor player, IPEndPoint recipient, bool dead)
        {
            writer.BaseStream.Position = 0;
            writer.Write(HealthMagic);
            writer.Write(nextHealthSequence++);
            writer.Write(hostLife);
            writer.Write(dead ? 0f : Mathf.Max(0f, player.health));
            writer.Write(dead ? (byte)1 : (byte)0);
            writer.Write(hostAppliedHealing);
            writer.Write(hostDamageFeedback);
            writer.Write(latestHostDamage.healthDamage);
            writer.Write(latestHostDamage.balanceDamage);
            writer.Write(latestHostDamage.direction.x);
            writer.Write(latestHostDamage.direction.y);
            writer.Write(latestHostDamage.direction.z);
            Actor source = latestHostDamage.sourceActor;
            writer.Write(source != null && source.team >= 0 && source.team <= 1 ? (byte)(source.team + 1) : (byte)0);
            if (dead && source != null && source != player)
            {
                string name = source.name ?? "";
                byte[] bytes = Encoding.UTF8.GetBytes(name.Substring(0, Math.Min(name.Length, 40)));
                writer.Write(bytes);
            }
            udp.Send(outgoing, (int)writer.BaseStream.Position, recipient);
        }

        private void PlayHostDamageFeedback(Actor player, byte[] packet, float health)
        {
            uint sequence = BitConverter.ToUInt32(packet, HealingHealthBytes);
            if (unchecked((int)(sequence - clientDamageFeedback)) <= 0)
                return;
            clientDamageFeedback = sequence;
            float damage = BitConverter.ToSingle(packet, 25);
            float balance = BitConverter.ToSingle(packet, 29);
            var direction = new Vector3(BitConverter.ToSingle(packet, 33), BitConverter.ToSingle(packet, 37),
                BitConverter.ToSingle(packet, 41));
            if (!(damage >= 0f && damage <= 10000f && balance >= 0f && balance <= 10000f &&
                direction.sqrMagnitude <= 4f))
                return;
            int sourceTeam = packet[45] - 1;
            player.controller.ReceivedDamage(sourceTeam == player.team, damage, balance, player.CenterPosition(), direction, Vector3.zero);
            if (DamageUI.instance != null && player.maxHealth > 0f)
                DamageUI.instance.ShowVignette(Mathf.Clamp01(0.3f + 1f - health / player.maxHealth), 6f);
        }

        private void ShowHostKiller(byte[] packet)
        {
            if (packet.Length <= DamageFeedbackBytes || KillCamera.instance == null || !KillCamera.instance.enabled ||
                scoreboard == null || GameManager.gameOver)
                return;
            int team = packet[45] - 1;
            if (team < 0 || team > 1)
                return;
            string name = Encoding.UTF8.GetString(packet, DamageFeedbackBytes, packet.Length - DamageFeedbackBytes);
            Actor killer = scoreboard.GetKillerIdentity(team, name);
            KillCamera.Show(killer, "");
            KillCamera.instance.killcamImage.enabled = false;
        }

        private void TryRespawnHost(Actor player, byte[] packet, IPEndPoint sender)
        {
            if (hostLife == 0 || !sender.Equals(activeClientEndpoint) ||
                BitConverter.ToUInt32(packet, 8) != hostLife)
                return;

            uint sequence = BitConverter.ToUInt32(packet, 4);
            if (hostRespawnReady && sequence != hostRespawnSequence)
                return;

            if (!hostRespawnReady)
            {
                var selected = new Vector3(BitConverter.ToSingle(packet, 12),
                    BitConverter.ToSingle(packet, 16), BitConverter.ToSingle(packet, 20));
                SpawnPoint spawn = FindFriendlySpawn(selected, player.team);
                if (spawn == null)
                {
                    if (sequence == hostRespawnSequence)
                        hostSelectedSpawn = null;
                    SendRespawnStatus(sequence, -1, sender);
                    return;
                }

                if (hostSelectedSpawn != spawn || hostRespawnSequence != sequence)
                {
                    if (hostSelectedSpawn != null && unchecked((int)(sequence - hostRespawnSequence)) <= 0)
                        return;
                    if (!player.dead)
                        player.Kill(new DamageInfo(DamageInfo.DamageSourceType.Scripted, null, null));
                    hostDeathPending = true;
                    hostSelectedSpawn = spawn;
                    hostRespawnSequence = sequence;
                    int delay = LinkedRespawnDelay(player);
                    hostRespawnAt = Time.time + delay;
                    log.LogInfo($"Host queued deployment | flag={spawn.name} | countdown={delay}s");
                }
                if (Time.time < hostRespawnAt)
                {
                    SendRespawnStatus(sequence, Mathf.CeilToInt((hostRespawnAt - Time.time) * 1000f), sender);
                    return;
                }

                hostSpawnPosition = spawn.GetSpawnPosition();
                hostSpawnYaw = Mathf.DeltaAngle(0f, spawn.transform.eulerAngles.y);
                Quaternion rotation = Quaternion.Euler(0f, hostSpawnYaw, 0f);
                if (player.dead)
                    SpawnLinkedPlayer(player, hostSpawnPosition, rotation, null);
                else
                    player.SetPositionAndRotation(hostSpawnPosition, rotation);

                hostRespawnReady = true;
                log.LogInfo($"Host respawn ready | position={hostSpawnPosition} | dead={player.dead}");
            }

            writer.BaseStream.Position = 0;
            writer.Write(RespawnMagic);
            writer.Write(sequence);
            writer.Write(hostLife);
            writer.Write(hostSpawnPosition.x);
            writer.Write(hostSpawnPosition.y);
            writer.Write(hostSpawnPosition.z);
            writer.Write(hostSpawnYaw);
            udp.Send(outgoing, RespawnBytes, sender);
        }

        private static SpawnPoint FindFriendlySpawn(Vector3 position, int team)
        {
            var points = ActorManager.instance?.spawnPoints;
            if (points == null || !(position.sqrMagnitude <= 1e10f))
                return null;
            SpawnPoint closest = null;
            float distance = 0.25f;
            foreach (SpawnPoint point in points)
            {
                if (point == null || point.owner != team)
                    continue;
                float candidate = (point.transform.position - position).sqrMagnitude;
                if (candidate < distance)
                {
                    distance = candidate;
                    closest = point;
                }
            }
            return closest;
        }

        private void SendRespawnStatus(uint sequence, int remainingMs, IPEndPoint sender)
        {
            writer.BaseStream.Position = 0;
            writer.Write(RespawnStatusMagic);
            writer.Write(sequence);
            writer.Write(hostLife);
            writer.Write(remainingMs);
            udp.Send(outgoing, RespawnStatusBytes, sender);
        }

        public void SendShot(Weapon weapon, Vector3 origin, Vector3 direction)
        {
            if (clientActor == null || clientActor.dead || clientActor.IsSeated() || weapon.user != clientActor)
                return;
            if (!IsTestWeapon(weapon))
            {
                if (!reportedWrongWeapon)
                    log.LogInfo($"Remote fire test needs {TestWeapon}. Current weapon: {weapon.weaponEntry?.name ?? weapon.name}.");
                reportedWrongWeapon = true;
                return;
            }

            uint sequence = BeginClientAction(Time.realtimeSinceStartup);
            writer.BaseStream.Position = 0;
            writer.Write(ShotMagic);
            writer.Write(sequence);
            writer.Write(clientLife);
            writer.Write(direction.x);
            writer.Write(direction.y);
            writer.Write(direction.z);
            writer.Write(origin.x);
            writer.Write(origin.y);
            writer.Write(origin.z);
            try
            {
                udp.Send(outgoing, ShotBytes, peer);
                log.LogInfo($"Remote shot requested | shot={sequence} | weapon={TestWeapon}");
            }
            catch (SocketException ex)
            {
                log.LogDebug($"Shot send failed: {ex.SocketErrorCode}");
            }
        }

        private void TryFireHostWeapon(Actor player, byte[] packet, IPEndPoint sender, float now)
        {
            uint sequence = BitConverter.ToUInt32(packet, 4);
            var direction = new Vector3(BitConverter.ToSingle(packet, 12), BitConverter.ToSingle(packet, 16),
                BitConverter.ToSingle(packet, 20));
            if (!(direction.sqrMagnitude >= 0.8f && direction.sqrMagnitude <= 1.2f) ||
                !AcceptWeaponAction(player, packet, sender, now, sequence))
                return;

            Weapon weapon = ActiveWeapon(player);
            byte result = 0;
            if (IsTestWeapon(weapon) && weapon.user == player)
            {
                weapon.StopFire();
                float previousShotAt = lastHostShotAt;
                lastHostShotAt = now;
                bool fired;
                if (packet.Length == ShotBytes)
                {
                    var origin = new Vector3(BitConverter.ToSingle(packet, 24),
                        BitConverter.ToSingle(packet, 28), BitConverter.ToSingle(packet, 32));
                    if (IsValidPosePosition(origin) &&
                        (origin - player.transform.position - Vector3.up).sqrMagnitude <= 9f)
                    {
                        weaponWithShotOrigin = weapon;
                        hostShotOrigin = origin;
                    }
                }
                try
                {
                    fired = weapon.Fire(direction.normalized, useMuzzleDirection: false, ignoreCanFireCheck: false);
                }
                finally
                {
                    weaponWithShotOrigin = null;
                }
                if (fired)
                    result = 1;
                else
                {
                    lastHostShotAt = previousShotAt;
                    result = 2;
                }
            }

            log.LogInfo($"Host remote shot | shot={sequence} | result={ShotResultText(result)} | weapon={weapon?.weaponEntry?.name ?? "none"}");
            writer.BaseStream.Position = 0;
            writer.Write(ShotResultMagic);
            writer.Write(sequence);
            writer.Write(hostLife);
            writer.Write(result);
            udp.Send(outgoing, ShotResultBytes, sender);
        }

        internal void ApplyShotOrigin(Weapon weapon, ref Vector3 origin)
        {
            if (ReferenceEquals(weapon, weaponWithShotOrigin))
                origin = hostShotOrigin;
        }

        private static bool IsTestWeapon(Weapon weapon)
        {
            return weapon != null && string.Equals(weapon.weaponEntry?.name, TestWeapon, StringComparison.OrdinalIgnoreCase);
        }

        private static Weapon ActiveWeapon(Actor player)
        {
            Weapon weapon = player.seat?.activeWeapon;
            if (weapon == null)
                weapon = player.activeWeapon;
            return weapon?.GetActiveSubWeapon();
        }

        private uint BeginClientAction(float now)
        {
            lastClientActionAt = now;
            lastClientAction = nextActionSequence++;
            return lastClientAction;
        }

        public void RequestReload(Weapon weapon)
        {
            if (clientActor == null || clientActor.dead || clientActor.IsSeated() || weapon.user != clientActor ||
                !IsTestWeapon(weapon))
                return;

            float now = Time.realtimeSinceStartup;
            uint sequence = BeginClientAction(now);
            reloadSequence = sequence;
            reloadExpiresAt = now + 1.25f;
            log.LogInfo($"Remote reload requested | action={sequence} | ammo={weapon.ammo}/{weapon.spareAmmo}");
            SendReloadPacket(sequence, now);
        }

        private void SendReloadPacket(uint sequence, float now)
        {
            retryReloadAt = now + 0.2f;
            writer.BaseStream.Position = 0;
            writer.Write(ReloadMagic);
            writer.Write(sequence);
            writer.Write(clientLife);
            try
            {
                udp.Send(outgoing, ReloadBytes, peer);
            }
            catch (SocketException ex)
            {
                log.LogDebug($"Reload send failed: {ex.SocketErrorCode}");
            }
        }

        private bool AcceptWeaponAction(Actor player, byte[] packet, IPEndPoint sender, float now, uint sequence)
        {
            if (player == null || player.dead || player.IsSeated() || now - lastReceivedAt > 1f ||
                !sender.Equals(activeClientEndpoint) || BitConverter.ToUInt32(packet, 8) != hostLife ||
                (hostHasAction && unchecked((int)(sequence - lastHostAction)) <= 0))
                return false;

            hostHasAction = true;
            lastHostAction = sequence;
            return true;
        }

        private void TryReloadHostWeapon(Actor player, byte[] packet, IPEndPoint sender, float now)
        {
            uint sequence = BitConverter.ToUInt32(packet, 4);
            if (!AcceptWeaponAction(player, packet, sender, now, sequence))
                return;

            Weapon weapon = ActiveWeapon(player);
            if (!IsTestWeapon(weapon) || weapon.user != player)
            {
                log.LogInfo($"Host remote reload | action={sequence} | result=wrong weapon");
                return;
            }

            if (!weapon.reloading)
                weapon.Reload(overrideHolstered: false);
            log.LogInfo($"Host remote reload | action={sequence} | reloading={weapon.reloading} | ammo={weapon.ammo}/{weapon.spareAmmo}");
        }

        private void SendHostAmmo(Weapon weapon, IPEndPoint recipient)
        {
            if (!IsTestWeapon(weapon))
            {
                hasHostAmmo = false;
                return;
            }

            if (!hasHostAmmo || hostAmmo != weapon.ammo || hostReserve != weapon.spareAmmo || hostReloading != weapon.reloading)
            {
                hasHostAmmo = true;
                hostAmmo = weapon.ammo;
                hostReserve = weapon.spareAmmo;
                hostReloading = weapon.reloading;
                log.LogInfo($"Host ammo published | pose={receiveSequence} | ammo={hostAmmo}/{hostReserve} | reloading={hostReloading}");
            }

            writer.BaseStream.Position = 0;
            writer.Write(AmmoMagic);
            writer.Write(receiveSequence);
            writer.Write(hostLife);
            writer.Write(lastHostAction);
            writer.Write(weapon.ammo);
            writer.Write(weapon.spareAmmo);
            writer.Write((byte)((hostHasAction ? 1 : 0) | (weapon.reloading ? 2 : 0)));
            udp.Send(outgoing, AmmoBytes, recipient);
        }

        private void ReadHostAmmo(byte[] packet, float now)
        {
            uint sequence = BitConverter.ToUInt32(packet, 4);
            int ammo = BitConverter.ToInt32(packet, 16);
            int reserve = BitConverter.ToInt32(packet, 20);
            byte flags = packet[24];
            if ((hasHostAmmo && unchecked((int)(sequence - lastAmmoSequence)) <= 0) ||
                ammo < 0 || ammo > 10000 || reserve < -1 || reserve > 10000 || flags > 3)
                return;

            bool reloading = (flags & 2) != 0;
            if (!hasHostAmmo || ammo != hostAmmo || reserve != hostReserve || reloading != hostReloading)
            {
                Weapon localWeapon = ActiveWeapon(clientActor);
                string localAmmo = IsTestWeapon(localWeapon) ? $"{localWeapon.ammo}/{localWeapon.spareAmmo}" : "unavailable";
                log.LogInfo($"Host ammo state | pose={sequence} | ammo={ammo}/{reserve} | reloading={reloading} | local={localAmmo}");
            }

            hasHostAmmo = true;
            lastAmmoAt = now;
            lastAmmoSequence = sequence;
            hostAmmo = ammo;
            hostReserve = reserve;
            hostReloading = reloading;
            hostAcknowledgedAction = (flags & 1) != 0;
            hostAcknowledgedSequence = BitConverter.ToUInt32(packet, 12);
            if (reloadSequence.HasValue && HostProcessed(reloadSequence.Value))
                reloadSequence = null;
        }

        private bool HostProcessed(uint sequence)
        {
            return hostAcknowledgedAction && unchecked((int)(hostAcknowledgedSequence - sequence)) >= 0;
        }

        private void ReconcileAmmo(Weapon weapon, float now)
        {
            // Preserve local weapon animation and wait for the host to process predicted actions.
            if (!hasHostAmmo || now - lastAmmoAt > 1f || !IsTestWeapon(weapon) || weapon.reloading || hostReloading ||
                (now - lastClientActionAt < 1.25f && !HostProcessed(lastClientAction)) ||
                (weapon.ammo == hostAmmo && weapon.spareAmmo == hostReserve))
                return;

            weapon.ammo = hostAmmo;
            weapon.spareAmmo = hostReserve;
            weapon.OnAmmoChanged();
            log.LogInfo($"Host ammo applied | ammo={hostAmmo}/{hostReserve}");
        }

        private static string ShotResultText(byte result)
        {
            switch (result)
            {
                case 1: return "fired";
                case 2: return "weapon not ready";
                default: return "wrong weapon";
            }
        }

        private void ReadCombatResult(uint kind, byte[] packet, float now)
        {
            uint sequence = BitConverter.ToUInt32(packet, 4);
            if (kind == ShotResultMagic && packet.Length == ShotResultBytes && packet[12] <= 2)
            {
                string result = ShotResultText(packet[12]);
                log.LogInfo($"Remote shot reply | shot={sequence} | result={result}");
                return;
            }
            if ((kind != HitMagic && kind != VehicleHitMagic) || packet.Length < HitBytes || packet.Length > HitBytes + 250 ||
                (kind == HitMagic ? packet[20] > 1 : packet.Length != HitBytes || packet[20] > 2) ||
                (receivedHit && unchecked((int)(lastHitSequence - sequence)) >= 256))
                return;

            int id = BitConverter.ToInt32(packet, 12);
            float health = BitConverter.ToSingle(packet, 16);
            if ((kind == HitMagic && id < 0) || !(health >= 0f && health <= 10000f))
                return;

            if (!recentHitResults.Add(sequence))
                return;
            if (!receivedHit || unchecked((int)(sequence - lastHitSequence)) > 0)
            {
                int advance = unchecked((int)(sequence - lastHitSequence));
                lastHitSequence = sequence;
                if (advance > 256 || recentHitResults.Count > 256)
                    recentHitResults.RemoveWhere(value => unchecked((int)(lastHitSequence - value)) >= 256);
            }
            receivedHit = true;
            bool dead = packet[20] == 1;
            Actor player = activeManager?.player;
            if (player == null)
                return;
            var info = new DamageInfo(DamageInfo.DamageSourceType.Unknown, player, ActiveWeapon(player));
            if (kind == VehicleHitMagic)
            {
                Vehicle vehicle = vehicleVisuals?.FeedbackVehicle(id);
                info.healthDamage = health;
                if (IngameUI.instance != null)
                    IngameUI.OnDamageDealt(info, new HitInfo(vehicle), true);
                if (vehicle != null && packet[20] != 0 && KillIndicatorUi.instance != null)
                    ShowNativeKill(player, null, vehicle, packet[20] == 1);
                return;
            }
            Actor victim = null;
            bool showKillMessage = false;
            if (dead && packet.Length > HitBytes + 1)
            {
                int team = (packet[HitBytes] & 0x3F) - 1;
                int nameOffset = HitBytes + 1;
                if ((packet[HitBytes] & 0x40) != 0)
                {
                    if (packet.Length < nameOffset + 9)
                        return;
                    info.type = (DamageInfo.DamageSourceType)packet[nameOffset];
                    info.healthDamage = BitConverter.ToSingle(packet, nameOffset + 1);
                    IndexHostWeapons();
                    uint weaponKey = BitConverter.ToUInt32(packet, nameOffset + 5);
                    if (RemoteWeaponVisual.Key(info.sourceWeaponEntry) != weaponKey)
                        info.sourceWeapon = null;
                    if (DamageWeaponEntry != null && hostWeapons.TryGetValue(weaponKey, out var weaponEntry))
                    {
                        object boxed = info;
                        DamageWeaponEntry.SetValue(boxed, weaponEntry);
                        info = (DamageInfo)boxed;
                    }
                    nameOffset += 9;
                }
                if (team == 0 || team == 1)
                    victim = scoreboard?.GetActor(id, team,
                        Encoding.UTF8.GetString(packet, nameOffset, packet.Length - nameOffset));
                showKillMessage = (packet[HitBytes] & 0x80) != 0;
            }
            if (IngameUI.instance != null)
                IngameUI.OnDamageDealt(info, victim == null ? default(HitInfo) : new HitInfo(victim), true);
            if (victim != null && victim.controller is AiActorController controller)
            {
                controller.modifier.showKillMessage = showKillMessage;
                victim.dead = true;
                victim.health = 0f;
                if (KillIndicatorUi.instance != null)
                    ShowNativeKill(player, victim, null, false);
                var events = Lua.RavenscriptManager.events;
                events?.onActorDied?.Invoke(victim, player, false);
                events?.onActorDiedInfo?.Invoke(victim, info, false);
            }
        }

        private static void ShowNativeKill(Actor player, Actor victim, Vehicle vehicle, bool disabled)
        {
            // The native notification also changes the score. That score arrives from PC2.
            ScoreboardActorEntry entry = player.scoreboardEntry;
            player.scoreboardEntry = null;
            try
            {
                if (victim != null)
                    player.OnGotKill(victim);
                else
                    player.OnGotVehicleKill(disabled, vehicle);
            }
            finally
            {
                player.scoreboardEntry = entry;
            }
        }

        private void LogTracking(Actor player, ActorManager manager, Vector3 hostPosition, Vector3 remotePosition, float now)
        {
            if (now < nextTargetCheckAt)
                return;

            nextTargetCheckAt = now + 0.1f;
            int targeting = 0;
            foreach (Actor actor in manager.actors)
                if (actor != null && !actor.dead && actor.team != player.team &&
                    actor.controller is AiActorController ai && ai.GetTarget() == player)
                    targeting++;

            if (now >= nextStatusAt || (targeting > 0 && !reportedTarget))
            {
                log.LogInfo($"Remote player | seq={receiveSequence} | remotePos={remotePosition} | hostPos={hostPosition} | positionError={Vector3.Distance(remotePosition, hostPosition):F3}m | botsTargeting={targeting}");
                nextStatusAt = now + 1f;
                reportedTarget |= targeting > 0;
            }
        }

        public void LogDamage(Actor actor, DamageInfo damage)
        {
            if (activeManager == null || hostLife == 0 || activeClientEndpoint == null ||
                Time.realtimeSinceStartup - lastReceivedAt > 1f)
                return;

            Actor player = remoteHostActor;
            if (actor == player && !actor.dead)
                RecordHostDamage(actor, damage);
            if (actor == player && damage.sourceActor != null && damage.sourceActor.aiControlled && damage.sourceActor.team != actor.team)
                log.LogInfo($"Host Bot hit remote player | sourceBot={damage.sourceActor.actorIndex} | type={damage.type} | seq={receiveSequence} | health={actor.health:F1} | dead={actor.dead}");

            if (clientOwnsDamage || player == null || !actor.aiControlled || actor == player || damage.sourceActor != player ||
                damage.type != DamageInfo.DamageSourceType.Projectile || !IsTestWeapon(damage.sourceWeapon) ||
                Time.realtimeSinceStartup - lastHostShotAt > 5f)
                return;

            float health = actor.dead ? 0f : Mathf.Max(0f, actor.health);
            log.LogInfo($"Host remote shot hit Bot | bot={actor.actorIndex} | friendly={actor.team == player.team} | health={health:F1} | dead={actor.dead}");
            PublishBotHit(actor, health, damage);
        }

        internal void RecordHostDamage(Actor actor, DamageInfo damage)
        {
            if (hostLife == 0 || activeClientEndpoint == null ||
                actor != remoteHostActor)
                return;
            latestHostDamage = damage;
            hostDamageFeedback++;
        }

        private void WriteHit(uint magic, int id, float value, byte outcome)
        {
            writer.BaseStream.Position = 0;
            writer.Write(magic);
            writer.Write(nextHitSequence++);
            writer.Write(hostLife);
            writer.Write(id);
            writer.Write(value);
            writer.Write(outcome);
        }

        private void PublishBotHit(Actor actor, float health, DamageInfo damage)
        {
            WriteHit(HitMagic, actor.actorIndex, health, actor.dead ? (byte)1 : (byte)0);
            try
            {
                if (actor.dead)
                {
                    string name = actor.name ?? "";
                    byte[] nameBytes = Encoding.UTF8.GetBytes(name.Substring(0, Mathf.Min(name.Length, 60)));
                    var packet = new byte[HitBytes + 10 + nameBytes.Length];
                    Buffer.BlockCopy(outgoing, 0, packet, 0, HitBytes);
                    bool show = !actor.aiControlled || (actor.controller is AiActorController ai && ai.modifier.showKillMessage);
                    packet[HitBytes] = (byte)((actor.team + 1) | 0x40 | (show ? 0x80 : 0));
                    packet[HitBytes + 1] = (byte)damage.type;
                    Buffer.BlockCopy(BitConverter.GetBytes(damage.healthDamage), 0, packet, HitBytes + 2, 4);
                    uint weaponKey = RemoteWeaponVisual.Key(damage.sourceWeaponEntry ?? damage.sourceWeapon?.weaponEntry);
                    Buffer.BlockCopy(BitConverter.GetBytes(weaponKey), 0, packet, HitBytes + 6, 4);
                    Buffer.BlockCopy(nameBytes, 0, packet, HitBytes + 10, nameBytes.Length);
                    SendDamageReply(packet, packet.Length, activeClientEndpoint);
                    if (repeatKills.Count < 256)
                        repeatKills.Enqueue((packet, Time.realtimeSinceStartup + 0.15f));
                }
                else
                    SendDamageReply(outgoing, HitBytes, activeClientEndpoint);
            }
            catch (SocketException ex)
            {
                log.LogDebug($"Hit result send failed: {ex.SocketErrorCode}");
            }
        }

        public void Dispose()
        {
            vehicles.Reset(clientActor);
            writer.Dispose();
            udp.Dispose();
        }
    }
}




