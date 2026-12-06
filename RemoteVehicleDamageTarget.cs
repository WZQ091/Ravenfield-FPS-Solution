using System.Collections.Generic;
using UnityEngine;

namespace Ravenfield.BotDiagnostics
{
    internal sealed class RemoteVehicleDamageTarget : Hurtable
    {
        private int vehicleId;
        internal int VehicleId => vehicleId;
        private Vehicle.ArmorRating armor;
        private readonly Dictionary<Collider, Collider> bodyToHitbox = new Dictionary<Collider, Collider>();

        internal static RemoteVehicleDamageTarget Create(Transform parent, Vehicle source, int id)
        {
            var root = new GameObject("Remote vehicle hitboxes");
            root.transform.SetParent(parent, false);
            var target = root.AddComponent<RemoteVehicleDamageTarget>();
            target.vehicleId = id;
            target.armor = source.armorDamagedBy;
            foreach (Collider original in source.GetComponentsInChildren<Collider>(true))
            {
                if (!original.enabled || original.isTrigger ||
                    original.GetComponentInParent<Vehicle>(true) != source ||
                    original.GetComponentInParent<Actor>(true) != null ||
                    original.GetComponentInParent<Weapon>(true) != null)
                    continue;
                bool present = true;
                for (Transform child = original.transform; child != source.transform; child = child.parent)
                    if (!child.gameObject.activeSelf)
                    {
                        present = false;
                        break;
                    }
                if (!present)
                    continue;
                if (!(original is BoxCollider) && !(original is SphereCollider) &&
                    !(original is CapsuleCollider) && !(original is MeshCollider mesh && mesh.sharedMesh != null))
                    continue;

                var part = new GameObject("Remote hull");
                part.layer = Hitbox.LAYER;
                part.transform.SetParent(root.transform, false);
                Transform originalTransform = original.transform;
                part.transform.localPosition = Quaternion.Inverse(source.transform.rotation) *
                    (originalTransform.position - source.transform.position);
                part.transform.localRotation = Quaternion.Inverse(source.transform.rotation) * originalTransform.rotation;
                part.transform.localScale = originalTransform.lossyScale;
                Collider collider = CopyShape(original, part);
                collider.isTrigger = Physics.queriesHitTriggers && (!(collider is MeshCollider shape) || shape.convex);
                var hitbox = part.AddComponent<Hitbox>();
                hitbox.parent = target;
                hitbox.team = -1;
                hitbox.multiplier = 1f;

                var body = new GameObject("Remote vehicle collision");
                body.layer = Vehicle.LAYER;
                body.transform.SetParent(part.transform, false);
                target.bodyToHitbox.Add(CopyShape(original, body), collider);
            }
            return target;
        }

        private static Collider CopyShape(Collider original, GameObject part)
        {
            Collider collider;
            if (original is SphereCollider originalSphere)
            {
                var copy = part.AddComponent<SphereCollider>();
                copy.center = originalSphere.center;
                copy.radius = originalSphere.radius;
                collider = copy;
            }
            else if (original is CapsuleCollider originalCapsule)
            {
                var copy = part.AddComponent<CapsuleCollider>();
                copy.center = originalCapsule.center;
                copy.radius = originalCapsule.radius;
                copy.height = originalCapsule.height;
                copy.direction = originalCapsule.direction;
                collider = copy;
            }
            else if (original is BoxCollider originalBox)
            {
                var copy = part.AddComponent<BoxCollider>();
                copy.center = originalBox.center;
                copy.size = originalBox.size;
                collider = copy;
            }
            else
            {
                var originalMesh = (MeshCollider)original;
                var copy = part.AddComponent<MeshCollider>();
                copy.convex = originalMesh.convex;
                copy.sharedMesh = originalMesh.sharedMesh;
                collider = copy;
            }
            collider.sharedMaterial = original.sharedMaterial;
            return collider;
        }

        internal bool TryResolveHullHit(Ray ray, ref RaycastHit hit)
        {
            if (!bodyToHitbox.TryGetValue(hit.collider, out Collider hitbox))
                return true;
            if (!hitbox.Raycast(ray, out RaycastHit adjusted, hit.distance + 0.05f))
                return false;
            hit = adjusted;
            return true;
        }

        public override bool Damage(DamageInfo damage)
        {
            Vehicle.ArmorRating rating = Vehicle.ArmorRating.SmallArms;
            if (damage.sourceWeapon?.configuration?.projectilePrefab != null)
            {
                Projectile projectile = damage.sourceWeapon.configuration.projectilePrefab.GetComponent<Projectile>();
                if (projectile != null)
                    rating = projectile.armorDamage;
            }
            return Claim(damage, rating);
        }

        internal bool Claim(DamageInfo damage, Vehicle.ArmorRating rating) =>
            isActiveAndEnabled && rating >= armor && BotDiagnosticsPlugin.SendRemoteVehicleDamage(vehicleId, damage);
    }
}
