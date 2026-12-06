using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace Ravenfield.BotDiagnostics
{
    internal sealed class HostCombatStream
    {
        private readonly Action<byte[], int> send;
        private readonly byte[] buffer = new byte[CombatFrame.HeaderBytes + CombatFrame.BatchSize * CombatFrame.RecordBytes];
        private readonly BinaryWriter writer;
        private readonly Dictionary<Projectile, uint> allocated = new Dictionary<Projectile, uint>();
        private readonly Dictionary<GameObject, uint> projectileKeys = new Dictionary<GameObject, uint>();
        private readonly Dictionary<AudioClip, uint> clipKeys = new Dictionary<AudioClip, uint>();
        private readonly Dictionary<Projectile, int> inFlight = new Dictionary<Projectile, int>();
        private readonly HashSet<Projectile> exploded = new HashSet<Projectile>();
        private readonly Dictionary<Weapon, AudioSource> loops = new Dictionary<Weapon, AudioSource>();
        private readonly List<Projectile> expired = new List<Projectile>();
        private readonly List<Weapon> stopped = new List<Weapon>();
        private readonly List<CombatFrame> events = new List<CombatFrame>();
        private int nextId;
        private float nextMotion;
        private float nextLoop;

        public HostCombatStream(Action<byte[], int> send)
        {
            this.send = send;
            writer = new BinaryWriter(new MemoryStream(buffer));
        }

        public void Allocate(Projectile projectile, GameObject prefab)
        {
            if (projectile == null)
                return;
            if (prefab != null)
            {
                if (!projectileKeys.TryGetValue(prefab, out uint key))
                {
                    key = CombatAssets.ProjectileKey(prefab);
                    projectileKeys[prefab] = key;
                }
                allocated[projectile] = key;
            }
            inFlight.Remove(projectile);
            exploded.Remove(projectile);
        }

        private static bool IsBot(Actor actor) =>
            actor != null && (actor.aiControlled || actor == ActorManager.instance?.player) &&
            !BotDiagnosticsPlugin.IsLinkedRemoteActor(actor);

        private static bool FromBot(Projectile projectile) =>
            projectile != null && (projectile.killCredit != null ? IsBot(projectile.killCredit) :
                projectile.sourceWeapon != null && IsBotWeapon(projectile.sourceWeapon));

        internal static bool IsBotSupply(Projectile projectile) => FromBot(projectile);
        internal static bool IsBotProjectile(Projectile projectile) => FromBot(projectile);

        private static bool IsBotWeapon(Weapon weapon) =>
            IsBot(weapon is MountedWeapon mounted && mounted.seat != null ? mounted.seat.occupant : weapon.user);

        public void Turrets(Vehicle vehicle)
        {
            if (vehicle.seats == null)
                return;
            for (int i = 0; i < vehicle.seats.Count; i++)
            {
                var weapons = vehicle.seats[i]?.weapons;
                if (weapons == null)
                    continue;
                for (int j = 0; j < weapons.Length; j++)
                    if (VehicleVisualLink.TryGetNativeTurretPivots(weapons[j], out Transform bearing, out Transform pitch))
                        Add(new CombatFrame { Kind = CombatEvent.TurretPose, Id = vehicle.GetInstanceID(),
                            Asset = ((uint)i << 16) | (uint)j, Position = bearing.localEulerAngles,
                            Vector = pitch.localEulerAngles });
            }
        }

        public void NativeDecal(Vector3 position, Vector3 normal, float size, DecalManager.DecalType type) =>
            Add(new CombatFrame { Kind = CombatEvent.NativeDecal, Position = position, Vector = normal, A = size, Asset = (uint)type });

        public void Supply(Projectile pack)
        {
            if (IsBotSupply(pack))
                Add(new CombatFrame { Kind = CombatEvent.Supply, Asset = pack is Medipack ? 1u : 2u,
                    Position = pack.transform.position });
        }

        public void ActorTrigger(Actor actor, int trigger)
        {
            if (IsBot(actor) && actor.CanEmote())
                Add(new CombatFrame { Kind = CombatEvent.ActorTrigger, Id = actor.actorIndex,
                    Asset = unchecked((uint)trigger), Position = actor.Position() });
        }

        public void Launch(Projectile projectile)
        {
            if (!FromBot(projectile) || projectile.configuration == null || inFlight.ContainsKey(projectile))
                return;
            if (!allocated.TryGetValue(projectile, out uint asset) || asset == 0)
                asset = CombatAssets.ProjectileKey(projectile.gameObject);
            if (asset == 0 || inFlight.Count >= 3072)
                return;
            int id = ++nextId;
            inFlight.Add(projectile, id);
            if (IsThrowable(projectile))
            {
                allocated[projectile] = asset;
                AddThrowable(projectile, id, asset);
                return;
            }
            Add(new CombatFrame
            {
                Kind = CombatEvent.Launch, Id = id, Asset = asset, Position = projectile.transform.position,
                Vector = projectile.velocity, A = projectile.configuration.gravityMultiplier,
                B = Mathf.Clamp(projectile.configuration.lifetime, 0.04f, 60f)
            });
        }

        private static bool IsThrowable(Projectile projectile) =>
            projectile is RigidbodyProjectile || projectile is GrenadeProjectile;

        private void AddThrowable(Projectile projectile, int id, uint asset) =>
            Add(new CombatFrame { Kind = CombatEvent.Throwable, Id = id, Asset = asset,
                Position = projectile.transform.position, Vector = projectile.transform.eulerAngles });

        public void End(Projectile projectile)
        {
            if (projectile == null)
                return;
            if (inFlight.TryGetValue(projectile, out int id))
            {
                Add(new CombatFrame { Kind = CombatEvent.End, Id = id, Position = projectile.transform.position });
                inFlight.Remove(projectile);
            }
            allocated.Remove(projectile);
            exploded.Remove(projectile);
        }

        public void Impact(Projectile projectile, RaycastHit hit)
        {
            if (!FromBot(projectile) || projectile.configuration == null)
                return;
            int id = inFlight.TryGetValue(projectile, out int activeId) ? activeId : 0;
            Add(new CombatFrame { Kind = CombatEvent.Impact, Id = id, Position = hit.point,
                Vector = hit.normal, A = projectile.configuration.impactDecalSize });
        }

        public void Explosion(Projectile projectile, Vector3 position, Vector3 normal)
        {
            if (!FromBot(projectile) || !exploded.Add(projectile))
                return;
            if (!allocated.TryGetValue(projectile, out uint asset) || asset == 0)
                asset = CombatAssets.ProjectileKey(projectile.gameObject);
            int id = inFlight.TryGetValue(projectile, out int existing) ? existing : ++nextId;
            inFlight.Remove(projectile);
            Add(new CombatFrame { Kind = CombatEvent.Explosion, Id = id, Asset = asset, Position = position, Vector = normal });
        }

        public void VehicleExplosion(Vehicle vehicle)
        {
            if (vehicle != null)
                Add(new CombatFrame { Kind = CombatEvent.VehicleExplosion, Id = vehicle.GetInstanceID(),
                    Asset = VehicleVisualLink.ModelKey(vehicle), Position = vehicle.transform.position, Vector = vehicle.transform.eulerAngles });
        }

        public void Muzzle(Weapon weapon, int index)
        {
            if (!IsBotWeapon(weapon) || weapon.configuration?.muzzles == null ||
                index < 0 || index >= weapon.configuration.muzzles.Length)
                return;
            Transform muzzle = weapon.configuration.muzzles[index];
            var effects = CombatAssets.MuzzleEffects(weapon);
            if (muzzle == null || effects == null || !effects.TryGetValue(muzzle, out ParticleSystem effect) || effect == null)
                return;
            var frame = new CombatFrame { Kind = CombatEvent.Muzzle, Asset = CombatAssets.ParticleKey(effect),
                Position = effect.transform.position, Vector = effect.transform.eulerAngles };
            if (weapon is MountedWeapon mounted && mounted.seat?.vehicle is Vehicle vehicle && mounted.seat.weapons != null)
            {
                int seat = vehicle.seats.IndexOf(mounted.seat);
                int slot = Array.IndexOf(mounted.seat.weapons, mounted);
                if (seat >= 0 && slot >= 0)
                {
                    frame.Id = vehicle.GetInstanceID();
                    frame.A = seat;
                    frame.B = slot * 256 + index;
                }
            }
            Add(frame);
        }

        public void FireClip(Weapon weapon, bool selectedClip)
        {
            if (!IsBotWeapon(weapon))
                return;
            AudioSource audio = CombatAssets.WeaponAudio(weapon);
            if (audio == null)
                return;
            int index = selectedClip ? CombatAssets.LastFireClip(weapon) : -1;
            if (selectedClip && (weapon.fireClips == null || index < 0 || index >= weapon.fireClips.Length))
                return;
            AddAudio(CombatEvent.WeaponClip, weapon, audio, selectedClip ? weapon.fireClips[index] : audio.clip, selectedClip);
        }

        public void FireLoop(Weapon weapon)
        {
            if (!IsBotWeapon(weapon))
                return;
            AudioSource audio = CombatAssets.WeaponAudio(weapon);
            if (audio == null || audio.clip == null)
                return;
            loops[weapon] = audio;
            AddAudio(CombatEvent.WeaponLoop, weapon, audio, audio.clip, started: true);
        }

        public void StopFireLoop(Weapon weapon)
        {
            if (loops.Remove(weapon))
                Add(new CombatFrame { Kind = CombatEvent.StopLoop, Id = weapon.GetInstanceID() });
        }

        private void AddAudio(CombatEvent kind, Weapon weapon, AudioSource audio, AudioClip clip,
            bool oneShot = false, bool started = false)
        {
            if (clip == null)
                return;
            if (!clipKeys.TryGetValue(clip, out uint key))
            {
                key = CombatAssets.ClipKey(clip);
                clipKeys[clip] = key;
            }
            Vector3 mountedSource = Vector3.zero;
            if (weapon is MountedWeapon mounted && mounted.seat?.vehicle is Vehicle vehicle)
            {
                uint id = unchecked((uint)vehicle.GetInstanceID());
                int seat = vehicle.seats.IndexOf(mounted.seat);
                int slot = mounted.seat.weapons == null ? -1 : Array.IndexOf(mounted.seat.weapons, mounted);
                // X=1 is the legacy mounted source. New frames identify the exact seat and weapon.
                int source = seat >= 0 && seat < 60 && slot >= 0 && slot < 256
                    ? 2 + (seat * 256 + slot) * 2 + (oneShot ? 1 : 0) : 1;
                // A fractional flag preserves the seat/slot encoding for existing receivers.
                float flags = 0.0625f + (started ? 0.125f : 0f) + (vehicle.isTurret ? 0.25f : 0f) +
                    (audio.loop ? 0.5f : 0f);
                mountedSource = new Vector3(source + flags,
                    (id >> 16) / 65536f, (id & 65535u) / 65536f);
            }
            Add(new CombatFrame { Kind = kind, Id = weapon.GetInstanceID(), Asset = key,
                Position = audio.transform.position, A = audio.volume, B = audio.pitch, Vector = mountedSource });
        }

        private void Add(CombatFrame frame)
        {
            if (events.Count < 1024 && frame.Valid)
                events.Add(frame);
        }

        public void Flush(float now)
        {
            if (now >= nextMotion)
            {
                nextMotion = now + 0.1f;
                expired.Clear();
                foreach (var entry in inFlight)
                {
                    Projectile projectile = entry.Key;
                    if (projectile == null || !projectile.isActiveAndEnabled)
                    {
                        Add(new CombatFrame { Kind = CombatEvent.End, Id = entry.Value });
                        expired.Add(projectile);
                    }
                    else if (IsThrowable(projectile) && allocated.TryGetValue(projectile, out uint asset))
                        AddThrowable(projectile, entry.Value, asset);
                    else if (projectile is ExplodingProjectile)
                        Add(new CombatFrame { Kind = CombatEvent.Motion, Id = entry.Value, Position = projectile.transform.position,
                            Vector = projectile.velocity });
                }
                foreach (Projectile projectile in expired)
                {
                    inFlight.Remove(projectile);
                    allocated.Remove(projectile);
                    exploded.Remove(projectile);
                }
            }
            if (now >= nextLoop)
            {
                nextLoop = now + 0.12f;
                stopped.Clear();
                foreach (var entry in loops)
                {
                    Weapon weapon = entry.Key;
                    AudioSource audio = entry.Value;
                    if (weapon == null || audio == null || !audio.isPlaying || audio.volume <= 0.01f ||
                        !IsBotWeapon(weapon) || !CombatAssets.FireLoopPlaying(weapon) ||
                        (Time.time - CombatAssets.LastFiredTimestamp(weapon) >
                            Mathf.Clamp((weapon.configuration?.cooldown ?? 0.15f) * 3f, 0.35f, 1.5f)))
                    {
                        if (weapon != null)
                            Add(new CombatFrame { Kind = CombatEvent.StopLoop, Id = weapon.GetInstanceID() });
                        stopped.Add(weapon);
                    }
                    else
                        AddAudio(CombatEvent.WeaponLoop, weapon, audio, audio.clip);
                }
                foreach (Weapon weapon in stopped)
                    loops.Remove(weapon);
            }
            for (int offset = 0; offset < events.Count; offset += CombatFrame.BatchSize)
            {
                int count = Math.Min(CombatFrame.BatchSize, events.Count - offset);
                writer.BaseStream.Position = 0;
                writer.Write(CombatFrame.Magic);
                writer.Write((byte)count);
                for (int i = 0; i < count; ++i)
                    events[offset + i].Write(writer);
                send(buffer, CombatFrame.HeaderBytes + count * CombatFrame.RecordBytes);
            }
            events.Clear();
        }

        public void Reset()
        {
            allocated.Clear();
            projectileKeys.Clear();
            clipKeys.Clear();
            inFlight.Clear();
            exploded.Clear();
            loops.Clear();
            events.Clear();
        }
    }
}
