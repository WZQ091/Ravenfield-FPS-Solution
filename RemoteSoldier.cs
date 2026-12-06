using UnityEngine;

namespace Ravenfield.BotDiagnostics
{
    // A visual-only proxy while alive. Only corpses enter Unity's physics simulation.
    internal sealed class RemoteSoldier
    {
        private readonly Transform[] parts = new Transform[6];
        private readonly NativeSoldierVisual nativeVisual;

        public Transform Transform { get; }
        public bool UsesNativeModel => nativeVisual != null;
        internal void AlignOccupantHitbox(RemoteBotDamageTarget target)
        {
            if (target != null && nativeVisual != null && nativeVisual.TryGetHitboxPose(out Vector3 hips, out Vector3 head))
                target.AlignExposedOccupant(hips, head);
        }
        internal void ApplyActorTrigger(int trigger) => nativeVisual?.ApplyActorTrigger(trigger);
        internal void BeginLocalRagdoll(bool dropsAmmo) => nativeVisual?.BeginLocalRagdoll(dropsAmmo);
 
        public RemoteSoldier(Transform parent, int team, Material uniform, Material equipment)
        {
            Transform = new GameObject("Remote soldier").transform;
            Transform.SetParent(parent, false);
            nativeVisual = NativeSoldierVisual.Create(Transform, team);
            AddPart(0, "Torso", PrimitiveType.Cube, new Vector3(0, 1.22f, 0),
                Vector3.zero, new Vector3(0.48f, 0.63f, 0.29f), uniform);
            AddPart(1, "Helmet", PrimitiveType.Sphere, new Vector3(0, 1.53f, 0),
                new Vector3(0, 0.16f, 0.035f), new Vector3(0.34f, 0.34f, 0.37f), equipment);
            for (int side = 0; side < 2; ++side)
            {
                float sign = side == 0 ? -1f : 1f;
                AddPart(2 + side, "Arm", PrimitiveType.Capsule, new Vector3(0.32f * sign, 1.47f, 0),
                    new Vector3(0, -0.27f, 0), new Vector3(0.16f, 0.29f, 0.16f), uniform);
                AddPart(4 + side, "Leg", PrimitiveType.Capsule, new Vector3(0.13f * sign, 0.94f, 0),
                    new Vector3(0, -0.44f, 0), new Vector3(0.21f, 0.46f, 0.22f), uniform);
            }
        }

        private void AddPart(int index, string name, PrimitiveType shape, Vector3 pivot,
            Vector3 center, Vector3 scale, Material material)
        {
            var part = new GameObject(name).transform;
            part.SetParent(Transform, false);
            part.localPosition = pivot;
            GameObject mesh = GameObject.CreatePrimitive(shape);
            mesh.layer = 2; // Ignore Raycast: visual corpses are not local hit targets.
            mesh.transform.SetParent(part, false);
            mesh.transform.localPosition = center;
            mesh.transform.localScale = scale;
            Renderer renderer = mesh.GetComponent<Renderer>();
            renderer.sharedMaterial = material;
            renderer.enabled = nativeVisual == null;
            Collider collider = mesh.GetComponent<Collider>();
            collider.enabled = false;
            parts[index] = part;
        }

        public void SetWeapon(uint key) => nativeVisual?.SetWeapon(key);

        internal void ReceiveNativePose(byte[] packet, int offset, float time, bool ragdoll) =>
            nativeVisual?.ReceiveNativePose(packet, offset, time, ragdoll);

        public void Animate(float renderTime, int state, Vector2? hostMovement, float aimLayer, int seatPose) =>
            nativeVisual?.Animate(renderTime, state, hostMovement, aimLayer, seatPose, Transform);
    }
}
