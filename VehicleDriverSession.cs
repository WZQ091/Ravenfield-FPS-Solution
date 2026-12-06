using System;
using System.Collections;
using System.IO;
using System.Net;
using System.Net.Sockets;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace Ravenfield.BotDiagnostics
{
    internal sealed class VehicleDriverSession
    {
        private const uint Command = 0x31434656;
        private const uint Motion = 0x32494656;
        private const uint State = 0x32534656;
        private const byte Ground = 1, HelicopterType = 2, Plane = 3, Rejected = 255;
        private static readonly Action<Seat, bool> SetSeatHudVisibility =
            AccessTools.MethodDelegate<Action<Seat, bool>>(AccessTools.DeclaredMethod(typeof(Seat),
                "SetHUDVisibility", new[] { typeof(bool) }));
        private readonly UdpClient socket;
        private readonly IPEndPoint server;
        private readonly VehicleVisualLink visuals;
        private readonly ManualLogSource log;
        private readonly byte[] buffer = new byte[80];
        private readonly BinaryWriter writer;
        private uint nextCommand;
        private uint pendingCommand;
        private bool commandPending;
        private int pendingVehicle;
        private bool pendingExit;
        private float nextCommandAt;
        private float commandExpires;
        private uint nextInput;
        private float nextInputAt;
        private int clientVehicle;
        private Vehicle localVehicle;
        private bool enteringGrantedSeat;
        private uint clientDriverCommand;
        private float lastDriverStateAt;
        private bool hasHostCommand;
        private uint hostCommand;
        private uint hostInputSequence;
        private bool hasHostInput;
        private Vehicle hostVehicle;
        private int hostVehicleId;
        private byte hostType;
        private bool originalKinematic;
        private Vector3 lastVelocity;
        private Vector3 lastAngularVelocity;
        private float lastInputAt;
        private float nextStateAt;
        private float releaseUntil;
        private Vector3 releasePosition;

        public VehicleDriverSession(UdpClient socket, IPEndPoint server, VehicleVisualLink visuals, ManualLogSource log)
        {
            this.socket = socket;
            this.server = server;
            this.visuals = visuals;
            this.log = log;
            writer = new BinaryWriter(new MemoryStream(buffer));
        }

        public bool ClientDriving => clientVehicle != 0;
        public bool HostDriving => hostVehicleId != 0;
        internal bool AllowLocalSeatEntry(Seat seat) =>
            enteringGrantedSeat || seat == null || visuals?.IsManagedLocalVehicle(seat.vehicle) != true;
        public int NativeVehicleId(Vehicle vehicle) => vehicle != null && localVehicle == vehicle ? clientVehicle : 0;
        public string ClientNotice { get; private set; }
        public float NoticeUntil { get; private set; }

        public void UpdateClient(Actor player, uint life, float now, bool connected)
        {
            if (visuals == null || !connected || life == 0 || player == null || player.dead)
            {
                if (ClientDriving || commandPending)
                    Reset(player);
                return;
            }

            bool controls = Time.timeScale > 0f && !LoadoutUi.IsOpen();
            bool leftNativeSeat = ClientDriving && (localVehicle == null || player.seat == null ||
                player.seat.vehicle != localVehicle);
            if (!commandPending && (leftNativeSeat ||
                (controls && !ClientDriving && !player.IsSeated() && SteelInput.GetButtonDown(SteelInput.KeyBinds.Use))))
            {
                int id = ClientDriving ? clientVehicle : visuals.FindNearbyVehicle(player.Position(), player.team);
                if (id != 0)
                {
                    commandPending = true;
                    pendingCommand = nextCommand++;
                    pendingVehicle = id;
                    pendingExit = ClientDriving;
                    nextCommandAt = now;
                    commandExpires = now + 4f;
                }
            }
            if (commandPending && now >= commandExpires)
                commandPending = false;
            if (commandPending && now >= nextCommandAt)
            {
                nextCommandAt = now + 0.2f;
                Header(Command, pendingCommand, life);
                writer.Write(pendingVehicle);
                writer.Write(pendingExit ? (byte)1 : (byte)0);
                socket.Send(buffer, 17, server);
            }
            if (!ClientDriving)
                return;
            if (now - lastDriverStateAt > 6f)
            {
                Reset(player);
                ClientNotice = "Lost host vehicle state.";
                NoticeUntil = now + 2f;
                return;
            }

            if (now < nextInputAt || localVehicle == null)
                return;
            nextInputAt = now + 0.05f;
            Header(Motion, nextInput++, life);
            writer.Write(clientVehicle);
            WriteMotion(localVehicle, localVehicle.rigidbody != null ? localVehicle.rigidbody.velocity : Vector3.zero,
                localVehicle.rigidbody != null ? localVehicle.rigidbody.angularVelocity : Vector3.zero);
            socket.Send(buffer, 72, server);
        }

        public bool ReceiveClient(Actor player, byte[] packet, float now)
        {
            if (BitConverter.ToUInt32(packet, 0) != State || packet.Length != 77)
                return false;
            if (player == null || player.dead)
                return true;
            uint sequence = BitConverter.ToUInt32(packet, 4);
            int id = BitConverter.ToInt32(packet, 12);
            byte type = packet[16];
            var position = ReadPosition(packet, 17);
            if (!(position.sqrMagnitude <= 1e10f))
                return true;
            bool currentCommand = commandPending && sequence == pendingCommand;
            if (currentCommand && type == Rejected)
            {
                commandPending = false;
                ClientNotice = "Driver seat unavailable.";
                NoticeUntil = now + 2f;
                return true;
            }
            if (currentCommand && !pendingExit && id == pendingVehicle && type >= Ground && type <= Plane)
            {
                Quaternion rotation = ReadRotation(packet, 29);
                Vector3 velocity = ReadPosition(packet, 45);
                Vector3 angularVelocity = ReadPosition(packet, 57);
                float health = BitConverter.ToSingle(packet, 73);
                if (!ValidMotion(position, rotation, velocity, angularVelocity) ||
                    !(health > 0f && health <= 1000000f))
                    return true;
                localVehicle = visuals?.TakeNativeVehicle(id, position, rotation, velocity, angularVelocity, health);
                float power = BitConverter.ToSingle(packet, 69);
                if (localVehicle?.engine != null && power >= 0f && power <= 1f)
                    localVehicle.engine.power = power;
                Seat driver = localVehicle?.seats?.Find(seat => seat != null && seat.IsDriverSeat());
                if (driver == null || !EnterGrantedSeat(player, driver))
                {
                    if (localVehicle != null && player.seat != null && player.seat.vehicle == localVehicle)
                        player.LeaveSeat(false);
                    visuals?.ReleaseNativeVehicle(id);
                    localVehicle = null;
                    pendingCommand = nextCommand++;
                    pendingExit = true;
                    nextCommandAt = now;
                    commandExpires = now + 4f;
                    ClientNotice = "This vehicle has no usable local driver seat.";
                    NoticeUntil = now + 3f;
                    return true;
                }
                clientVehicle = id;
                if (visuals.IsFixedTurret(id) && driver.hud != null && player.controller is FpsActorController fps)
                    player.StartCoroutine(RefreshSeatHud(player, driver, fps));
                clientDriverCommand = sequence;
                lastDriverStateAt = now;
                commandPending = false;
            }
            else if (ClientDriving && id == clientVehicle && type >= Ground && type <= Plane && sequence == clientDriverCommand)
            {
                lastDriverStateAt = now;
                float health = BitConverter.ToSingle(packet, 73);
                if (localVehicle != null && !localVehicle.dead && health >= 0f)
                    localVehicle.health = Mathf.Min(localVehicle.health, health);
            }
            else if (id == 0 && type == 0 &&
                ((currentCommand && pendingExit) ||
                    (ClientDriving && !commandPending && unchecked((int)(sequence - clientDriverCommand)) >= 0)))
            {
                commandPending = false;
                ReleaseClientVehicle(player);
            }
            return true;
        }

        private bool EnterGrantedSeat(Actor player, Seat driver)
        {
            enteringGrantedSeat = true;
            try { return player.EnterSeat(driver, false, true); }
            finally { enteringGrantedSeat = false; }
        }

        private static IEnumerator RefreshSeatHud(Actor player, Seat seat, FpsActorController controller)
        {
            yield return null;
            if (player == null || seat == null || controller == null || player.seat != seat || seat.hud == null)
                yield break;
            seat.hud.SetActive(true);
            SetSeatHudVisibility(seat, controller.cameraRenderOptions.renderHUD);
        }

        public bool ReceiveHost(ActorManager manager, Actor player, byte[] packet, IPEndPoint sender,
            IPEndPoint active, uint life, float now, out bool activity)
        {
            activity = false;
            uint kind = BitConverter.ToUInt32(packet, 0);
            if (kind != Command && kind != Motion)
                return false;
            if (packet.Length != (kind == Motion ? 72 : 17) || player == null || player.dead ||
                life == 0 || !sender.Equals(active) || BitConverter.ToUInt32(packet, 8) != life)
                return true;
            uint sequence = BitConverter.ToUInt32(packet, 4);
            int id = BitConverter.ToInt32(packet, 12);
            if (kind == Motion)
            {
                if (!IsActualDriver(player) || hostVehicle.GetInstanceID() != id ||
                    (hasHostInput && unchecked((int)(sequence - hostInputSequence)) <= 0))
                    return true;
                Vector3 position = ReadPosition(packet, 16);
                Quaternion rotation = ReadRotation(packet, 28);
                Vector3 velocity = ReadPosition(packet, 44);
                Vector3 angularVelocity = ReadPosition(packet, 56);
                float enginePower = BitConverter.ToSingle(packet, 68);
                if (!ValidMotion(position, rotation, velocity, angularVelocity) ||
                    !(enginePower >= 0f && enginePower <= 1f))
                    return true;
                hasHostInput = true;
                hostInputSequence = sequence;
                hostVehicle.transform.SetPositionAndRotation(position, rotation);
                if (hostVehicle.rigidbody != null)
                {
                    hostVehicle.rigidbody.position = position;
                    hostVehicle.rigidbody.rotation = rotation;
                }
                lastVelocity = velocity;
                lastAngularVelocity = angularVelocity;
                if (hostVehicle.engine != null)
                    hostVehicle.engine.power = enginePower;
                lastInputAt = now;
                activity = true;
                return true;
            }
            if (packet[16] > 1 || (hasHostCommand && unchecked((int)(sequence - hostCommand)) < 0))
                return true;
            if (!hasHostCommand || sequence != hostCommand)
            {
                hasHostCommand = true;
                hostCommand = sequence;
                if (packet[16] == 1 && IsActualDriver(player) && hostVehicle.GetInstanceID() == id)
                {
                    player.LeaveSeat(false);
                    RecordExit(player, now);
                }
                else if (packet[16] == 0 && !player.IsSeated() && TryEnter(manager, player, id))
                {
                    lastInputAt = now;
                    activity = true;
                }
                else
                {
                    SendState(sender, life, 0, Rejected, player.Position());
                    return true;
                }
            }
            if (IsActualDriver(player))
                SendState(sender, life, hostVehicle.GetInstanceID(), hostType, player.transform.position);
            else if (releaseUntil > now)
                SendState(sender, life, 0, 0, releasePosition);
            else
                SendState(sender, life, 0, Rejected, player.Position());
            return true;
        }

        private bool TryEnter(ActorManager manager, Actor player, int id)
        {
            if (manager?.vehicles == null || id == 0)
                return false;
            foreach (Vehicle vehicle in manager.vehicles)
            {
                if (vehicle == null || vehicle.GetInstanceID() != id || vehicle.dead ||
                    (vehicle.ownerTeam >= 0 && vehicle.ownerTeam != player.team))
                    continue;
                if ((vehicle.transform.position - player.Position()).sqrMagnitude > 100f || vehicle.seats == null)
                    return false;
                foreach (Seat seat in vehicle.seats)
                {
                    if (seat == null || !seat.IsDriverSeat() ||
                        (seat.occupant != null && (!seat.occupant.aiControlled || seat.occupant.team != player.team)))
                        continue;
                    if (!player.EnterSeat(seat, kickOutOccupant: true, ignoreLock: true))
                        return false;
                    hostVehicle = vehicle;
                    hostVehicleId = id;
                    hostType = vehicle is Helicopter ? HelicopterType : vehicle is Airplane ? Plane : Ground;
                    hasHostInput = false;
                    if (vehicle.rigidbody != null)
                    {
                        originalKinematic = vehicle.rigidbody.isKinematic;
                        lastVelocity = vehicle.rigidbody.velocity;
                        lastAngularVelocity = vehicle.rigidbody.angularVelocity;
                        vehicle.rigidbody.isKinematic = true;
                    }
                    releaseUntil = 0f;
                    log.LogInfo($"PC1 entered host driver seat | vehicle={vehicle.name} | id={id}");
                    return true;
                }
            }
            return false;
        }

        public void UpdateHost(Actor player, IPEndPoint endpoint, uint life, float now)
        {
            if (player == null || endpoint == null || life == 0)
                return;
            if (HostDriving && (!IsActualDriver(player) || now - lastInputAt > 5f))
            {
                if (IsActualDriver(player))
                    player.LeaveSeat(false);
                RecordExit(player, now);
            }
            if (now < nextStateAt)
                return;
            nextStateAt = now + 0.15f;
            if (IsActualDriver(player))
                SendState(endpoint, life, hostVehicle.GetInstanceID(), hostType, player.transform.position);
            else if (releaseUntil > now)
                SendState(endpoint, life, 0, 0, releasePosition);
        }

        private bool IsActualDriver(Actor player) => hostVehicle != null && player != null && !player.dead &&
            player.seat != null && player.seat.vehicle == hostVehicle && player.seat.IsDriverSeat();

        private void RecordExit(Actor player, float now)
        {
            RestoreHostPhysics();
            hostVehicle = null;
            hostVehicleId = 0;
            releasePosition = player.transform.position;
            releaseUntil = now + 3f;
            log.LogInfo($"PC1 left host driver seat | position={releasePosition}");
        }

        public void Reset(Actor player)
        {
            ReleaseClientVehicle(player);
            commandPending = false;
            hasHostCommand = hasHostInput = false;
            RestoreHostPhysics();
            hostVehicle = null;
            hostVehicleId = 0;
            releaseUntil = 0f;
        }

        private void SendState(IPEndPoint recipient, uint life, int id, byte type, Vector3 position)
        {
            Header(State, hostCommand, life);
            writer.Write(id);
            writer.Write(type);
            if (id != 0 && hostVehicle != null)
                WriteMotion(hostVehicle, lastVelocity, lastAngularVelocity);
            else
            {
                WriteVector(position);
                Array.Clear(buffer, 29, 44);
                writer.BaseStream.Position = 73;
            }
            writer.Write(hostVehicle != null ? hostVehicle.health : 0f);
            socket.Send(buffer, 77, recipient);
        }

        private void ReleaseClientVehicle(Actor player)
        {
            if (localVehicle != null && player != null && player.seat != null && player.seat.vehicle == localVehicle)
                player.LeaveSeat(false);
            if (clientVehicle != 0)
                visuals?.ReleaseNativeVehicle(clientVehicle);
            clientVehicle = 0;
            localVehicle = null;
        }

        private void RestoreHostPhysics()
        {
            Rigidbody body = hostVehicle != null ? hostVehicle.rigidbody : null;
            if (body == null)
                return;
            body.isKinematic = originalKinematic;
            if (!originalKinematic)
            {
                body.velocity = lastVelocity;
                body.angularVelocity = lastAngularVelocity;
            }
        }

        private void WriteMotion(Vehicle vehicle, Vector3 velocity, Vector3 angularVelocity)
        {
            WriteVector(vehicle.transform.position);
            Quaternion rotation = vehicle.transform.rotation;
            writer.Write(rotation.x);
            writer.Write(rotation.y);
            writer.Write(rotation.z);
            writer.Write(rotation.w);
            WriteVector(velocity);
            WriteVector(angularVelocity);
            writer.Write(vehicle.engine != null ? Mathf.Clamp01(vehicle.engine.power) : 0f);
        }

        private void WriteVector(Vector3 value)
        {
            writer.Write(value.x);
            writer.Write(value.y);
            writer.Write(value.z);
        }

        private static Quaternion ReadRotation(byte[] packet, int offset) => new Quaternion(
            BitConverter.ToSingle(packet, offset), BitConverter.ToSingle(packet, offset + 4),
            BitConverter.ToSingle(packet, offset + 8), BitConverter.ToSingle(packet, offset + 12));

        private static bool ValidMotion(Vector3 position, Quaternion rotation, Vector3 velocity, Vector3 angularVelocity)
        {
            float q = Quaternion.Dot(rotation, rotation);
            return position.sqrMagnitude <= 1e10f && q >= 0.95f && q <= 1.05f &&
                velocity.sqrMagnitude <= 160000f && angularVelocity.sqrMagnitude <= 160000f;
        }

        private void Header(uint magic, uint sequence, uint life)
        {
            writer.BaseStream.Position = 0;
            writer.Write(magic);
            writer.Write(sequence);
            writer.Write(life);
        }

        private static Vector3 ReadPosition(byte[] packet, int offset) => new Vector3(BitConverter.ToSingle(packet, offset),
            BitConverter.ToSingle(packet, offset + 4), BitConverter.ToSingle(packet, offset + 8));
    }
}

