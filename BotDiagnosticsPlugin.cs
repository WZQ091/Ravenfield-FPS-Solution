using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace Ravenfield.BotDiagnostics
{
    [BepInPlugin(PluginId, "Ravenfield Bot Diagnostics", "0.45.26")]
    public sealed class BotDiagnosticsPlugin : BaseUnityPlugin
    {
        private const string PluginId = "local.ravenfield.botdiagnostics";
        private static int botsCreated;
        private static int managerUpdates;
        private static int sightPasses;
        private static int aiUpdates;
        private static int aiTicks;
        private static int skippedDefaultBotBatches;
        private static bool matchUpdatedThisFrame;
        private static bool sceneSimulatedThisFrame;
        private static PlayerPositionLink hostPlayerLink;
        private static PlayerPositionLink clientPlayerLink;
        private static HostBotSender shotSender;
        private static RemoteBotReceiver damageReceiver;
        private static GameModeBase unattendedMatch;
        private static bool unattendedStarted;
        private static LobbyControl lobby;
        private static bool inInstantActionPlay;
        private static bool autoStartPointMatch;
        private static readonly AccessTools.FieldRef<LoadoutUi, bool> LoadoutAccepted =
            AccessTools.FieldRefAccess<LoadoutUi, bool>("hasAcceptedLoadoutOnce");

        private Harmony harmony;
        private RemoteBotReceiver receiver;
        private HostBotSender hostSender;
        private PlayerPositionLink playerLink;
        private int frames;
        private float elapsed;
        private float maxFrameSeconds;

        private void Awake()
        {
            try
            {
                bool skipDefaultBots = Config.Bind(
                    "ClientTest", "SkipDefaultBots", false,
                    "Skip the default AI roster when starting a match. Restart Ravenfield after changing this setting.").Value;
                string playerPeer = Config.Bind("PlayerTest", "PeerIPv4", "",
                    "IPv4 address of the other PC. Leave blank to disable the player position test.").Value;
                int port = Config.Bind("ClientTest", "BotReceiverPort", 27021,
                    "UDP port for simulated Bot states and real Bot replays. Set to 0 to disable the receiver.").Value;
                string hostTarget = Config.Bind("HostTest", "TargetIPv4", "",
                    "IPv4 address of the PC running BotReceiver.exe. Leave blank to disable real Bot telemetry.").Value;
                int hostPort = Config.Bind("HostTest", "TargetPort", 27021,
                    "UDP port of BotReceiver.exe.").Value;
                bool autoStart = Config.Bind("HostTest", "UnattendedPointMatch", false,
                    "Start Point Match on the Bot host without deploying a local player.").Value;
                int playerPort = Config.Bind("PlayerTest", "Port", 27022,
                    "UDP port on the host for the player position test.").Value;
                var lobbyRole = Config.Bind("Lobby", "Role", "", "F10 lobby role. Select Server, Client, or Normal Play in game.");
                var lobbyPort = Config.Bind("Lobby", "Port", 27023, "Server TCP control port for Instant Action synchronization.");
                var clientLobbyAddress = Config.Bind("Lobby", "ClientServerAddress", "", "Saved IP address of the lobby server.");
                var clientLobbyPort = Config.Bind("Lobby", "ClientServerPort", lobbyPort.Value, "Saved TCP port of the lobby server.");
                lobby = new LobbyControl(skipDefaultBots, lobbyRole.Value, playerPeer, lobbyPort.Value,
                    clientLobbyAddress.Value, clientLobbyPort.Value, selected =>
                {
                    lobbyRole.Value = selected;
                    if (selected == LobbyControl.NormalPlay)
                    {
                        Config.Save();
                        return;
                    }
                    bool client = selected == "Client";
                    Config.Bind("ClientTest", "SkipDefaultBots", false).Value = client;
                    Config.Bind("ClientTest", "BotReceiverPort", 27021).Value = client
                        ? (port > 0 ? port : hostPort) : 0;
                    Config.Bind("HostTest", "TargetIPv4", "").Value = client ? "" :
                        (string.IsNullOrWhiteSpace(hostTarget) ? playerPeer : hostTarget);
                    Config.Save();
                }, portValue =>
                {
                    lobbyPort.Value = portValue;
                    Config.Save();
                }, (address, portValue) =>
                {
                    clientLobbyAddress.Value = address;
                    clientLobbyPort.Value = portValue;
                    Config.Save();
                }, address =>
                {
                    if (playerLink == null)
                        throw new InvalidOperationException("Set PlayerTest.PeerIPv4 once and restart Ravenfield to enable gameplay networking.");
                    playerLink.SetClientServerAddress(address);
                    Config.Bind("PlayerTest", "PeerIPv4", "").Value = address.ToString();
                    Config.Save();
                }, Logger);
                if (lobbyRole.Value == LobbyControl.NormalPlay)
                    return;

                harmony = new Harmony(PluginId);
                Patch("ActorManager", "CreateAIActor", nameof(CountCreation), new[] { typeof(int) }, postfix: true);
                Patch("ActorManager", "Update", nameof(CountManagerUpdate), Type.EmptyTypes);
                Patch("ActorManager", "UpdateActorInteractions", nameof(CountSightPass), Type.EmptyTypes);
                Patch("AiActorController", "Update", nameof(CountAiUpdate), Type.EmptyTypes);
                Patch("AiActorController", "TickAiCoroutines", nameof(CountAiTick), Type.EmptyTypes);
                if (skipDefaultBots)
                    Patch("ActorManager", "CreateDefaultAiActors", nameof(SkipDefaultBotBatch), Type.EmptyTypes);

                TacticalMapBlip.Install(harmony);
                Logger.LogInfo($"Client test | SkipDefaultBots={skipDefaultBots}");
                Logger.LogInfo("Bot diagnostics ready. Starting a match enables sampling.");
                if (!string.IsNullOrWhiteSpace(hostTarget))
                {
                    if (skipDefaultBots)
                        Logger.LogWarning("Real Bot telemetry needs ClientTest.SkipDefaultBots=false.");
                    else
                    {
                        try
                        {
                            hostSender = new HostBotSender(hostTarget, hostPort, Logger);
                            Patch("Actor", "Update", nameof(KeepNearbyBotAnimation), Type.EmptyTypes, postfix: true);
                            InstallCombatHooks();
                            Patch("ActorManager", "OnVehicleDestroyed", nameof(SendVehicleDestroyed),
                                new[] { typeof(Vehicle), typeof(DamageInfo) }, postfix: true);
                            shotSender = hostSender;
                            Patch("GameManager", "StartGame", nameof(OnHostMatchLoaded), Type.EmptyTypes, postfix: true);
                            autoStartPointMatch = autoStart;
                        }
                        catch (Exception ex)
                        {
                            Logger.LogError($"Could not start real Bot telemetry: {ex.Message}");
                        }
                    }
                }
                if (skipDefaultBots && port != 0)
                {
                    try
                    {
                        receiver = new RemoteBotReceiver(port, Logger);
                        damageReceiver = receiver;
                        Patch("Actor", "CenterPosition", nameof(UseCorpseCenter), Type.EmptyTypes);
                        Patch("Projectile", "Hit", nameof(ResolveExposedPassengerHit),
                            new[] { typeof(Ray), typeof(RaycastHit), typeof(bool).MakeByRefType() });
                        Patch("Vehicle", "IsEmpty", nameof(UseRemoteVehicleOccupancy), Type.EmptyTypes);
                        Patch("Actor", "EnterSeat", nameof(AllowClientSeatEntry),
                            new[] { typeof(Seat), typeof(bool), typeof(bool) });
                        Patch("TargetTracker", "CanSeeVehicle", nameof(RejectHiddenNativeLockTarget), new[] { typeof(Vehicle) });
                        harmony.Patch(AccessTools.DeclaredMethod(typeof(TargetTracker), "GetSortedTargets"),
                            prefix: new HarmonyMethod(typeof(BotDiagnosticsPlugin), nameof(AddRemoteLockTargets)),
                            finalizer: new HarmonyMethod(typeof(BotDiagnosticsPlugin), nameof(RemoveRemoteLockTargets)));
                        Patch("ActorManager", "Explode", nameof(ApplyClientExplosion),
                            new[] { typeof(ExplosionInfo), typeof(bool) }, postfix: true);
                        Patch("ActorManager", "UpdateCapturePoints", nameof(AllowLocalFlagCapture), Type.EmptyTypes);
                        Patch("MinimapUi", "ShouldDrawVehicleBlip", nameof(AllowLocalVehicleBlips),
                            new[] { typeof(Vehicle) });
                        Patch("VehicleParticleManager", "UpdateMonitoredVehicles", nameof(PruneDestroyedVehicles), Type.EmptyTypes);
                    }
                    catch (Exception ex)
                    {
                        Logger.LogError($"Could not start Bot receiver: {ex.Message}");
                    }
                }

                var menuPlay = AccessTools.DeclaredMethod(typeof(InstantActionConfigMenu), "StartGame", Type.EmptyTypes);
                harmony.Patch(menuPlay,
                    prefix: new HarmonyMethod(typeof(BotDiagnosticsPlugin), nameof(BeginInstantActionPlay)),
                    finalizer: new HarmonyMethod(typeof(BotDiagnosticsPlugin), nameof(EndInstantActionPlay)));
                Patch("GameManager", "StartLevel", nameof(InterceptInstantActionPlay),
                    new[] { typeof(MapEntryData), typeof(GameModeParameters) });
                Patch("GameManager", "OnExitGameScene", nameof(NotifyLobbyExit), Type.EmptyTypes);
                if (!string.IsNullOrWhiteSpace(playerPeer))
                {
                    try
                    {
                        playerLink = new PlayerPositionLink(playerPeer, playerPort, isClient: skipDefaultBots, Logger,
                            receiver?.RemoteVehicles, receiver?.Scoreboard);
                        if (!skipDefaultBots)
                        {
                            Patch("Actor", "Damage", nameof(LogHostDamage), new[] { typeof(DamageInfo) }, postfix: true);
                            Patch("Actor", "Die", nameof(ObserveHostDeath), new[] { typeof(DamageInfo), typeof(bool) });
                            Patch("Weapon", "SpawnProjectile", nameof(UseLinkedMuzzle),
                                new[] { typeof(Vector3), typeof(Vector3), typeof(bool) });
                            Patch("Projectile", "OnKillCreditChange", nameof(ClassifyLinkedProjectile),
                                Type.EmptyTypes, postfix: true);
                            Patch("AiActorController", "CarInput", nameof(LinkedGroundInput), Type.EmptyTypes);
                            Patch("AiActorController", "BoatInput", nameof(LinkedGroundInput), Type.EmptyTypes);
                            Patch("AiActorController", "HelicopterInput", nameof(LinkedAircraftInput), Type.EmptyTypes);
                            Patch("AiActorController", "AirplaneInput", nameof(LinkedAircraftInput), Type.EmptyTypes);
                            hostPlayerLink = playerLink;
                        }
                        else
                        {
                            clientPlayerLink = playerLink;
                            Patch("FpsActorController", "CallToSquad", nameof(ForwardSquadRecruit), Type.EmptyTypes, postfix: true);
                            Patch("FpsActorController", "SquadOrderRegroup", nameof(ForwardSquadRegroup), Type.EmptyTypes, postfix: true);
                            Patch("Squad", "PlayerOrderMoveTo", nameof(ForwardSquadMove), new[] { typeof(Vector3) });
                            Patch("Squad", "Update", nameof(AllowLocalSquadUpdate), Type.EmptyTypes);
                            Patch("FpsActorController", "SquadOrderEnterVehicle", nameof(ForwardSquadEnterVehicle), new[] { typeof(Vehicle) });
                            Patch("FpsActorController", "SquadOrderExitVehicle", nameof(ForwardSquadExitVehicle), new[] { typeof(Vehicle) });
                            Patch("Actor", "CenterPosition", nameof(UseSquadIdentityPosition), Type.EmptyTypes);
                            harmony.Patch(AccessTools.DeclaredMethod(typeof(Actor), "ResupplyHealth"),
                                prefix: new HarmonyMethod(typeof(BotDiagnosticsPlugin), nameof(CaptureHealthBeforeResupply)),
                                postfix: new HarmonyMethod(typeof(BotDiagnosticsPlugin), nameof(RecordLocalHealing)));
                            Patch("LoadoutUi", "OnDeployClick", nameof(ConfirmClientDeployment), Type.EmptyTypes);
                            Patch("BattleMode", "DrainTicket", nameof(AllowLocalMatchScoring), new[] { typeof(int) });
                            Patch("PointMatch", "AddScore", nameof(AllowLocalMatchScoring), new[] { typeof(int), typeof(int) });
                            InstallDominationHooks();
                            Patch("VictoryUi", "EndGame", nameof(AllowLocalVictory), new[] { typeof(int), typeof(bool) });
                            Patch("Actor", "SpawnAt", nameof(AllowClientActorSpawn),
                                new[] { typeof(Vector3), typeof(Quaternion), typeof(WeaponManager.LoadoutSet) });
                            var vehicleDamage = AccessTools.DeclaredMethod(typeof(Vehicle), "Damage", new[] { typeof(DamageInfo) });
                            harmony.Patch(vehicleDamage,
                                prefix: new HarmonyMethod(typeof(BotDiagnosticsPlugin), nameof(CaptureLocalVehicleHealth)),
                                postfix: new HarmonyMethod(typeof(BotDiagnosticsPlugin), nameof(ShareLocalVehicleDamage)));
                        }
                    }
                    catch (Exception ex)
                    {
                        playerLink?.Dispose();
                        playerLink = null;
                        Logger.LogError($"Could not start the player position test: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                harmony.UnpatchSelf();
                Logger.LogError($"Could not attach Bot diagnostics: {ex}");
                enabled = false;
            }
        }

        private void Patch(string typeName, string methodName, string patchMethodName, Type[] arguments, bool postfix = false)
        {
            var type = AccessTools.TypeByName(typeName) ?? throw new TypeLoadException(typeName);
            var target = AccessTools.DeclaredMethod(type, methodName, arguments)
                ?? throw new MissingMethodException(typeName, methodName);
            var patch = new HarmonyMethod(typeof(BotDiagnosticsPlugin), patchMethodName);
            if (postfix)
                harmony.Patch(target, postfix: patch);
            else
                harmony.Patch(target, prefix: patch);
        }

        private void InstallCombatHooks()
        {
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Medipack), "Resupply"),
                prefix: new HarmonyMethod(typeof(BotDiagnosticsPlugin), nameof(BeginBotMedipackPulse)),
                finalizer: new HarmonyMethod(typeof(BotDiagnosticsPlugin), nameof(EndBotMedipackPulse)));
            Patch("Ammobox", "Resupply", nameof(ObserveAmmoPulse), Type.EmptyTypes, postfix: true);
            Patch("Actor", "ResupplyHealth", nameof(AllowHostPackHealing), Type.EmptyTypes);
            foreach (string emote in new[] { "EmoteChat", "EmoteThrow", "EmoteToss", "EmoteHail", "EmoteRegroup", "EmoteMove", "EmoteHalt" })
                Patch("Actor", emote, nameof(ObserveActorEmote), Type.EmptyTypes, postfix: true);
            Patch("ProjectilePoolManager", "InstantiateProjectile", nameof(ObserveProjectileAllocated),
                new[] { typeof(GameObject), typeof(Vector3), typeof(Quaternion) }, postfix: true);
            Patch("ProjectilePoolManager", "CleanupProjectile", nameof(ObserveProjectileEnded), new[] { typeof(Projectile) });
            Patch("Projectile", "StartTravelling", nameof(ObserveProjectileLaunched), Type.EmptyTypes, postfix: true);
            Patch("Weapon", "SpawnProjectile", nameof(ObserveThrowableSpawned),
                new[] { typeof(Vector3), typeof(Vector3), typeof(bool) }, postfix: true);
            Patch("Projectile", "SpawnDecal", nameof(ObserveProjectileDecal), new[] { typeof(RaycastHit) }, postfix: true);
            Patch("GrenadeProjectile", "StartTravelling", nameof(ObserveProjectileLaunched), Type.EmptyTypes, postfix: true);
            Patch("ExplodingProjectile", "Explode", nameof(ObserveProjectileExplosion), new[] { typeof(Vector3), typeof(Vector3) });
            Patch("GrenadeProjectile", "Explode", nameof(ObserveGrenadeExplosion), Type.EmptyTypes);
            harmony.Patch(AccessTools.DeclaredMethod(typeof(GrenadeProjectile), "Explode"),
                prefix: new HarmonyMethod(typeof(BotDiagnosticsPlugin), nameof(BeginGrenadeDecals)),
                finalizer: new HarmonyMethod(typeof(BotDiagnosticsPlugin), nameof(EndGrenadeDecals)));
            Patch("DecalManager", "AddDecal", nameof(ObserveGrenadeDecal),
                new[] { typeof(Vector3), typeof(Vector3), typeof(float), typeof(DecalManager.DecalType) }, postfix: true);
            Patch("GrenadeProjectile", "Cleanup", nameof(ObserveGrenadeEnded), Type.EmptyTypes);
            Patch("Vehicle", "Explode", nameof(ObserveVehicleExplosion), Type.EmptyTypes, postfix: true);
            Patch("Weapon", "FireFromMuzzle", nameof(ObserveMuzzle),
                new[] { typeof(int), typeof(Vector3), typeof(bool), typeof(bool) }, postfix: true);
            Patch("Weapon", "PlayFireClip", nameof(ObserveFireClip), Type.EmptyTypes, postfix: true);
            Patch("Weapon", "StartFireLoop", nameof(ObserveFireLoop), Type.EmptyTypes, postfix: true);
            Patch("Weapon", "StopFireLoop", nameof(ObserveStopFireLoop), Type.EmptyTypes, postfix: true);
            Patch("Weapon", "Shoot", nameof(ObserveSingleShot), new[] { typeof(Vector3), typeof(bool) }, postfix: true);
        }

        private void LateUpdate()
        {
            lobby?.Update();
            if (unattendedMatch != null)
                TryStartUnattendedMatch();
            receiver?.Update(sceneSimulatedThisFrame);
            playerLink?.Update(sceneSimulatedThisFrame);
            if (sceneSimulatedThisFrame)
            {
                hostSender?.Update();
                if (unattendedStarted && unattendedMatch != null && unattendedMatch == GameModeBase.activeGameMode)
                    lobby?.MarkHostReady();
            }
            sceneSimulatedThisFrame = false;
            if (!matchUpdatedThisFrame)
                return;

            matchUpdatedThisFrame = false;
            float frameSeconds = Time.unscaledDeltaTime;
            elapsed += frameSeconds;
            maxFrameSeconds = Math.Max(maxFrameSeconds, frameSeconds);
            frames++;
            if (elapsed < 1f)
                return;

            Logger.LogInfo(FormattableString.Invariant(
                $"Bot sample ({elapsed:F2}s) | created={botsCreated} managerUpdates={managerUpdates} sightPasses={sightPasses} aiUpdates={aiUpdates} aiTicks={aiTicks} skippedDefaultBotBatches={skippedDefaultBotBatches} remoteBots={receiver?.Count ?? 0} | frame avg={1000f * elapsed / frames:F2}ms max={1000f * maxFrameSeconds:F2}ms"));

            botsCreated = managerUpdates = sightPasses = aiUpdates = aiTicks = 0;
            skippedDefaultBotBatches = 0;
            frames = 0;
            elapsed = maxFrameSeconds = 0;
        }

        private static void OnHostMatchLoaded()
        {
            GameModeBase mode = GameModeBase.activeGameMode;
            bool lobbyHost = lobby?.HostLaunchInProgress == true;
            unattendedMatch = (mode is PointMatch && autoStartPointMatch) ||
                (lobbyHost && MatchScoreLink.Supported) ? mode : null;
            unattendedStarted = false;
        }

        private static void BeginInstantActionPlay() => inInstantActionPlay = true;

        private static void EndInstantActionPlay() => inInstantActionPlay = false;

        private static bool InterceptInstantActionPlay(MapEntryData __0, GameModeParameters __1) =>
            !inInstantActionPlay || lobby?.InterceptPlay(__0, __1) != false;

        private static void NotifyLobbyExit() => lobby?.LeaveClientMatch();

        private void TryStartUnattendedMatch()
        {
            if (unattendedStarted || unattendedMatch == null || unattendedMatch != GameModeBase.activeGameMode ||
                ActorManager.instance == null || Time.timeScale <= 0f)
                return;

            LoadoutUi loadout = LoadoutUi.instance;
            if (loadout == null)
                return;

            unattendedStarted = true;
            if (!LoadoutAccepted(loadout))
            {
                LoadoutAccepted(loadout) = true;
                unattendedMatch.PlayerAcceptedLoadoutFirstTime();
            }
            Logger.LogInfo($"Unattended {unattendedMatch.GetType().Name} started; PC1 uses an independent actor.");
        }

        private static bool AllowClientSeatEntry(Actor __instance, Seat __0) =>
            __instance != ActorManager.instance?.player || clientPlayerLink?.AllowLocalSeatEntry(__0) != false;

        private static bool ConfirmClientDeployment() => clientPlayerLink?.ConfirmDeployment() != false;
        private static bool AllowLocalMatchScoring() => clientPlayerLink == null;

        private void InstallDominationHooks()
        {
            Patch("DominationMode", "UpdateDomination", nameof(AllowLocalMatchScoring), Type.EmptyTypes);
            Patch("DominationMode", "EndDominationRound", nameof(AllowLocalMatchScoring), new[] { typeof(int) });
            Patch("DominationMode", "StartDominationRoundDelayed", nameof(AllowLocalMatchScoring), Type.EmptyTypes);
        }

        private static bool AllowLocalVictory() =>
            clientPlayerLink == null || !MatchScoreLink.Supported || MatchScoreLink.ApplyingVictory;

        private static bool LinkedGroundInput(AiActorController __instance, ref Vector2 __result)
        {
            if (hostPlayerLink == null || !hostPlayerLink.TryGetDriverInput(__instance, out Vector4 input))
                return true;
            __result = new Vector2(input.x, input.y);
            return false;
        }

        private static bool LinkedAircraftInput(AiActorController __instance, ref Vector4 __result)
        {
            if (hostPlayerLink == null || !hostPlayerLink.TryGetDriverInput(__instance, out Vector4 input))
                return true;
            __result = input;
            return false;
        }

        private static bool AllowClientActorSpawn(Actor __instance) =>
            clientPlayerLink?.MaySpawnLocally(__instance) != false;

        internal static bool IsLinkedRemoteActor(Actor actor) => hostPlayerLink?.OwnsRemoteActor(actor) == true;

        private static void KeepNearbyBotAnimation(Actor __instance)
        {
            if (!__instance.dead && __instance.animator != null &&
                __instance.animator.cullingMode != AnimatorCullingMode.AlwaysAnimate &&
                hostPlayerLink?.NeedsRemoteAnimation(__instance) == true)
                __instance.animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
        }

        private static void PruneDestroyedVehicles(VehicleParticleManager __instance, HashSet<Vehicle> ___monitoredVehicles)
        {
            List<Vehicle> destroyed = null;
            foreach (Vehicle vehicle in ___monitoredVehicles)
                if (vehicle == null)
                    (destroyed ?? (destroyed = new List<Vehicle>())).Add(vehicle);
            if (destroyed == null)
                return;
            foreach (Vehicle vehicle in destroyed)
            {
                if (ReferenceEquals(vehicle, null))
                    ___monitoredVehicles.Remove(vehicle);
                else
                    __instance.DeregisterVehicle(vehicle);
                ActorManager.instance?.vehicles.Remove(vehicle);
            }
        }
        internal static bool IsLinkedSquadMember(Actor actor) => hostPlayerLink?.IsLinkedSquadMember(actor) == true;

        private static bool AllowAutomaticRespawn(Actor __instance, ref bool __result)
        {
            if (!IsLinkedRemoteActor(__instance))
                return true;
            __result = false;
            return false;
        }

        private static bool AllowAiController(AiActorController __instance) =>
            hostPlayerLink?.OwnsRemoteController(__instance) != true;

        private void OnGUI()
        {
            lobby?.Draw();
        }

        private void OnDestroy()
        {
            if (ReferenceEquals(hostPlayerLink, playerLink))
                hostPlayerLink = null;
            if (ReferenceEquals(clientPlayerLink, playerLink))
                clientPlayerLink = null;
            receiver?.Dispose();
            damageReceiver = null;
            lobby?.Dispose();
            lobby = null;
            shotSender = null;
            unattendedMatch = null;
            unattendedStarted = false;
            hostSender?.Dispose();
            playerLink?.Dispose();
            harmony?.UnpatchSelf();
        }

        private static void CountCreation() => botsCreated++;

        private static void LogHostDamage(Actor __instance, DamageInfo __0, bool __result)
        {
            if (__result)
                hostPlayerLink?.LogDamage(__instance, __0);
        }

        private static void ObserveHostDeath(Actor __instance, DamageInfo __0) =>
            hostPlayerLink?.RecordHostDamage(__instance, __0);

        private static void ResolveExposedPassengerHit(Projectile __instance, Ray __0, ref RaycastHit __1)
        {
            Actor player = ActorManager.instance?.player;
            if (player != null && __instance.killCredit == player)
                damageReceiver?.ResolveExposedPassengerHit(__0, ref __1);
        }

        internal static bool SendRemoteBotDamage(int actorIndex, float deathTimestamp, DamageInfo damage) =>
            clientPlayerLink?.SendBotDamage(actorIndex, deathTimestamp, damage) == true;

        internal static bool SendRemoteVehicleDamage(int vehicleId, DamageInfo damage) =>
            clientPlayerLink?.SendVehicleDamage(vehicleId, damage) == true;

        private static void CaptureLocalVehicleHealth(Vehicle __instance, out float __state) => __state = __instance.health;

        private static void ShareLocalVehicleDamage(Vehicle __instance, DamageInfo __0, float __state) =>
            clientPlayerLink?.ShareLocalVehicleDamage(__instance, __0, __state);

        private static void ApplyClientExplosion(ExplosionInfo __0) =>
            damageReceiver?.ApplyExplosion(__0);

        private static bool UseCorpseCenter(Actor __instance, ref Vector3 __result)
        {
            if (!RemoteCorpseIdentity.TryGetCenter(__instance, out Vector3 center))
                return true;
            __result = center;
            return false;
        }

        private static bool UseRemoteVehicleOccupancy(Vehicle __instance, ref bool __result)
        {
            var identity = __instance.GetComponent<RemoteVehicleLockTarget>();
            if (identity == null)
                return true;
            __result = !identity.Occupied;
            return false;
        }

        private static bool RejectHiddenNativeLockTarget(Vehicle __0, ref bool __result)
        {
            if (__0 != null && !__0.dead &&
                (__0.gameObject.activeInHierarchy || __0.GetComponent<RemoteVehicleLockTarget>() != null))
                return true;
            __result = false;
            return false;
        }

        private static void AddRemoteLockTargets(out int __state)
        {
            var vehicles = ActorManager.instance?.vehicles;
            __state = vehicles?.Count ?? -1;
            if (vehicles != null)
                damageReceiver?.RemoteVehicles.AppendLockTargets(vehicles);
        }

        private static void RemoveRemoteLockTargets(int __state)
        {
            var vehicles = ActorManager.instance?.vehicles;
            if (__state >= 0 && vehicles != null && vehicles.Count > __state)
                vehicles.RemoveRange(__state, vehicles.Count - __state);
        }

        private static bool AllowLocalFlagCapture() => damageReceiver?.HasRemoteFlags != true;

        private static bool AllowLocalVehicleBlips(ref bool __result)
        {
            if (damageReceiver?.HasRemoteVehicles != true)
                return true;
            __result = false;
            return false;
        }

        private static void UseLinkedMuzzle(Weapon __instance, ref Vector3 __1)
        {
            if (hostPlayerLink != null)
                hostPlayerLink.ApplyShotOrigin(__instance, ref __1);
        }

        private static void ClassifyLinkedProjectile(Projectile __instance)
        {
            if (IsLinkedRemoteActor(__instance.killCredit))
                __instance.firedByAI = false;
        }

        private static void ObserveProjectileAllocated(GameObject __0, Projectile __result) => shotSender?.Combat.Allocate(__result, __0);
        private static void ObserveProjectileLaunched(Projectile __instance) => shotSender?.Combat.Launch(__instance);
        private static int botMedipackDepth;

        private static void BeginBotMedipackPulse(Medipack __instance, out bool __state)
        {
            __state = HostCombatStream.IsBotSupply(__instance);
            if (__state)
                botMedipackDepth++;
        }

        private static void EndBotMedipackPulse(Medipack __instance, bool __state, Exception __exception)
        {
            if (!__state)
                return;
            botMedipackDepth--;
            if (__exception == null)
                shotSender?.Combat.Supply(__instance);
        }

        private static void ObserveAmmoPulse(Ammobox __instance) => shotSender?.Combat.Supply(__instance);

        private static bool AllowHostPackHealing(Actor __instance) =>
            botMedipackDepth == 0 || !IsLinkedRemoteActor(__instance);
        private static void ObserveActorEmote(Actor __instance, System.Reflection.MethodBase __originalMethod)
        {
            int trigger;
            switch (__originalMethod.Name)
            {
                case "EmoteChat": trigger = Actor.ANIM_PAR_CHAT; break;
                case "EmoteThrow": trigger = Actor.ANIM_PAR_THROW; break;
                case "EmoteToss": trigger = Actor.ANIM_PAR_TOSS; break;
                case "EmoteHail": trigger = Actor.ANIM_PAR_HAIL; break;
                case "EmoteRegroup": trigger = Actor.ANIM_PAR_REGROUP; break;
                case "EmoteMove": trigger = Actor.ANIM_PAR_MOVE; break;
                case "EmoteHalt": trigger = Actor.ANIM_PAR_HALT; break;
                default: return;
            }
            shotSender?.Combat.ActorTrigger(__instance, trigger);
        }
        private static void ObserveThrowableSpawned(Projectile __result)
        {
            if (__result is RigidbodyProjectile || __result is GrenadeProjectile)
                shotSender?.Combat.Launch(__result);
        }

        private static void CaptureHealthBeforeResupply(Actor __instance, out float __state) => __state = __instance.health;

        private static void ForwardSquadRecruit(ref bool __result)
        {
            if (!__result && GameManager.GetMainCamera() is Camera camera)
                __result = clientPlayerLink?.SendSquadCommand(PlayerPositionLink.SquadCommand.Recruit,
                    camera.transform.position, camera.transform.forward) == true;
        }

        private static void ForwardSquadRegroup() =>
            clientPlayerLink?.SendSquadCommand(PlayerPositionLink.SquadCommand.Regroup, Vector3.zero, Vector3.zero);

        private static bool ForwardSquadMove(Squad __instance, Vector3 __0)
        {
            if (damageReceiver?.Scoreboard.IsMirroredSquad(__instance) != true)
                return true;
            clientPlayerLink?.SendSquadCommand(PlayerPositionLink.SquadCommand.Move, __0, Vector3.zero);
            return false;
        }

        private static bool AllowLocalSquadUpdate(Squad __instance) =>
            damageReceiver?.Scoreboard.IsMirroredSquad(__instance) != true;

        private static bool ForwardSquadEnterVehicle(FpsActorController __instance, Vehicle __0) =>
            ForwardSquadVehicle(__instance, __0, PlayerPositionLink.SquadCommand.EnterVehicle);

        private static bool ForwardSquadExitVehicle(FpsActorController __instance, Vehicle __0) =>
            ForwardSquadVehicle(__instance, __0, PlayerPositionLink.SquadCommand.ExitVehicle);

        private static bool ForwardSquadVehicle(FpsActorController player, Vehicle vehicle, PlayerPositionLink.SquadCommand command)
        {
            if (damageReceiver?.Scoreboard.IsMirroredSquad(player.GetSquad()) != true)
                return true;
            clientPlayerLink?.SendSquadVehicleOrder(command, vehicle);
            return false;
        }

        private static bool UseSquadIdentityPosition(Actor __instance, ref Vector3 __result)
        {
            if (damageReceiver?.Scoreboard.IsSquadIdentity(__instance) != true)
                return true;
            __result = __instance.Position() + Vector3.up;
            return false;
        }

        private static void RecordLocalHealing(Actor __instance, bool __result, float __state)
        {
            if (__result)
                clientPlayerLink?.RecordLocalHealing(__instance, __state);
        }
        private static void ObserveProjectileDecal(Projectile __instance, RaycastHit __0) =>
            shotSender?.Combat.Impact(__instance, __0);
        private static void ObserveProjectileEnded(Projectile __0) => shotSender?.Combat.End(__0);
        private static void ObserveProjectileExplosion(ExplodingProjectile __instance, Vector3 __0, Vector3 __1) =>
            shotSender?.Combat.Explosion(__instance, __instance.transform.position, __1);
        private static void ObserveGrenadeExplosion(GrenadeProjectile __instance) =>
            shotSender?.Combat.Explosion(__instance, __instance.transform.position, Vector3.up);
        private static int grenadeDecalDepth;

        private static void BeginGrenadeDecals(GrenadeProjectile __instance, out bool __state)
        {
            __state = HostCombatStream.IsBotProjectile(__instance);
            if (__state)
                grenadeDecalDepth++;
        }

        private static void EndGrenadeDecals(bool __state)
        {
            if (__state)
                grenadeDecalDepth--;
        }

        private static void ObserveGrenadeDecal(Vector3 __0, Vector3 __1, float __2, DecalManager.DecalType __3)
        {
            if (grenadeDecalDepth > 0)
                shotSender?.Combat.NativeDecal(__0, __1, __2, __3);
        }
        private static void ObserveGrenadeEnded(GrenadeProjectile __instance) => shotSender?.Combat.End(__instance);
        private static void ObserveVehicleExplosion(Vehicle __instance) => shotSender?.Combat.VehicleExplosion(__instance);
        private static void ObserveMuzzle(Weapon __instance, int __0) => shotSender?.Combat.Muzzle(__instance, __0);
        private static void ObserveFireClip(Weapon __instance) => shotSender?.Combat.FireClip(__instance, true);
        private static void ObserveFireLoop(Weapon __instance) => shotSender?.Combat.FireLoop(__instance);
        private static void ObserveStopFireLoop(Weapon __instance) => shotSender?.Combat.StopFireLoop(__instance);
        private static void ObserveSingleShot(Weapon __instance, bool __result)
        {
            if (__result && __instance.configuration != null && !__instance.configuration.auto &&
                (__instance.audioMode != Weapon.AudioMode.OneShot || __instance.fireClips == null || __instance.fireClips.Length == 0))
                shotSender?.Combat.FireClip(__instance, false);
        }

        private static void SendVehicleDestroyed(Vehicle __0) => shotSender?.RecordVehicleDestroyed(__0);

        private static void CountManagerUpdate()
        {
            managerUpdates++;
            matchUpdatedThisFrame = true;
        }
        private static void CountSightPass()
        {
            sightPasses++;
            sceneSimulatedThisFrame = true;
        }
        private static bool CountAiUpdate(AiActorController __instance)
        {
            if (!AllowAiController(__instance))
                return false;
            aiUpdates++;
            return true;
        }
        private static bool CountAiTick(AiActorController __instance)
        {
            if (!AllowAiController(__instance))
                return false;
            aiTicks++;
            return true;
        }

        private static bool SkipDefaultBotBatch()
        {
            skippedDefaultBotBatches++;
            return false;
        }
    }
}



