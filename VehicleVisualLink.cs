using System;
using System.Collections.Generic;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Ravenfield.BotDiagnostics
{
    internal sealed class VehicleVisualLink
    {
        internal const uint Magic = 0x37564652; // RFV7
        internal const int HeaderBytes = 9;
        internal const int RecordBytes = 77;
        internal const int BatchSize = 13;
        private const float NativeWreckLifetime = 24f;
        internal const int PacketBytes = HeaderBytes + RecordBytes * BatchSize;

        private readonly Dictionary<int, Visual> active = new Dictionary<int, Visual>();
        private readonly Dictionary<uint, Vehicle> sources = new Dictionary<uint, Vehicle>();
        private readonly Dictionary<uint, float> retryAt = new Dictionary<uint, float>();
        private readonly List<int> expired = new List<int>();
        private readonly HashSet<Vehicle> suppressed = new HashSet<Vehicle>();
        private readonly HashSet<int> destroyedIds = new HashSet<int>();
        private readonly Dictionary<int, uint> lastVehicleSequence = new Dictionary<int, uint>();
        private readonly HashSet<int> nativeWreckIds = new HashSet<int>();
        public bool HasNativeWreck(int id) => nativeWreckIds.Contains(id);
        internal bool HasDestroyedVehicle(int id) => destroyedIds.Contains(id);
        internal Vector3 ExplosionPosition(int id, Vector3 networkPosition) =>
            active.TryGetValue(id, out Visual visual) && visual.Transform != null
                ? (visual.DrivenLocally && visual.LocalVehicle != null ? visual.LocalVehicle.transform : visual.Transform).position
                : networkPosition;
        private float lastSnapshot = float.NegativeInfinity;
        public bool HasSnapshot => Time.realtimeSinceStartup - lastSnapshot < 2f;

        internal void AppendLockTargets(List<Vehicle> list)
        {
            foreach (Visual visual in active.Values)
            {
                if (visual.DrivenLocally || visual.WreckUntil > 0f || visual.Transform == null || visual.Source == null)
                    continue;
                if (visual.LockTarget == null)
                {
                    var identity = new GameObject("Remote native lock target");
                    identity.SetActive(false);
                    identity.transform.SetParent(visual.Transform, false);
                    visual.LockTarget = identity.AddComponent<Vehicle>();
                    visual.LockTarget.targetType = visual.Source.targetType;
                    var lockPoint = new GameObject("Lock point").transform;
                    lockPoint.SetParent(identity.transform, false);
                    if (visual.Source.targetLockPoint != null)
                        lockPoint.localPosition = visual.Source.transform.InverseTransformPoint(visual.Source.targetLockPoint.position);
                    visual.LockTarget.targetLockPoint = lockPoint;
                    identity.AddComponent<RemoteVehicleLockTarget>();
                }
                visual.LockTarget.ownerTeam = visual.Team;
                visual.LockTarget.GetComponent<RemoteVehicleLockTarget>().Occupied = visual.Occupied;
                list.Add(visual.LockTarget);
            }
        }
        internal bool IsFixedTurret(int id) => active.TryGetValue(id, out Visual visual) && visual.FixedTurret;
        internal bool IsControlledLocally(int id) => active.TryGetValue(id, out Visual visual) && visual.DrivenLocally;

        internal static bool TryGetNativeTurretPivots(MountedWeapon weapon, out Transform bearing, out Transform pitch)
        {
            if (weapon is MountedStabilizedTurret stabilized)
            {
                bearing = stabilized.bearingTransform;
                pitch = stabilized.pitchTransform;
            }
            else if (weapon is MountedTurret turret)
            {
                bearing = turret.bearingTransform;
                pitch = turret.pitchTransform;
            }
            else
                bearing = pitch = null;
            return bearing != null && pitch != null;
        }

        internal Vehicle TakeNativeVehicle(int id, Vector3 position, Quaternion rotation, Vector3 velocity,
            Vector3 angularVelocity, float health)
        {
            if (!active.TryGetValue(id, out Visual visual) || visual.WreckUntil > 0f)
                return null;
            if (visual.DrivenLocally)
                return visual.LocalVehicle;

            if (visual.Source != null)
                MatchLocalVehicle(visual, ModelKey(visual.Source));
            Vehicle local = visual.LocalVehicle;
            if ((local == null || local.dead) && visual.Source != null && !visual.Source.dead &&
                (visual.FixedTurret || !visual.Source.gameObject.scene.IsValid()))
            {
                local = Object.Instantiate(visual.Source, position, rotation);
                local.spawner = null;
                visual.LocalVehicle = local;
                visual.OwnsLocalInstance = true;
            }
            if (local == null || local.dead || !local.IsEmpty())
                return null;

            visual.DrivenLocally = true;
            visual.Transform.gameObject.SetActive(false);
            local.transform.SetPositionAndRotation(position, rotation);
            local.gameObject.SetActive(true);
            if (local.rigidbody != null && !local.rigidbody.isKinematic)
            {
                local.rigidbody.position = position;
                local.rigidbody.rotation = rotation;
                local.rigidbody.velocity = velocity;
                local.rigidbody.angularVelocity = angularVelocity;
            }
            local.health = Mathf.Clamp(health, 0f, local.maxHealth);
            local.ownerTeam = visual.Team;
            return local;
        }

        internal void ReleaseNativeVehicle(int id)
        {
            if (!active.TryGetValue(id, out Visual visual) || !visual.DrivenLocally)
                return;
            visual.DrivenLocally = false;
            if (visual.NativeWreck)
                return;
            if (visual.LocalVehicle != null && visual.Transform != null)
                visual.Transform.SetPositionAndRotation(visual.LocalVehicle.transform.position, visual.LocalVehicle.transform.rotation);
            if (visual.LocalVehicle != null)
            {
                if (visual.OwnsLocalInstance)
                {
                    DestroyNativeCopy(visual);
                    visual.OwnsLocalInstance = false;
                }
                else
                    visual.LocalVehicle.gameObject.SetActive(false);
            }
            if (visual.Transform != null)
                visual.Transform.gameObject.SetActive(true);
        }

        public bool TryGetModel(int id, out Transform model)
        {
            if (active.TryGetValue(id, out Visual visual) && visual.WreckUntil <= 0f && visual.Transform != null)
            {
                model = visual.Transform;
                return true;
            }
            model = null;
            return false;
        }

        internal bool TryGetSeatPose(int id, int seatIndex, out Vector3 position, out Quaternion rotation)
        {
            position = Vector3.zero;
            rotation = Quaternion.identity;
            if (!active.TryGetValue(id, out Visual visual) || visual.WreckUntil > 0f || seatIndex < 0)
                return false;
            Vehicle source = visual.DrivenLocally ? visual.LocalVehicle : visual.Source;
            if (source == null || source.seats == null || seatIndex >= source.seats.Count ||
                source.seats[seatIndex] == null || visual.Transform == null)
                return false;
            Transform seat = source.seats[seatIndex].transform;
            if (visual.DrivenLocally)
            {
                position = seat.position;
                rotation = seat.rotation;
            }
            else
            {
                position = visual.Transform.TransformPoint(source.transform.InverseTransformPoint(seat.position));
                rotation = visual.Transform.rotation * Quaternion.Inverse(source.transform.rotation) * seat.rotation;
            }
            return true;
        }

        public int FindNearbyVehicle(Vector3 position, int team)
        {
            int id = 0;
            float best = 64f;
            foreach (var entry in active)
            {
                Visual visual = entry.Value;
                if (visual.Transform == null || visual.WreckUntil > 0f || (visual.Team >= 0 && visual.Team != team))
                    continue;
                float distance = (visual.Transform.position - position).sqrMagnitude;
                if (distance < best)
                {
                    best = distance;
                    id = entry.Key;
                }
            }
            return id;
        }

        internal static uint ModelKey(Vehicle vehicle)
        {
            uint hash = 2166136261;
            string name = string.IsNullOrEmpty(vehicle.name) ? vehicle.gameObject.name : vehicle.name;
            if (name.EndsWith("(Clone)", StringComparison.Ordinal))
                name = name.Substring(0, name.Length - 7);
            foreach (char character in name)
                hash = unchecked((hash ^ character) * 16777619);
            return hash;
        }

        public void Receive(byte[] packet, Transform parent, float now)
        {
            int count = packet[4];
            if (count > BatchSize || packet.Length != HeaderBytes + count * RecordBytes)
                return;
            lastSnapshot = now;
            uint sequence = BitConverter.ToUInt32(packet, 5);

            for (int i = 0; i < count; i++)
            {
                int offset = HeaderBytes + i * RecordBytes;
                int id = BitConverter.ToInt32(packet, offset);
                uint key = BitConverter.ToUInt32(packet, offset + 4);
                byte state = packet[offset + 8];
                bool dead = (state & 1) != 0;
                bool fixedTurret = (state & 64) != 0;
                int team = ((state >> 2) & 3) - 1;
                var position = new Vector3(BitConverter.ToSingle(packet, offset + 9),
                    BitConverter.ToSingle(packet, offset + 13), BitConverter.ToSingle(packet, offset + 17));
                var rotation = new Quaternion(BitConverter.ToSingle(packet, offset + 21),
                    BitConverter.ToSingle(packet, offset + 25), BitConverter.ToSingle(packet, offset + 29),
                    BitConverter.ToSingle(packet, offset + 33));
                float magnitude = Quaternion.Dot(rotation, rotation);
                var spawnPosition = new Vector3(BitConverter.ToSingle(packet, offset + 37),
                    BitConverter.ToSingle(packet, offset + 41), BitConverter.ToSingle(packet, offset + 45));
                float enginePower = BitConverter.ToSingle(packet, offset + 49);
                if ((state & 0x80) != 0 || team > 1 || !(position.sqrMagnitude <= 1e10f && spawnPosition.sqrMagnitude <= 1e10f &&
                    magnitude >= 0.95f && magnitude <= 1.05f && enginePower >= 0f && enginePower <= 1f))
                    continue;

                if (lastVehicleSequence.TryGetValue(id, out uint previousSequence) &&
                    unchecked((int)(sequence - previousSequence)) <= 0)
                    continue;
                lastVehicleSequence[id] = sequence;
                if (destroyedIds.Contains(id))
                {
                    if (dead)
                        continue;
                    Remove(id);
                    destroyedIds.Remove(id);
                    nativeWreckIds.Remove(id);
                }
                if (!active.TryGetValue(id, out Visual visual))
                {
                    if (active.Count >= 512)
                        continue;
                    Vehicle source = FindSource(key, now);
                    if (source == null)
                        continue;
                    var model = new GameObject("Remote vehicle");
                    model.transform.SetParent(parent, false);
                    model.transform.SetPositionAndRotation(position, rotation);
                    visual = new Visual { Transform = model.transform, Source = source, MapTexture = source.blip, MapScale = source.blipScale };
                    visual.FixedTurret = fixedTurret;
                    visual.HasSpawn = (state & 2) != 0 || fixedTurret;
                    visual.SpawnPosition = fixedTurret ? position : spawnPosition;
                    if (!CopyMeshes(source, visual))
                    {
                        Object.Destroy(model);
                        continue;
                    }
                    visual.DamageTarget = RemoteVehicleDamageTarget.Create(model.transform, source, id);
                    active.Add(id, visual);
                    if (!dead && visual.HasSpawn && (position - visual.SpawnPosition).sqrMagnitude <= 4f)
                    {
                        int oldWreck = 0;
                        foreach (var entry in active)
                            if (entry.Key != id && entry.Value.WreckUntil > 0f && entry.Value.HasSpawn &&
                                (entry.Value.SpawnPosition - visual.SpawnPosition).sqrMagnitude < 1f &&
                                (entry.Value.Position - position).sqrMagnitude < 16f)
                            {
                                oldWreck = entry.Key;
                                break;
                            }
                        if (oldWreck != 0)
                            Remove(oldWreck);
                    }
                }
                if ((!visual.DrivenLocally || visual.OwnsLocalInstance) && visual.HasSpawn &&
                    visual.WreckUntil <= 0f && now >= visual.NextMatchAt)
                {
                    visual.NextMatchAt = now + 0.5f;
                    MatchLocalVehicle(visual, key);
                }
                if (fixedTurret && !visual.DrivenLocally && visual.WreckUntil <= 0f &&
                    visual.LocalVehicle != null && visual.LocalVehicle.gameObject.activeSelf && visual.LocalVehicle.IsEmpty())
                    visual.LocalVehicle.gameObject.SetActive(false);
                if (visual.WreckUntil > 0f)
                    continue;
                visual.Position = position;
                visual.Rotation = rotation;
                if (!dead)
                    visual.Pose.Set(now, position, rotation, 80f);
                visual.EnginePower = enginePower;
                visual.Occupied = (state & 16) != 0;
                visual.Burning = !dead && (state & 32) != 0;
                visual.LastSeen = now;
                if (visual.Team != team)
                    ApplyTeamColor(visual, team);
                if (visual.LockTarget != null)
                {
                    visual.LockTarget.ownerTeam = team;
                    visual.LockTarget.GetComponent<RemoteVehicleLockTarget>().Occupied = visual.Occupied;
                }
                if (dead)
                {
                    // The server death sample can already contain the physics impulse or a
                    // ground-level wreck pose. Start native destruction at the displayed pose.
                    Transform displayed = visual.DrivenLocally && visual.LocalVehicle != null
                        ? visual.LocalVehicle.transform : visual.Transform;
                    Vector3 wreckPosition = displayed.position;
                    Quaternion wreckRotation = displayed.rotation;
                    if (visual.LockTarget != null)
                        visual.LockTarget.dead = true;
                    if (visual.Fire != null)
                        visual.Fire.gameObject.SetActive(false);
                    var velocity = new Vector3(BitConverter.ToSingle(packet, offset + 53),
                        BitConverter.ToSingle(packet, offset + 57), BitConverter.ToSingle(packet, offset + 61));
                    var angularVelocity = new Vector3(BitConverter.ToSingle(packet, offset + 65),
                        BitConverter.ToSingle(packet, offset + 69), BitConverter.ToSingle(packet, offset + 73));
                    if (!(velocity.sqrMagnitude <= 160000f))
                        velocity = Vector3.zero;
                    if (!(angularVelocity.sqrMagnitude <= 160000f))
                        angularVelocity = Vector3.zero;
                    Vehicle wreck = visual.DrivenLocally ? visual.LocalVehicle : null;
                    if (visual.DrivenLocally && wreck == null)
                    {
                        Actor player = ActorManager.instance?.player;
                        if (player != null && player.seat != null && player.seat.vehicle == visual.LocalVehicle)
                            player.LeaveSeat(false);
                        ReleaseNativeVehicle(id);
                    }
                    Vehicle wreckSource = visual.Source;
                    if (visual.FixedTurret && visual.LocalVehicle != null && !visual.LocalVehicle.dead)
                        wreckSource = visual.LocalVehicle;
                    bool createdWreck = wreck == null && wreckSource != null && !wreckSource.dead &&
                        (visual.FixedTurret || !wreckSource.gameObject.scene.IsValid());
                    if (createdWreck)
                    {
                        wreck = Object.Instantiate(wreckSource, wreckPosition, wreckRotation);
                        wreck.spawner = null;
                        wreck.gameObject.SetActive(true);
                    }
                    destroyedIds.Add(id);
                    visual.WreckUntil = now + NativeWreckLifetime;
                    visual.MapBlip.Clear();
                    if (visual.DamageTarget != null)
                        visual.DamageTarget.gameObject.SetActive(false);
                    if (wreck != null)
                    {
                        visual.NativeWreck = true;
                        visual.DrivenLocally = false;
                        nativeWreckIds.Add(id);
                        visual.Transform.gameObject.SetActive(false);
                        if (createdWreck)
                            ActorManager.instance.StartCoroutine(StartNativeWreckAfterRegistration(wreck, velocity, angularVelocity));
                        else
                            StartNativeWreck(wreck, velocity, angularVelocity);
                    }
                    else
                    {
                        visual.Position = wreckPosition;
                        visual.Rotation = wreckRotation;
                        DarkenWreck(visual.Transform);
                    }
                }
            }
        }

        private static System.Collections.IEnumerator StartNativeWreckAfterRegistration(Vehicle wreck,
            Vector3 velocity, Vector3 angularVelocity)
        {
            yield return null;
            StartNativeWreck(wreck, velocity, angularVelocity);
        }

        private static void StartNativeWreck(Vehicle wreck, Vector3 velocity, Vector3 angularVelocity)
        {
            if (wreck == null || wreck.dead)
                return;
            wreck.spawner = null;
            if (wreck.rigidbody != null && !wreck.rigidbody.isKinematic)
            {
                wreck.rigidbody.velocity = velocity;
                wreck.rigidbody.angularVelocity = angularVelocity;
            }
            wreck.health = 0f;
            wreck.Die(new DamageInfo(DamageInfo.DamageSourceType.Scripted, null, null));
        }

        internal Vehicle FeedbackVehicle(int id) =>
            active.TryGetValue(id, out Visual visual) ? visual.LocalVehicle ?? visual.Source : null;

        internal int SquadVehicleId(Vehicle vehicle)
        {
            if (vehicle == null)
                return 0;
            foreach (var entry in active)
                if (entry.Value.WreckUntil <= 0f &&
                    (entry.Value.LocalVehicle == vehicle || entry.Value.LockTarget == vehicle))
                    return entry.Key;
            return FindNearbyVehicle(vehicle.transform.position, ActorManager.instance?.player?.team ?? -1);
        }

        internal void SetTurretPose(int id, uint key, Vector3 bearing, Vector3 pitch)
        {
            if (active.TryGetValue(id, out Visual visual) && visual.Turrets.TryGetValue(key, out TurretVisual turret))
            {
                turret.BearingTarget = Quaternion.Euler(bearing);
                turret.PitchTarget = Quaternion.Euler(pitch);
            }
        }

        internal MountedWeapon FindMountedWeapon(int id, int seat, int slot)
        {
            if (!active.TryGetValue(id, out Visual visual))
                return null;
            return FindMountedWeapon(visual.Source, seat, slot);
        }

        internal MountedWeapon FindMountedAudioWeapon(int id, int seat, int slot)
        {
            if (!active.TryGetValue(id, out Visual visual))
                return null;
            return (visual.FixedTurret ? FindMountedWeapon(visual.LocalVehicle, seat, slot) : null)
                ?? FindMountedWeapon(visual.Source, seat, slot);
        }

        private static MountedWeapon FindMountedWeapon(Vehicle vehicle, int seat, int slot)
        {
            if (vehicle == null || seat < 0 || vehicle.seats == null || seat >= vehicle.seats.Count)
                return null;
            var weapons = vehicle.seats[seat]?.weapons;
            if (weapons == null || slot < 0 || slot >= weapons.Length)
                return null;
            return weapons[slot];
        }

        internal ParticleSystem FindMountedFlash(int id, int seat, int slot, int muzzle)
        {
            var muzzles = FindMountedWeapon(id, seat, slot)?.configuration?.muzzles;
            if (muzzles == null || muzzle < 0 || muzzle >= muzzles.Length || muzzles[muzzle] == null)
                return null;
            var source = muzzles[muzzle];
            return source.GetComponent<ParticleSystem>() ?? source.GetComponentInChildren<ParticleSystem>(true);
        }

        private static void UpdateFire(Visual visual)
        {
            if (visual.DrivenLocally && visual.LocalVehicle != null)
            {
                ParticleSystem fire = visual.LocalVehicle.fireParticles;
                if (fire != null && visual.Burning && !fire.isPlaying)
                    fire.Play();
                else if (fire != null && !visual.Burning && !visual.LocalVehicle.burning && fire.isPlaying)
                    fire.Stop();
                return;
            }

            if (visual.Fire == null && visual.Burning && visual.Source != null && visual.Source.fireParticles != null)
            {
                ParticleSystem source = visual.Source.fireParticles;
                var staging = new GameObject("Inactive vehicle fire");
                staging.SetActive(false);
                staging.transform.SetParent(visual.Transform, false);
                ParticleSystem copy = Object.Instantiate(source, staging.transform, false);
                copy.gameObject.SetActive(false);
                copy.transform.SetParent(visual.Transform, false);
                copy.transform.localPosition = visual.Source.transform.InverseTransformPoint(source.transform.position);
                copy.transform.localRotation = Quaternion.Inverse(visual.Source.transform.rotation) * source.transform.rotation;
                foreach (Component component in copy.GetComponentsInChildren<Component>(true))
                    if (component != null && !(component is Transform) &&
                        !(component is ParticleSystem) && !(component is ParticleSystemRenderer) && !(component is Light))
                        Object.Destroy(component);
                Object.Destroy(staging);
                visual.Fire = copy;
                visual.FireReadyFrame = Time.frameCount + 1;
            }

            if (visual.Fire == null || Time.frameCount < visual.FireReadyFrame ||
                visual.Fire.gameObject.activeSelf == visual.Burning)
                return;
            visual.Fire.gameObject.SetActive(visual.Burning);
            if (visual.Burning)
                visual.Fire.Play();
        }

        private void MatchLocalVehicle(Visual visual, uint key)
        {
            if (!visual.HasSpawn || (visual.DrivenLocally && !visual.OwnsLocalInstance))
                return;
            Vehicle matched = visual.MatchedVehicle;
            if (matched == null || matched.dead)
                visual.MatchedVehicle = matched = FindLocalVehicle(visual, key);
            if (matched == null)
                return;
            if (matched.gameObject.activeSelf && matched.IsEmpty())
            {
                suppressed.Add(matched);
                matched.gameObject.SetActive(false);
            }
            if (!visual.DrivenLocally && !visual.OwnsLocalInstance)
                visual.LocalVehicle = matched;
        }

        internal bool IsManagedLocalVehicle(Vehicle vehicle)
        {
            if (vehicle == null)
                return false;
            foreach (Visual visual in active.Values)
                if (visual.WreckUntil <= 0f && (visual.LocalVehicle == vehicle || visual.MatchedVehicle == vehicle))
                    return true;
            return false;
        }

        private Vehicle FindLocalVehicle(Visual visual, uint key)
        {
            var localVehicles = ActorManager.instance?.vehicles;
            if (localVehicles == null)
                return null;
            foreach (Vehicle vehicle in localVehicles)
            {
                if (vehicle == null || vehicle.dead || vehicle.isTurret != visual.FixedTurret ||
                    (!visual.FixedTurret && vehicle.spawner == null) || ModelKey(vehicle) != key ||
                    ((visual.FixedTurret ? vehicle.transform.position : vehicle.spawner.transform.position) - visual.SpawnPosition).sqrMagnitude > 1f)
                    continue;
                bool alreadyAssigned = false;
                foreach (Visual other in active.Values)
                    if ((other != visual || other.OwnsLocalInstance) &&
                        (other.LocalVehicle == vehicle || other.MatchedVehicle == vehicle))
                    {
                        alreadyAssigned = true;
                        break;
                    }
                if (alreadyAssigned || !vehicle.IsEmpty() || (!vehicle.gameObject.activeSelf && !suppressed.Contains(vehicle)))
                    continue;
                return vehicle;
            }
            return null;
        }

        private static void DarkenWreck(Transform model)
        {
            var properties = new MaterialPropertyBlock();
            foreach (MeshRenderer renderer in model.GetComponentsInChildren<MeshRenderer>())
            {
                Material[] materials = renderer.sharedMaterials;
                for (int i = 0; i < materials.Length; i++)
                {
                    Material material = materials[i];
                    if (material == null || !material.HasProperty("_Color"))
                        continue;
                    Color color = material.GetColor("_Color");
                    properties.SetColor("_Color", new Color(color.r * 0.32f, color.g * 0.32f, color.b * 0.32f, color.a));
                    renderer.SetPropertyBlock(properties, i);
                }
            }
        }

        private Vehicle FindSource(uint key, float now)
        {
            if (sources.TryGetValue(key, out Vehicle cached) && cached != null)
                return cached;
            if (retryAt.TryGetValue(key, out float retry) && now < retry)
                return null;
            if (retryAt.Count < 256)
                retryAt[key] = now + 2f;

            ActorManager manager = ActorManager.instance;
            if (manager == null)
                return null;
            if (manager.defaultVehiclePrefabs != null)
            {
                foreach (GameObject prefab in manager.defaultVehiclePrefabs)
                {
                    Vehicle vehicle = prefab != null ? prefab.GetComponent<Vehicle>() : null;
                    if (vehicle != null && ModelKey(vehicle) == key)
                        return sources[key] = vehicle;
                }
            }
            if (manager.defaultTurretPrefabs != null)
                foreach (GameObject prefab in manager.defaultTurretPrefabs)
                {
                    Vehicle turret = prefab != null ? prefab.GetComponent<Vehicle>() : null;
                    if (turret != null && ModelKey(turret) == key)
                        return sources[key] = turret;
                }
            if (manager.vehicles != null)
                foreach (Vehicle vehicle in manager.vehicles)
                    if (vehicle != null && !vehicle.dead && ModelKey(vehicle) == key)
                        return sources[key] = vehicle;
            ModManager mods = ModManager.instance;
            Vehicle workshop = mods == null ? null : FindPrefab(mods.vehiclePrefabs.Values, key) ?? FindPrefab(mods.turretPrefabs.Values, key);
            if (workshop != null)
                return sources[key] = workshop;
            if (mods?.mods != null)
                foreach (ModInformation mod in ModManager.instance.mods)
                    if (mod != null && mod.enabled && mod.vehicleContentMods != null)
                        foreach (VehicleContentMod collection in mod.vehicleContentMods)
                            if (collection?.allVehicles != null)
                                foreach (VehicleInfo entry in collection.allVehicles)
                                {
                                    Vehicle vehicle = entry?.prefab?.GetComponentInChildren<Vehicle>(true);
                                    if (vehicle != null && ModelKey(vehicle) == key)
                                        return sources[key] = vehicle;
                                }
            return null;
        }

        private static Vehicle FindPrefab(IEnumerable<List<GameObject>> groups, uint key)
        {
            foreach (List<GameObject> group in groups)
                foreach (GameObject prefab in group)
                {
                    Vehicle vehicle = prefab != null ? prefab.GetComponentInChildren<Vehicle>(true) : null;
                    if (vehicle != null && ModelKey(vehicle) == key)
                        return vehicle;
                }
            return null;
        }

        private static AudioSource CopyEngineSound(AudioSource source, Transform vehicle, Transform model)
        {
            if (source == null || source.clip == null)
                return null;
            var emitter = new GameObject("Remote vehicle engine");
            emitter.transform.SetParent(model, false);
            emitter.transform.localPosition = vehicle.InverseTransformPoint(source.transform.position);
            var audio = emitter.AddComponent<AudioSource>();
            audio.playOnAwake = false;
            audio.clip = source.clip;
            audio.loop = true;
            audio.spatialBlend = source.spatialBlend;
            audio.minDistance = source.minDistance;
            audio.maxDistance = source.maxDistance;
            audio.rolloffMode = source.rolloffMode;
            audio.outputAudioMixerGroup = source.outputAudioMixerGroup;
            audio.volume = 0f;
            return audio;
        }

        private static void UpdateEngineSound(AudioSource audio, float power)
        {
            if (audio == null)
                return;
            audio.volume = Mathf.Lerp(audio.volume, power * 0.7f, 1f - Mathf.Exp(-12f * Time.unscaledDeltaTime));
            audio.pitch = Mathf.Lerp(0.65f, 1.15f, power);
            if (power > 0.01f && !audio.isPlaying)
                audio.Play();
            else if (power <= 0.01f && audio.volume < 0.005f && audio.isPlaying)
                audio.Stop();
        }

        private static bool CopyMeshes(Vehicle vehicle, Visual visual)
        {
            Transform source = vehicle.transform;
            if (!vehicle.isTurret && !visual.FixedTurret)
            {
                visual.EngineSound = CopyEngineSound(vehicle.engine?.audio ?? vehicle.GetComponent<AudioSource>(), source, visual.Transform);
                visual.ThrottleSound = CopyEngineSound(vehicle.engine?.throttleAudioSource, source, visual.Transform);
            }
            bool copied = false;
            var rotors = new Dictionary<Rotor, RotorVisual>();
            var renderers = new Dictionary<Renderer, Renderer>();
            var bones = new Dictionary<Transform, Transform> { [source] = visual.Transform };
            var turretPivots = new List<Transform>();
            if (vehicle.seats != null)
                for (int i = 0; i < vehicle.seats.Count; i++)
                {
                    var weapons = vehicle.seats[i]?.weapons;
                    if (weapons == null)
                        continue;
                    for (int j = 0; j < weapons.Length; j++)
                    {
                        if (!TryGetNativeTurretPivots(weapons[j], out Transform sourceBearing, out Transform sourcePitch))
                            continue;
                        Transform bearing = CopyBone(sourceBearing, source, bones);
                        Transform pitch = CopyBone(sourcePitch, source, bones);
                        if (bearing == null || pitch == null)
                            continue;
                        turretPivots.Add(sourceBearing);
                        turretPivots.Add(sourcePitch);
                        visual.Turrets.Add(((uint)i << 16) | (uint)j, new TurretVisual
                        {
                            Bearing = bearing, Pitch = pitch, BearingTarget = bearing.localRotation, PitchTarget = pitch.localRotation
                        });
                    }
                }
            foreach (MeshRenderer renderer in source.GetComponentsInChildren<MeshRenderer>(true))
            {
                Rotor rotor = renderer.GetComponentInParent<Rotor>(true);
                bool blurred = rotor != null && renderer == rotor.blurredRotorRenderer;
                if ((!renderer.enabled && !blurred) || !VisibleInSource(renderer.transform, source) || renderer.GetComponentInParent<Actor>() != null ||
                    (renderer.GetComponentInParent<Weapon>() is Weapon weapon && !(weapon is MountedWeapon)))
                    continue;
                MeshFilter filter = renderer.GetComponent<MeshFilter>();
                if (filter == null || filter.sharedMesh == null)
                    continue;
                Transform sourceParent = source;
                Transform modelParent = visual.Transform;
                RotorVisual rotorVisual = null;
                bool mounted = renderer.GetComponentInParent<MountedWeapon>(true) != null ||
                    turretPivots.Exists(pivot => renderer.transform.IsChildOf(pivot));
                if (mounted)
                {
                    sourceParent = renderer.transform;
                    modelParent = CopyBone(sourceParent, source, bones);
                }
                else if (rotor != null)
                {
                    if (!rotors.TryGetValue(rotor, out rotorVisual))
                    {
                        var pivot = new GameObject("Remote rotor").transform;
                        pivot.SetParent(visual.Transform, false);
                        pivot.localPosition = source.InverseTransformPoint(rotor.transform.position);
                        pivot.localRotation = Quaternion.Inverse(source.rotation) * rotor.transform.rotation;
                        rotorVisual = new RotorVisual { Pivot = pivot, Speed = rotor.rotationSpeed };
                        rotors.Add(rotor, rotorVisual);
                        visual.Rotors.Add(rotorVisual);
                    }
                    modelParent = rotorVisual.Pivot;
                    sourceParent = rotor.transform;
                }
                var mesh = new GameObject(renderer.name);
                mesh.transform.SetParent(modelParent, false);
                Vector3 sourceOffset = Quaternion.Inverse(sourceParent.rotation) * (renderer.transform.position - sourceParent.position);
                mesh.transform.localPosition = sourceOffset;
                mesh.transform.localRotation = Quaternion.Inverse(sourceParent.rotation) * renderer.transform.rotation;
                mesh.transform.localScale = mounted ? Vector3.one : renderer.transform.lossyScale;
                mesh.AddComponent<MeshFilter>().sharedMesh = filter.sharedMesh;
                var copy = mesh.AddComponent<MeshRenderer>();
                copy.sharedMaterials = renderer.sharedMaterials;
                renderers[renderer] = copy;
                if (rotorVisual != null)
                {
                    if (blurred)
                    {
                        rotorVisual.Blurred = copy;
                        copy.enabled = false;
                    }
                    else if (renderer == rotor.solidRotorRenderer)
                        rotorVisual.Solid = copy;
                }
                copied = true;
            }
            foreach (SkinnedMeshRenderer renderer in source.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (!renderer.enabled || !VisibleInSource(renderer.transform, source) ||
                    renderer.GetComponentInParent<Actor>() != null ||
                    (renderer.GetComponentInParent<Weapon>() is Weapon weapon && !(weapon is MountedWeapon)) ||
                    renderer.sharedMesh == null)
                    continue;
                Transform parent = CopyBone(renderer.transform, source, bones);
                if (parent == null)
                    continue;
                var copy = parent.gameObject.AddComponent<SkinnedMeshRenderer>();
                copy.sharedMesh = renderer.sharedMesh;
                copy.sharedMaterials = renderer.sharedMaterials;
                copy.localBounds = renderer.localBounds;
                copy.rootBone = CopyBone(renderer.rootBone, source, bones);
                Transform[] skinBones = renderer.bones;
                for (int i = 0; i < skinBones.Length; ++i)
                    skinBones[i] = CopyBone(skinBones[i], source, bones);
                copy.bones = skinBones;
                renderers[renderer] = copy;
                GeometryTrack track = renderer.GetComponent<GeometryTrack>();
                if (track != null && copy.sharedMesh.blendShapeCount > 0 && track.linkDistance > 0f)
                    visual.Tracks.Add(new TrackVisual { Renderer = copy, LinkDistance = track.linkDistance });
                copied = true;
            }
            if (vehicle.teamColorMaterials != null)
                foreach (MaterialTarget target in vehicle.teamColorMaterials)
                    if (target != null && target.targetRenderer != null &&
                        renderers.TryGetValue(target.targetRenderer, out Renderer copy) &&
                        target.materialSlot >= 0 && target.materialSlot < copy.sharedMaterials.Length)
                        visual.TeamSlots.Add((copy, target.materialSlot));
            return copied;
        }

        private static Transform CopyBone(Transform bone, Transform root, Dictionary<Transform, Transform> bones)
        {
            if (bone == null || !bone.IsChildOf(root))
                return null;
            if (bones.TryGetValue(bone, out Transform existing))
                return existing;
            var copy = new GameObject(bone.name).transform;
            copy.SetParent(CopyBone(bone.parent, root, bones), false);
            copy.localPosition = bone.localPosition;
            copy.localRotation = bone.localRotation;
            copy.localScale = bone.localScale;
            bones.Add(bone, copy);
            return copy;
        }

        private static void ApplyTeamColor(Visual visual, int team)
        {
            visual.Team = team;
            Color color = team < 0 ? Color.gray : ColorScheme.TeamColor(team);
            var properties = new MaterialPropertyBlock();
            foreach (var slot in visual.TeamSlots)
            {
                slot.Renderer.GetPropertyBlock(properties, slot.Index);
                properties.SetColor("_Color", color);
                slot.Renderer.SetPropertyBlock(properties, slot.Index);
            }
        }

        private static bool VisibleInSource(Transform child, Transform source)
        {
            for (; child != source; child = child.parent)
                if (!child.gameObject.activeSelf)
                    return false;
            return true;
        }

        public void Update(float now, float renderTime, float blend, bool updateMap)
        {
            expired.Clear();
            foreach (var entry in active)
            {
                Visual visual = entry.Value;
                float power = visual.DrivenLocally || visual.WreckUntil > 0f ? 0f : visual.EnginePower;
                if (visual.WreckUntil <= 0f && visual.Transform != null)
                    UpdateFire(visual);
                UpdateEngineSound(visual.EngineSound, power);
                UpdateEngineSound(visual.ThrottleSound, power * power * 0.5f);
                if (visual.DrivenLocally)
                {
                    if (updateMap && visual.LocalVehicle != null && !visual.LocalVehicle.dead)
                        visual.MapBlip.Update(visual.LocalVehicle.transform.position, visual.LocalVehicle.transform.eulerAngles.y,
                            visual.LocalVehicle.IsEmpty() ? -1 : visual.LocalVehicle.ownerTeam,
                            visual.MapTexture, true, visual.MapScale);
                    continue;
                }
                if (visual.Transform == null || (visual.WreckUntil > 0f
                    ? now >= visual.WreckUntil : now - visual.LastSeen > 1.25f))
                {
                    expired.Add(entry.Key);
                    continue;
                }
                if (visual.NativeWreck)
                    continue;
                foreach (TurretVisual turret in visual.Turrets.Values)
                {
                    turret.Bearing.localRotation = Quaternion.Slerp(turret.Bearing.localRotation, turret.BearingTarget, blend);
                    turret.Pitch.localRotation = Quaternion.Slerp(turret.Pitch.localRotation, turret.PitchTarget, blend);
                }
                Vector3 before = visual.Transform.position;
                if (visual.WreckUntil <= 0f)
                    visual.Pose.Apply(visual.Transform, renderTime);
                else
                    visual.Transform.SetPositionAndRotation(Vector3.Lerp(before, visual.Position, blend),
                        Quaternion.Slerp(visual.Transform.rotation, visual.Rotation, blend));
                if (updateMap && visual.WreckUntil <= 0f)
                    visual.MapBlip.Update(visual.Transform.position, visual.Transform.eulerAngles.y,
                        visual.Occupied ? visual.Team : -1, visual.MapTexture, true, visual.MapScale);
                float travel = Vector3.Dot(visual.Transform.position - before, visual.Transform.forward);
                if (visual.WreckUntil <= 0f)
                    foreach (TrackVisual track in visual.Tracks)
                    {
                        track.Phase = Mathf.Repeat(track.Phase + travel / track.LinkDistance, 1f);
                        track.Renderer.SetBlendShapeWeight(0, track.Phase);
                    }
                foreach (RotorVisual rotor in visual.Rotors)
                {
                    rotor.Pivot.Rotate(rotor.Speed * (visual.EnginePower * Time.deltaTime), Space.Self);
                    if (rotor.Solid != null && rotor.Blurred != null)
                    {
                        rotor.Blurred.enabled = visual.EnginePower > 0.8f;
                        rotor.Solid.enabled = !rotor.Blurred.enabled;
                    }
                }
            }
            foreach (int id in expired)
                Remove(id);
        }

        private void Remove(int id)
        {
            if (!active.TryGetValue(id, out Visual visual))
                return;
            if (visual.Transform != null)
                Object.Destroy(visual.Transform.gameObject);
            visual.MapBlip.Clear();
            DestroyNativeCopy(visual);
            active.Remove(id);
        }

        public void Clear()
        {
            foreach (Visual visual in active.Values)
            {
                visual.MapBlip.Clear();
                DestroyNativeCopy(visual);
                if (visual.Transform != null)
                    Object.Destroy(visual.Transform.gameObject);
            }
            active.Clear();
            sources.Clear();
            retryAt.Clear();
            destroyedIds.Clear();
            lastVehicleSequence.Clear();
            nativeWreckIds.Clear();
            lastSnapshot = float.NegativeInfinity;
            foreach (Vehicle vehicle in suppressed)
                if (vehicle != null && !vehicle.dead && vehicle.gameObject.scene.isLoaded)
                    vehicle.gameObject.SetActive(true);
            suppressed.Clear();
        }

        private static void DestroyNativeCopy(Visual visual)
        {
            Vehicle vehicle = visual.LocalVehicle;
            if (!visual.OwnsLocalInstance || visual.NativeWreck || vehicle == null)
                return;
            var manager = ActorManager.instance;
            Actor player = manager == null ? null : manager.player;
            if (player != null && player.seat != null && player.seat.vehicle == vehicle)
                player.LeaveSeat(false);
            if (manager != null && manager.vehicles != null && manager.vehicles.Contains(vehicle))
            {
                if (manager.vehicleParticles != null)
                    ActorManager.DropVehicle(vehicle);
                else
                    manager.vehicles.Remove(vehicle);
            }
            vehicle.gameObject.SetActive(false);
            Object.Destroy(vehicle.gameObject);
            visual.LocalVehicle = null;
        }

        internal void ApplyExplosion(ExplosionInfo explosion)
        {
            float radius = explosion.configuration.damageRange;
            foreach (Visual visual in active.Values)
            {
                if (visual.DrivenLocally || visual.WreckUntil > 0f || visual.DamageTarget == null ||
                    (visual.Transform.position - explosion.point).sqrMagnitude > radius * radius)
                    continue;
                DamageInfo info = ActorManager.EvaluateExplosionDamage(explosion, visual.Transform.position, false);
                visual.DamageTarget.Claim(info, explosion.damageRating);
            }
        }

        private sealed class Visual
        {
            public Transform Transform;
            public Vehicle Source;
            public Vehicle LockTarget;
            public Vehicle LocalVehicle;
            public bool OwnsLocalInstance;
            public bool DrivenLocally;
            public bool NativeWreck;
            public bool FixedTurret;
            public bool HasSpawn;
            public Vector3 SpawnPosition;
            public RemoteVehicleDamageTarget DamageTarget;
            public Vector3 Position;
            public readonly BufferedPose Pose = new BufferedPose();
            public Quaternion Rotation;
            public float LastSeen;
            public float WreckUntil;
            public float NextMatchAt;
            public Vehicle MatchedVehicle;
            public float EnginePower;
            public AudioSource EngineSound, ThrottleSound;
            public int Team = int.MinValue;
            public bool Occupied;
            public bool Burning;
            public ParticleSystem Fire;
            public int FireReadyFrame;
            public Texture MapTexture;
            public float MapScale;
            public readonly TacticalMapBlip MapBlip = new TacticalMapBlip();
            public readonly List<(Renderer Renderer, int Index)> TeamSlots = new List<(Renderer, int)>();
            public readonly List<TrackVisual> Tracks = new List<TrackVisual>();
            public readonly List<RotorVisual> Rotors = new List<RotorVisual>();
            public readonly Dictionary<uint, TurretVisual> Turrets = new Dictionary<uint, TurretVisual>();
        }

        private sealed class TurretVisual
        {
            public Transform Bearing, Pitch;
            public Quaternion BearingTarget, PitchTarget;
        }

        private sealed class TrackVisual
        {
            public SkinnedMeshRenderer Renderer;
            public float LinkDistance;
            public float Phase;
        }

        private sealed class RotorVisual
        {
            public Transform Pivot;
            public Vector3 Speed;
            public MeshRenderer Solid;
            public MeshRenderer Blurred;
        }
    }

    internal sealed class RemoteVehicleLockTarget : MonoBehaviour
    {
        public bool Occupied;
    }
}
