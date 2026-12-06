using System;
using System.Collections.Generic;
using BepInEx.Logging;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Ravenfield.BotDiagnostics
{
    internal sealed class RemoteCombatVisual
    {
        private const float MountedLoopFadeSeconds = 0.12f;
        private readonly ManualLogSource log;
        private CombatAssets assets = new CombatAssets();
        private readonly Dictionary<int, Flight> flights = new Dictionary<int, Flight>();
        private readonly Dictionary<int, Voice> voices = new Dictionary<int, Voice>();
        private readonly Dictionary<(GameObject, bool), Template> templates = new Dictionary<(GameObject, bool), Template>();
        private readonly List<Effect> pending = new List<Effect>();
        private readonly Queue<GameObject> effects = new Queue<GameObject>();
        private readonly List<GameObject> explosionEffects = new List<GameObject>();
        private readonly List<(GameObject Instance, float StopAt)> smokeStops = new List<(GameObject, float)>();
        private readonly List<AudioSource> explosionVoices = new List<AudioSource>();
        private readonly List<int> removed = new List<int>();
        private Transform stage;
        private bool reportedLaunch;
        private bool reportedExplosion;
        private bool reportedMissing;

        public RemoteCombatVisual(ManualLogSource log) => this.log = log;

        public void Receive(byte[] packet, Transform root, float now, VehicleVisualLink vehicles, Action<int, int> actorTrigger)
        {
            int count = packet[4];
            if (count == 0 || count > CombatFrame.BatchSize || packet.Length != CombatFrame.HeaderBytes + count * CombatFrame.RecordBytes)
                return;
            assets.Scan(now);
            Camera camera = Camera.main;
            for (int i = 0; i < count; ++i)
            {
                CombatFrame frame = CombatFrame.Read(packet, CombatFrame.HeaderBytes + i * CombatFrame.RecordBytes);
                if (!frame.Valid)
                    continue;
                bool near = camera != null && (camera.transform.position - frame.Position).sqrMagnitude <= 360000f;
                switch (frame.Kind)
                {
                    case CombatEvent.TurretPose:
                        vehicles.SetTurretPose(frame.Id, frame.Asset, frame.Position, frame.Vector);
                        break;
                    case CombatEvent.Supply:
                        Actor player = ActorManager.instance?.player;
                        if (player != null && !player.dead && (player.Position() - frame.Position).sqrMagnitude < 36f)
                        {
                            if (frame.Asset == 1)
                                player.ResupplyHealth();
                            else if (frame.Asset == 2)
                                player.ResupplyAmmo();
                        }
                        break;
                    case CombatEvent.ActorTrigger:
                        if (near)
                            actorTrigger(frame.Id, unchecked((int)frame.Asset));
                        break;
                    case CombatEvent.Launch:
                        if (near && flights.Count < 256)
                            Launch(frame, root, now);
                        break;
                    case CombatEvent.Throwable:
                        if (near)
                            UpdateThrowable(frame, root, now);
                        break;
                    case CombatEvent.Motion:
                        if (flights.TryGetValue(frame.Id, out Flight moving))
                        {
                            moving.Correction += frame.Position - (moving.Position + moving.Correction);
                            moving.Velocity = frame.Vector;
                            moving.MotionDeadline = now + 0.7f;
                        }
                        break;
                    case CombatEvent.End:
                        End(frame.Id);
                        break;
                    case CombatEvent.Impact:
                        End(frame.Id);
                        if (near && frame.A > 0f && frame.Vector.sqrMagnitude >= 0.95f &&
                            frame.Vector.sqrMagnitude <= 1.05f)
                            DecalManager.AddDecal(frame.Position, frame.Vector, frame.A, DecalManager.DecalType.Impact);
                        break;
                    case CombatEvent.NativeDecal:
                        if (near && frame.A > 0f && frame.Vector.sqrMagnitude >= 0.95f &&
                            frame.Vector.sqrMagnitude <= 1.05f && Enum.IsDefined(typeof(DecalManager.DecalType), (int)frame.Asset))
                            DecalManager.AddDecal(frame.Position, frame.Vector, frame.A, (DecalManager.DecalType)frame.Asset);
                        break;
                    case CombatEvent.Explosion:
                        End(frame.Id);
                        if (near)
                            Explode(frame, root);
                        break;
                    case CombatEvent.VehicleExplosion:
                        if (near && !vehicles.HasNativeWreck(frame.Id) &&
                            assets.Vehicles.TryGetValue(frame.Asset, out Vehicle vehicle) && vehicle != null)
                        {
                            Vector3 position = vehicles.ExplosionPosition(frame.Id, frame.Position);
                            QueueParticle(vehicle.deathParticles, vehicle.transform, position, Quaternion.Euler(frame.Vector), root, 0f);
                            AudioSource audio = CombatAssets.VehicleDeathAudio(vehicle);
                            PlayExplosionClip(audio, position, root);
                        }
                        break;
                    case CombatEvent.Muzzle:
                        if (near && (frame.Id == 0 || !vehicles.IsControlledLocally(frame.Id)))
                        {
                            int slotAndMuzzle = (int)frame.B;
                            ParticleSystem muzzle = frame.Id == 0 ? null :
                                vehicles.FindMountedFlash(frame.Id, (int)frame.A, slotAndMuzzle / 256, slotAndMuzzle % 256);
                            if (muzzle == null)
                                assets.Particles.TryGetValue(frame.Asset, out muzzle);
                            if (muzzle != null)
                                QueueEffect(muzzle.gameObject, frame.Position, Quaternion.Euler(frame.Vector), root, 0.65f, oneBurst: true);
                        }
                        break;
                    case CombatEvent.StopLoop:
                        if (voices.TryGetValue(frame.Id, out Voice voice) && voice.Source != null && voice.FireLoop)
                        {
                            if (voice.Mounted && !voice.FixedTurret)
                                BeginMountedFade(voice, now);
                            else
                                voice.Source.Stop();
                        }
                        break;
                    case CombatEvent.WeaponClip:
                    case CombatEvent.WeaponLoop:
                        if (near)
                            PlayWeapon(frame, root, now, vehicles, camera);
                        break;
                }
            }
        }

        private void UpdateThrowable(CombatFrame frame, Transform root, float now)
        {
            if (!flights.TryGetValue(frame.Id, out Flight flight))
            {
                if (flights.Count >= 256 || !assets.Projectiles.TryGetValue(frame.Asset, out GameObject prefab) || prefab == null)
                    return;
                flight = new Flight { Template = GetTemplate(prefab, true, root), Position = frame.Position,
                    Expiry = float.PositiveInfinity, Rotation = Quaternion.Euler(frame.Vector) };
                flights.Add(frame.Id, flight);
            }
            flight.TargetRotation = Quaternion.Euler(frame.Vector);
            flight.Correction = frame.Position - flight.Position;
            flight.MotionDeadline = now + 2.5f;
        }

        private void Launch(CombatFrame frame, Transform root, float now)
        {
            if (flights.ContainsKey(frame.Id))
                return;
            if (!assets.Projectiles.TryGetValue(frame.Asset, out GameObject prefab) || prefab == null)
            {
                if (!reportedMissing)
                {
                    reportedMissing = true;
                    log.LogWarning($"Remote projectile asset is unavailable locally | key={frame.Asset:X8}");
                }
                return;
            }
            Projectile projectile = prefab.GetComponent<Projectile>();
            bool clipAtGeometry = !(projectile is GrenadeProjectile);
            bool shortLived = clipAtGeometry && !(projectile is ExplodingProjectile);
            flights.Add(frame.Id, new Flight
            {
                Template = GetTemplate(prefab, true, root),
                Position = frame.Position,
                Velocity = frame.Vector,
                Gravity = frame.A,
                ClipAtGeometry = clipAtGeometry,
                MotionDeadline = shortLived ? float.PositiveInfinity : now + 0.7f,
                Expiry = now + Mathf.Clamp(frame.B, 0.1f, shortLived ? 1f : 60f)
            });
            if (!reportedLaunch)
            {
                reportedLaunch = true;
                log.LogInfo($"Remote combat projectile received | native asset={prefab.name}");
            }
        }

        private void End(int id)
        {
            if (!flights.TryGetValue(id, out Flight flight))
                return;
            if (flight.Model != null)
            {
                flight.Model.SetActive(false);
                Object.Destroy(flight.Model);
            }
            flights.Remove(id);
        }

        private void Explode(CombatFrame frame, Transform root)
        {
            if (!assets.Projectiles.TryGetValue(frame.Asset, out GameObject prefab) || prefab == null)
                return;
            Projectile projectile = prefab.GetComponent<Projectile>();
            if (!(projectile is ExplodingProjectile) && !(projectile is GrenadeProjectile))
                return;
            Quaternion rotation = Direction(frame.Vector);
            var explosive = projectile as ExplodingProjectile;
            var grenade = projectile as GrenadeProjectile;
            ParticleSystem impact = explosive != null ? explosive.impactParticles : grenade.explosionParticles;
            GameObject extra = explosive != null ? explosive.activateOnExplosion : grenade.activateOnExplosion;
            bool useExtra = extra != null && extra != prefab;
            bool sharedEffect = useExtra && impact != null && impact.transform.IsChildOf(extra.transform);
            // Match the original projectile timers. StopSmoke stops emission, then
            // CleanupDelayed leaves five seconds for the remaining particles.
            float stopSmoke = explosive != null ? Mathf.Max(0f, explosive.smokeTime) : -1f;
            float cleanup = explosive != null ? stopSmoke + 5f : Mathf.Max(0f, grenade.cleanupTime);
            float deactivate = explosive != null ? explosive.deactivateAgainTime : grenade.deactivateAgainTime;
            float extraLifetime = deactivate > 0f ? (cleanup > 0f ? Mathf.Min(cleanup, deactivate) : deactivate) : cleanup;
            if (!sharedEffect)
                QueueParticle(impact, prefab.transform, frame.Position, rotation, root, cleanup, stopSmoke);
            if (useExtra)
                QueueRelative(extra, prefab.transform, frame.Position, rotation, root, extraLifetime,
                    sharedEffect ? stopSmoke : -1f);
            AudioSource sound = explosive != null ? CombatAssets.ExplosionAudio(explosive) : null;
            PlayExplosionClip(sound != null ? sound : prefab.GetComponent<AudioSource>(), frame.Position, root);
            if (!reportedExplosion)
            {
                reportedExplosion = true;
                log.LogInfo($"Remote combat explosion received | native asset={prefab.name}");
            }
        }

        private void QueueParticle(ParticleSystem particle, Transform source, Vector3 position,
            Quaternion rotation, Transform root, float lifetime, float stopSmoke = -1f)
        {
            if (particle != null)
                QueueRelative(particle.gameObject, source, position, rotation, root, lifetime, stopSmoke);
        }

        private void QueueRelative(GameObject effect, Transform source, Vector3 position,
            Quaternion rotation, Transform root, float lifetime, float stopSmoke = -1f)
        {
            Quaternion original = Quaternion.Inverse(source.rotation);
            QueueEffect(effect, position + rotation * (original * (effect.transform.position - source.position)),
                rotation * original * effect.transform.rotation, root, lifetime, stopSmoke: stopSmoke);
        }

        private void QueueEffect(GameObject asset, Vector3 position, Quaternion rotation, Transform root, float lifetime,
            bool oneBurst = false, float stopSmoke = -1f)
        {
            if (pending.Count >= 64)
                return;
            pending.Add(new Effect { Template = GetTemplate(asset, false, root), Position = position, Rotation = rotation,
                Lifetime = lifetime > 0f ? lifetime : ParticleLifetime(asset), OneBurst = oneBurst, StopSmoke = stopSmoke });
        }

        private static float ParticleLifetime(GameObject asset)
        {
            float duration = 1f;
            foreach (ParticleSystem particle in asset.GetComponentsInChildren<ParticleSystem>(true))
            {
                var main = particle.main;
                duration = Mathf.Max(duration, main.duration + MaxParticleTime(main.startDelay) +
                    MaxParticleTime(main.startLifetime));
            }
            return duration;
        }

        private static float MaxParticleTime(ParticleSystem.MinMaxCurve value)
        {
            if (value.mode == ParticleSystemCurveMode.Constant || value.mode == ParticleSystemCurveMode.TwoConstants)
                return value.constantMax;
            float max = 0f;
            for (int i = 0; i <= 16; i++)
                max = Mathf.Max(max, value.Evaluate(i / 16f, 1f));
            return max;
        }

        private Template GetTemplate(GameObject source, bool flight, Transform root)
        {
            if (templates.TryGetValue((source, flight), out Template found))
                return found;
            if (stage == null)
            {
                GameObject storage = new GameObject("Inactive remote effect templates");
                storage.SetActive(false);
                stage = storage.transform;
                stage.SetParent(root, false);
            }
            // The parent is inactive before instantiation so gameplay components never run Awake.
            GameObject copy = Object.Instantiate(source, stage, false);
            copy.SetActive(false);
            if (flight && copy.GetComponent<Projectile>() is ExplodingProjectile projectile)
            {
                DisableImpact(copy, projectile.impactParticles);
                if (projectile.activateOnExplosion != null && projectile.activateOnExplosion != copy)
                    projectile.activateOnExplosion.SetActive(false);
            }
            else if (flight && copy.GetComponent<Projectile>() is GrenadeProjectile grenade)
            {
                DisableImpact(copy, grenade.explosionParticles);
                if (grenade.activateOnExplosion != null && grenade.activateOnExplosion != copy)
                    grenade.activateOnExplosion.SetActive(false);
            }
            foreach (Component component in copy.GetComponentsInChildren<Component>(true))
            {
                if (component == null || component is Transform || component is Renderer ||
                    component is MeshFilter || component is ParticleSystem || component is Light)
                    continue;
                if (component is Collider collider)
                    collider.enabled = false;
                if (component is Rigidbody body)
                    body.detectCollisions = false;
                Object.Destroy(component);
            }
            var template = new Template { Object = copy, BuiltAt = Time.frameCount, Flight = flight };
            templates.Add((source, flight), template);
            return template;
        }

        private static void DisableImpact(GameObject root, ParticleSystem impact)
        {
            if (impact == null)
                return;
            if (impact.gameObject != root)
                impact.gameObject.SetActive(false);
            else
            {
                var main = impact.main;
                main.playOnAwake = false;
                var renderer = impact.GetComponent<ParticleSystemRenderer>();
                if (renderer != null)
                    renderer.enabled = false;
            }
        }

        private static Quaternion Direction(Vector3 vector) =>
            vector.sqrMagnitude > 0.0001f ? Quaternion.LookRotation(vector) : Quaternion.identity;

        private static GameObject Spawn(Template template, Transform parent, Vector3 position, Quaternion rotation,
            bool playParticles, bool oneBurst = false)
        {
            if (template.Object == null || template.BuiltAt == Time.frameCount)
                return null;
            // Fail closed if Unity could not remove a gameplay component from the source.
            if (template.Safe == null)
                template.Safe = template.Object.GetComponentInChildren<MonoBehaviour>(true) == null &&
                    template.Object.GetComponentInChildren<Collider>(true) == null &&
                    template.Object.GetComponentInChildren<Rigidbody>(true) == null;
            if (template.Safe != true)
                return null;
            GameObject instance = Object.Instantiate(template.Object, parent, false);
            instance.transform.SetPositionAndRotation(position, rotation);
            instance.SetActive(true);
            if (playParticles || template.Flight)
                foreach (ParticleSystem particle in instance.GetComponentsInChildren<ParticleSystem>())
                {
                    ParticleSystemRenderer renderer = particle.GetComponent<ParticleSystemRenderer>();
                    if (oneBurst)
                    {
                        var main = particle.main;
                        main.loop = false;
                    }
                    if (!template.Flight || renderer == null || renderer.enabled)
                        particle.Play(false);
                }
            return instance;
        }

        private void PlayWeapon(CombatFrame frame, Transform root, float now, VehicleVisualLink vehicles, Camera camera)
        {
            bool mounted = frame.Vector.x >= 1f;
            int weaponLocation = (int)frame.Vector.x - 2;
            bool oneShot = weaponLocation >= 0 && (weaponLocation & 1) != 0;
            int vehicleId = mounted ? unchecked((int)(((uint)(frame.Vector.y * 65536f) << 16) |
                (uint)(frame.Vector.z * 65536f))) : 0;
            int flags = Mathf.RoundToInt((frame.Vector.x - (int)frame.Vector.x) * 16f);
            bool hasPlaybackFlags = (flags & 1) != 0;
            bool fixedTurret = mounted && ((flags & 4) != 0 ||
                vehicles.IsFixedTurret(vehicleId));
            if (mounted && vehicles.HasDestroyedVehicle(vehicleId))
                return;
            if (mounted && vehicles.IsControlledLocally(vehicleId))
            {
                if (voices.TryGetValue(frame.Id, out Voice previous) && previous.Source != null)
                    previous.Source.Stop();
                return;
            }
            MountedWeapon weapon = weaponLocation < 0 ? null : vehicles.FindMountedAudioWeapon(vehicleId,
                (weaponLocation / 2) / 256, (weaponLocation / 2) % 256);
            AudioSource original = weapon != null ? weapon.GetComponent<AudioSource>() : null;
            // Fixed turrets may arrive before their vehicle snapshot. Wait for the exact audio
            // profile instead of momentarily playing the MG loop with a generic emitter.
            if (fixedTurret && weaponLocation >= 0 && original == null)
                return;
            AudioClip clip = FindMountedClip(weapon, original, frame.Asset, oneShot);
            if (clip == null && (!assets.Clips.TryGetValue(frame.Asset, out clip) || clip == null))
                return;
            bool existing = voices.TryGetValue(frame.Id, out Voice voice);
            if (!existing)
            {
                if (voices.Count >= 24)
                    return;
                var emitter = new GameObject("Remote weapon emitter");
                emitter.transform.SetParent(root, false);
                voice = new Voice { Source = NewAudio(emitter) };
                voices.Add(frame.Id, voice);
            }
            AudioSource audio = voice.Source;
            bool loop = frame.Kind == CombatEvent.WeaponLoop;
            bool continuing = existing && voice.FireLoop && audio.clip == clip;
            bool useNativeLoop = loop && (!hasPlaybackFlags || (flags & 8) != 0);
            voice.FireLoop = loop;
            voice.Mounted = mounted;
            voice.FixedTurret = fixedTurret;
            voice.VehicleId = vehicleId;
            if (mounted && original == null)
                assets.MountedAudio.TryGetValue(frame.Asset, out original);
            if (original != null && voice.AudioTemplate != original)
            {
                CopyMountedAudio(original, audio);
                voice.AudioTemplate = original;
            }
            audio.transform.position = frame.Position;
            if (mounted && camera != null && !GameManager.IsSpectating())
            {
                Vector3 listener = camera.transform.position;
                GameManager.UpdateSoundOutputGroupCombat(audio, Vector3.Distance(listener, frame.Position),
                    !Physics.Linecast(listener, frame.Position, 1));
            }
            voice.Volume = voice.Mounted ? Mathf.Clamp01(frame.A) : Mathf.Clamp(frame.A * 0.65f, 0f, 0.65f);
            audio.volume = voice.Mounted ? voice.Volume : voice.Volume / Mathf.Sqrt(Mathf.Max(1, voices.Count));
            audio.pitch = Mathf.Clamp(frame.B, 0.25f, 3f);
            voice.FadeUntil = 0f;
            voice.Expires = now + (loop ? 0.55f : Mathf.Clamp(clip.length + 0.15f, 0.2f, 8f));
            if (loop && continuing && (hasPlaybackFlags ? (flags & 2) == 0 : audio.isPlaying))
                return;
            if (!loop && !mounted && now - voice.LastOneShot < 0.025f)
                return;
            if (!loop)
                voice.LastOneShot = now;
            audio.Stop();
            audio.loop = useNativeLoop;
            if (oneShot)
                audio.PlayOneShot(clip);
            else
            {
                audio.clip = clip;
                audio.Play();
            }
        }

        private static AudioClip FindMountedClip(MountedWeapon weapon, AudioSource source, uint key, bool oneShot)
        {
            if (oneShot && weapon?.fireClips != null)
                foreach (AudioClip candidate in weapon.fireClips)
                    if (candidate != null && CombatAssets.ClipKey(candidate) == key)
                        return candidate;
            AudioClip clip = source != null ? source.clip : null;
            return clip != null && CombatAssets.ClipKey(clip) == key ? clip : null;
        }

        private static void CopyMountedAudio(AudioSource source, AudioSource target)
        {
            target.outputAudioMixerGroup = source.outputAudioMixerGroup;
            target.spatialBlend = source.spatialBlend;
            target.rolloffMode = source.rolloffMode;
            target.minDistance = source.minDistance;
            target.maxDistance = source.maxDistance;
            target.dopplerLevel = source.dopplerLevel;
            target.spread = source.spread;
            target.priority = source.priority;
            target.reverbZoneMix = source.reverbZoneMix;
            target.panStereo = source.panStereo;
            target.spatialize = source.spatialize;
            target.bypassEffects = source.bypassEffects;
            target.bypassListenerEffects = source.bypassListenerEffects;
            target.bypassReverbZones = source.bypassReverbZones;
            if (source.rolloffMode == AudioRolloffMode.Custom)
                target.SetCustomCurve(AudioSourceCurveType.CustomRolloff, source.GetCustomCurve(AudioSourceCurveType.CustomRolloff));
            CopyAudioCurve(source, target, AudioSourceCurveType.SpatialBlend);
            CopyAudioCurve(source, target, AudioSourceCurveType.Spread);
            CopyAudioCurve(source, target, AudioSourceCurveType.ReverbZoneMix);
        }

        private static void CopyAudioCurve(AudioSource source, AudioSource target, AudioSourceCurveType type)
        {
            AnimationCurve curve = source.GetCustomCurve(type);
            if (curve != null && curve.length > 0)
                target.SetCustomCurve(type, curve);
        }

        private static void BeginMountedFade(Voice voice, float now)
        {
            if (voice.FadeUntil > 0f)
                return;
            voice.FadeUntil = now + MountedLoopFadeSeconds;
            voice.Expires = voice.FadeUntil;
        }

        private void PlayExplosionClip(AudioSource source, Vector3 position, Transform root)
        {
            if (source == null || source.clip == null)
                return;
            explosionVoices.RemoveAll(voice => voice == null || !voice.isPlaying);
            if (explosionVoices.Count >= 8)
                return;
            var emitter = new GameObject("Remote explosion audio");
            emitter.transform.SetParent(root, false);
            emitter.transform.position = position;
            AudioSource audio = NewAudio(emitter);
            audio.clip = source.clip;
            audio.volume = Mathf.Clamp(source.volume * 0.75f, 0f, 0.75f) /
                Mathf.Sqrt(1f + explosionVoices.Count);
            audio.Play();
            explosionVoices.Add(audio);
            Object.Destroy(emitter, Mathf.Max(0.2f, source.clip.length / Mathf.Max(0.01f, Mathf.Abs(audio.pitch))));
        }

        private static AudioSource NewAudio(GameObject root)
        {
            var audio = root.AddComponent<AudioSource>();
            audio.playOnAwake = false;
            audio.spatialBlend = 1f;
            audio.rolloffMode = AudioRolloffMode.Logarithmic;
            audio.minDistance = 8f;
            audio.maxDistance = 400f;
            audio.dopplerLevel = 0f;
            return audio;
        }

        public void Update(Transform root, float now, VehicleVisualLink vehicles)
        {
            removed.Clear();
            float delta = Time.unscaledDeltaTime;
            foreach (var entry in flights)
            {
                Flight flight = entry.Value;
                Vector3 correction = flight.Correction * (1f - Mathf.Exp(-30f * delta));
                Vector3 step = flight.Velocity * delta + correction;
                if (now >= flight.Expiry || now >= flight.MotionDeadline ||
                    (flight.ClipAtGeometry && step.sqrMagnitude > 0.000001f &&
                    Physics.Raycast(flight.Position, step.normalized, step.magnitude,
                        Projectile.HIT_MASK_STATIC_LEVEL_GEOMETRY, QueryTriggerInteraction.Ignore)))
                {
                    removed.Add(entry.Key);
                    continue;
                }
                Quaternion rotation = flight.TargetRotation.HasValue
                    ? Quaternion.Slerp(flight.Rotation, flight.TargetRotation.Value, 1f - Mathf.Exp(-30f * delta))
                    : Direction(flight.Velocity);
                flight.Rotation = rotation;
                if (flight.Model == null)
                    flight.Model = Spawn(flight.Template, root, flight.Position, rotation, false);
                flight.Position += step;
                flight.Correction -= correction;
                flight.Velocity += Physics.gravity * (delta * flight.Gravity);
                if (flight.Model != null)
                {
                    flight.Model.transform.position = flight.Position;
                    if (flight.TargetRotation.HasValue || flight.Velocity.sqrMagnitude > 0.01f)
                        flight.Model.transform.rotation = rotation;
                }
            }
            foreach (int id in removed)
                End(id);
            for (int i = pending.Count - 1; i >= 0; --i)
            {
                Effect effect = pending[i];
                if (effect.Template.BuiltAt == Time.frameCount)
                    continue;
                GameObject instance = Spawn(effect.Template, root, effect.Position, effect.Rotation, true, effect.OneBurst);
                if (instance != null)
                {
                    KeepEffect(instance, effect.Lifetime, effect.OneBurst);
                    if (effect.StopSmoke >= 0f && effect.StopSmoke < effect.Lifetime)
                        smokeStops.Add((instance, Time.time + effect.StopSmoke));
                }
                pending.RemoveAt(i);
            }
            for (int i = smokeStops.Count - 1; i >= 0; i--)
            {
                var smoke = smokeStops[i];
                if (smoke.Instance != null && Time.time < smoke.StopAt)
                    continue;
                if (smoke.Instance != null)
                    foreach (ParticleSystem particle in smoke.Instance.GetComponentsInChildren<ParticleSystem>())
                        particle.Stop(false, ParticleSystemStopBehavior.StopEmitting);
                smokeStops.RemoveAt(i);
            }
            removed.Clear();
            foreach (var entry in voices)
            {
                Voice voice = entry.Value;
                bool remove = voice.Source == null || (voice.Mounted && vehicles.IsControlledLocally(voice.VehicleId));
                if (!remove && voice.Mounted && voice.FireLoop && vehicles.HasDestroyedVehicle(voice.VehicleId))
                {
                    if (voice.FixedTurret)
                        remove = true;
                    else
                        BeginMountedFade(voice, now);
                }
                if (!remove && now >= voice.Expires)
                {
                    if (voice.Mounted && !voice.FixedTurret && voice.FireLoop && voice.Source.isPlaying && voice.FadeUntil == 0f)
                        BeginMountedFade(voice, now);
                    else
                        remove = true;
                }
                if (!remove)
                    continue;
                if (voice.Source != null)
                {
                    voice.Source.Stop();
                    Object.Destroy(voice.Source.gameObject);
                }
                removed.Add(entry.Key);
            }
            foreach (int id in removed)
                voices.Remove(id);
            float gain = 1f / Mathf.Sqrt(Mathf.Max(1, voices.Count));
            foreach (Voice voice in voices.Values)
            {
                float fade = voice.FadeUntil > 0f ? Mathf.Clamp01((voice.FadeUntil - now) / MountedLoopFadeSeconds) : 1f;
                voice.Source.volume = voice.Volume * (voice.Mounted ? fade : gain);
            }
        }

        private void KeepEffect(GameObject effect, float lifetime, bool oneBurst)
        {
            if (oneBurst)
            {
                while (effects.Count >= 48)
                    Object.Destroy(effects.Dequeue());
                effects.Enqueue(effect);
            }
            else
            {
                explosionEffects.RemoveAll(instance => instance == null);
                if (explosionEffects.Count >= 128)
                {
                    Object.Destroy(explosionEffects[0]);
                    explosionEffects.RemoveAt(0);
                }
                explosionEffects.Add(effect);
            }
            Object.Destroy(effect, lifetime);
        }

        public void Clear()
        {
            flights.Clear();
            voices.Clear();
            pending.Clear();
            effects.Clear();
            explosionEffects.Clear();
            smokeStops.Clear();
            explosionVoices.Clear();
            templates.Clear();
            assets = new CombatAssets();
            stage = null;
        }

        private sealed class Flight
        {
            public Template Template;
            public GameObject Model;
            public Vector3 Position, Velocity, Correction;
            public Quaternion Rotation;
            public Quaternion? TargetRotation;
            public float Gravity, Expiry, MotionDeadline;
            public bool ClipAtGeometry;
        }

        private sealed class Voice
        {
            public bool Mounted;
            public bool FixedTurret;
            public bool FireLoop;
            public int VehicleId;
            public AudioSource AudioTemplate;
            public AudioSource Source;
            public float Expires;
            public float Volume;
            public float FadeUntil;
            public float LastOneShot = float.NegativeInfinity;
        }

        private sealed class Template
        {
            public GameObject Object;
            public int BuiltAt;
            public bool? Safe;
            public bool Flight;
        }

        private sealed class Effect
        {
            public Template Template;
            public Vector3 Position;
            public Quaternion Rotation;
            public float Lifetime;
            public bool OneBurst;
            public float StopSmoke;
        }
    }
}
