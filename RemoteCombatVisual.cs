using System;
using System.Collections.Generic;
using BepInEx.Logging;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Ravenfield.BotDiagnostics
{
    internal sealed class RemoteCombatVisual
    {
        private readonly ManualLogSource log;
        private CombatAssets assets = new CombatAssets();
        private readonly Dictionary<int, Flight> flights = new Dictionary<int, Flight>();
        private readonly Dictionary<int, Voice> voices = new Dictionary<int, Voice>();
        private readonly Dictionary<(GameObject, bool), Template> templates = new Dictionary<(GameObject, bool), Template>();
        private readonly List<Effect> pending = new List<Effect>();
        private readonly Queue<GameObject> effects = new Queue<GameObject>();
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
                            QueueParticle(vehicle.deathParticles, vehicle.transform, frame.Position, Quaternion.Euler(frame.Vector), root, 6f);
                            AudioSource audio = CombatAssets.VehicleDeathAudio(vehicle);
                            PlayExplosionClip(audio, frame.Position, root);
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
                                QueueEffect(muzzle.gameObject, frame.Position, Quaternion.Euler(frame.Vector), root, 0.65f);
                        }
                        break;
                    case CombatEvent.StopLoop:
                        if (voices.TryGetValue(frame.Id, out Voice voice) && voice.Source != null && voice.Source.loop)
                            voice.Source.Stop();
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
            flight.MotionDeadline = now + 0.7f;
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
            if (!useExtra || impact == null || !impact.transform.IsChildOf(extra.transform))
                QueueParticle(impact, prefab.transform, frame.Position, rotation, root, 6f);
            if (useExtra)
                QueueRelative(extra, prefab.transform, frame.Position, rotation, root, 6f);
            AudioSource sound = explosive != null ? CombatAssets.ExplosionAudio(explosive) : null;
            PlayExplosionClip(sound != null ? sound : prefab.GetComponent<AudioSource>(), frame.Position, root);
            if (!reportedExplosion)
            {
                reportedExplosion = true;
                log.LogInfo($"Remote combat explosion received | native asset={prefab.name}");
            }
        }

        private void QueueParticle(ParticleSystem particle, Transform source, Vector3 position,
            Quaternion rotation, Transform root, float lifetime)
        {
            if (particle != null)
                QueueRelative(particle.gameObject, source, position, rotation, root, lifetime);
        }

        private void QueueRelative(GameObject effect, Transform source, Vector3 position,
            Quaternion rotation, Transform root, float lifetime)
        {
            Quaternion original = Quaternion.Inverse(source.rotation);
            QueueEffect(effect, position + rotation * (original * (effect.transform.position - source.position)),
                rotation * original * effect.transform.rotation, root, lifetime);
        }

        private void QueueEffect(GameObject asset, Vector3 position, Quaternion rotation, Transform root, float lifetime)
        {
            if (pending.Count >= 64)
                return;
            pending.Add(new Effect { Template = GetTemplate(asset, false, root), Position = position, Rotation = rotation, Lifetime = lifetime });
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
            bool mounted = frame.Vector.x == 1f;
            int vehicleId = mounted ? unchecked((int)(((uint)(frame.Vector.y * 65536f) << 16) |
                (uint)(frame.Vector.z * 65536f))) : 0;
            if (mounted && vehicles.IsControlledLocally(vehicleId))
            {
                if (voices.TryGetValue(frame.Id, out Voice previous) && previous.Source != null)
                    previous.Source.Stop();
                return;
            }
            if (!assets.Clips.TryGetValue(frame.Asset, out AudioClip clip) || clip == null)
                return;
            if (!voices.TryGetValue(frame.Id, out Voice voice))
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
            voice.Mounted = mounted;
            voice.VehicleId = vehicleId;
            if (voice.Mounted && voice.AudioKey != frame.Asset &&
                assets.MountedAudio.TryGetValue(frame.Asset, out AudioSource original) && original != null)
            {
                CopyMountedAudio(original, audio);
                voice.AudioKey = frame.Asset;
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
            voice.Expires = now + (loop ? 0.55f : Mathf.Clamp(clip.length + 0.15f, 0.2f, 8f));
            if (loop && audio.loop && audio.isPlaying && audio.clip == clip)
                return; // Moving/updating a loop never restarts it.
            if (!loop && now - voice.LastOneShot < 0.025f)
                return;
            if (!loop)
                voice.LastOneShot = now;
            audio.Stop();
            audio.clip = clip;
            audio.loop = loop;
            audio.Play();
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
            if (source.rolloffMode == AudioRolloffMode.Custom)
                target.SetCustomCurve(AudioSourceCurveType.CustomRolloff, source.GetCustomCurve(AudioSourceCurveType.CustomRolloff));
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
            KeepEffect(emitter, Mathf.Clamp(source.clip.length, 0.2f, 8f));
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
                GameObject instance = Spawn(effect.Template, root, effect.Position, effect.Rotation, true, effect.Lifetime < 1f);
                if (instance != null)
                    KeepEffect(instance, effect.Lifetime);
                pending.RemoveAt(i);
            }
            removed.Clear();
            foreach (var entry in voices)
                if (entry.Value.Source == null || now >= entry.Value.Expires ||
                    (entry.Value.Mounted && vehicles.IsControlledLocally(entry.Value.VehicleId)))
                {
                    if (entry.Value.Source != null)
                        Object.Destroy(entry.Value.Source.gameObject);
                    removed.Add(entry.Key);
                }
            foreach (int id in removed)
                voices.Remove(id);
            float gain = 1f / Mathf.Sqrt(Mathf.Max(1, voices.Count));
            foreach (Voice voice in voices.Values)
                voice.Source.volume = voice.Mounted ? voice.Volume : voice.Volume * gain;
        }

        private void KeepEffect(GameObject effect, float lifetime)
        {
            while (effects.Count >= 48)
                Object.Destroy(effects.Dequeue());
            effects.Enqueue(effect);
            Object.Destroy(effect, lifetime);
        }

        public void Clear()
        {
            flights.Clear();
            voices.Clear();
            pending.Clear();
            effects.Clear();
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
            public int VehicleId;
            public uint AudioKey;
            public AudioSource Source;
            public float Expires;
            public float Volume;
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
        }
    }
}
