using System;
using System.Collections.Generic;
using System.Globalization;
using HarmonyLib;
using UnityEngine;

namespace Ravenfield.BotDiagnostics
{
    internal sealed class CombatAssets
    {
        internal static readonly AccessTools.FieldRef<Weapon, AudioSource> WeaponAudio =
            AccessTools.FieldRefAccess<Weapon, AudioSource>("audio");
        internal static readonly AccessTools.FieldRef<Weapon, bool> FireLoopPlaying =
            AccessTools.FieldRefAccess<Weapon, bool>("fireLoopPlaying");
        internal static readonly AccessTools.FieldRef<Weapon, float> LastFiredTimestamp =
            AccessTools.FieldRefAccess<Weapon, float>("lastFiredTimestamp");
        internal static readonly AccessTools.FieldRef<Weapon, int> LastFireClip =
            AccessTools.FieldRefAccess<Weapon, int>("lastPlayedFireClip");
        internal static readonly AccessTools.FieldRef<Weapon, Dictionary<Transform, ParticleSystem>> MuzzleEffects =
            AccessTools.FieldRefAccess<Weapon, Dictionary<Transform, ParticleSystem>>("muzzleFlash");
        internal static readonly AccessTools.FieldRef<ExplodingProjectile, AudioSource> ExplosionAudio =
            AccessTools.FieldRefAccess<ExplodingProjectile, AudioSource>("audioSource");
        internal static readonly AccessTools.FieldRef<Vehicle, AudioSource> VehicleDeathAudio =
            AccessTools.FieldRefAccess<Vehicle, AudioSource>("deathSound");

        public readonly Dictionary<uint, GameObject> Projectiles = new Dictionary<uint, GameObject>();
        public readonly Dictionary<uint, AudioClip> Clips = new Dictionary<uint, AudioClip>();
        public readonly Dictionary<uint, AudioSource> MountedAudio = new Dictionary<uint, AudioSource>();
        public readonly Dictionary<uint, ParticleSystem> Particles = new Dictionary<uint, ParticleSystem>();
        public readonly Dictionary<uint, Vehicle> Vehicles = new Dictionary<uint, Vehicle>();
        private readonly HashSet<GameObject> indexed = new HashSet<GameObject>();
        private float nextScan;

        internal static uint ProjectileKey(GameObject prefab)
        {
            Projectile projectile = prefab != null ? prefab.GetComponent<Projectile>() : null;
            if (projectile == null || projectile.configuration == null)
                return 0;
            return Hash(prefab.name, projectile.GetType().FullName,
                projectile.configuration.speed.ToString("R", CultureInfo.InvariantCulture),
                projectile.configuration.lifetime.ToString("R", CultureInfo.InvariantCulture));
        }

        internal static uint ClipKey(AudioClip clip) => clip == null ? 0u :
            Hash(clip.name, clip.samples.ToString(CultureInfo.InvariantCulture), clip.channels.ToString(CultureInfo.InvariantCulture));

        internal static uint ParticleKey(ParticleSystem particle)
        {
            if (particle == null)
                return 0;
            var renderer = particle.GetComponent<ParticleSystemRenderer>();
            return Hash(particle.name, renderer != null && renderer.sharedMaterial != null ? renderer.sharedMaterial.name : "",
                particle.main.duration.ToString("R", CultureInfo.InvariantCulture));
        }

        private static uint Hash(params string[] values)
        {
            uint hash = 2166136261;
            foreach (string value in values)
            {
                string name = value ?? "";
                if (name.EndsWith("(Clone)", StringComparison.Ordinal))
                    name = name.Substring(0, name.Length - 7);
                foreach (char character in name)
                    hash = unchecked((hash ^ character) * 16777619);
                hash = unchecked((hash ^ 255) * 16777619);
            }
            return hash == 0 ? 1u : hash;
        }

        public void Scan(float now)
        {
            if (now < nextScan)
                return;
            nextScan = now + 1f;
            if (WeaponManager.instance?.allWeapons != null)
                foreach (WeaponManager.WeaponEntry entry in WeaponManager.instance.allWeapons)
                    Index(entry?.prefab);

            ActorManager manager = ActorManager.instance;
            if (manager != null)
            {
                if (manager.defaultVehiclePrefabs != null)
                    foreach (GameObject prefab in manager.defaultVehiclePrefabs)
                        Index(prefab);
                if (manager.defaultTurretPrefabs != null)
                    foreach (GameObject prefab in manager.defaultTurretPrefabs)
                        Index(prefab);
                if (manager.vehicles != null)
                    foreach (Vehicle vehicle in manager.vehicles)
                        if (vehicle != null)
                            Index(vehicle.gameObject);
            }
            if (ModManager.instance?.mods != null)
                foreach (ModInformation mod in ModManager.instance.mods)
                    if (mod != null && mod.enabled && mod.vehicleContentMods != null)
                        foreach (VehicleContentMod collection in mod.vehicleContentMods)
                            if (collection?.allVehicles != null)
                                foreach (VehicleInfo vehicle in collection.allVehicles)
                                    Index(vehicle?.prefab);
        }

        private void Index(GameObject prefab)
        {
            if (prefab == null || !indexed.Add(prefab))
                return;
            foreach (Vehicle vehicle in prefab.GetComponentsInChildren<Vehicle>(true))
            {
                uint key = VehicleVisualLink.ModelKey(vehicle);
                if (!Vehicles.TryGetValue(key, out Vehicle existing) || existing == null ||
                    (existing.gameObject.scene.IsValid() && !vehicle.gameObject.scene.IsValid()))
                    Vehicles[key] = vehicle;
            }
            foreach (Weapon weapon in prefab.GetComponentsInChildren<Weapon>(true))
            {
                GameObject projectile = weapon.configuration?.projectilePrefab;
                uint key = ProjectileKey(projectile);
                if (key != 0)
                {
                    Projectiles[key] = projectile;
                    Index(projectile);
                }
                if (weapon.fireClips != null)
                    foreach (AudioClip clip in weapon.fireClips)
                        AddClip(clip);
                if (weapon is MountedWeapon && weapon.GetComponent<AudioSource>() is AudioSource mountedAudio)
                {
                    if (mountedAudio.clip != null)
                        MountedAudio[ClipKey(mountedAudio.clip)] = mountedAudio;
                    if (weapon.fireClips != null)
                        foreach (AudioClip clip in weapon.fireClips)
                            if (clip != null)
                                MountedAudio[ClipKey(clip)] = mountedAudio;
                }
            }
            foreach (AudioSource audio in prefab.GetComponentsInChildren<AudioSource>(true))
                AddClip(audio.clip);
            foreach (ParticleSystem particle in prefab.GetComponentsInChildren<ParticleSystem>(true))
                Particles[ParticleKey(particle)] = particle;
        }

        private void AddClip(AudioClip clip)
        {
            if (clip != null)
                Clips[ClipKey(clip)] = clip;
        }
    }
}
