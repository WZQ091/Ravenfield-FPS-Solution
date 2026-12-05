using UnityEngine;

namespace Ravenfield.BotDiagnostics
{
    internal sealed class RemoteCorpseIdentity : MonoBehaviour
    {
        private Rigidbody mainBody;
        private Actor actor;

        public static void Bind(GameObject corpse, Rigidbody mainBody, int team, bool dropsAmmo)
        {
            if (mainBody == null)
                return;
            var storage = new GameObject("Corpse actor identity");
            storage.SetActive(false);
            storage.transform.SetParent(corpse.transform, false);
            var identity = storage.AddComponent<RemoteCorpseIdentity>();
            identity.mainBody = mainBody;
            identity.actor = storage.AddComponent<Actor>();
            identity.actor.dead = true;
            identity.actor.aiControlled = true;
            identity.actor.team = team;
            identity.actor.dropsAmmoOnKick = dropsAmmo;
            var ragdoll = storage.AddComponent<ActiveRaggy>();
            ragdoll.rigidbodies = new[] { mainBody };
            identity.actor.ragdoll = ragdoll;

            foreach (Hitbox hitbox in corpse.GetComponentsInChildren<Hitbox>(true))
            {
                hitbox.parent = identity.actor;
                hitbox.team = team;
            }
        }

        internal static bool TryGetCenter(Actor actor, out Vector3 center)
        {
            var identity = actor.GetComponent<RemoteCorpseIdentity>();
            center = identity != null && identity.mainBody != null ? identity.mainBody.worldCenterOfMass : Vector3.zero;
            return identity != null && identity.mainBody != null;
        }

        public void ApplyExplosion(ExplosionInfo explosion)
        {
            if (mainBody == null || actor == null || !mainBody.gameObject.activeInHierarchy)
                return;
            Vector3 position = mainBody.worldCenterOfMass;
            float range = explosion.configuration.damageRange;
            if ((position - explosion.point).sqrMagnitude <= range * range)
                actor.ApplyRigidbodyForce(ActorManager.EvaluateExplosionDamage(explosion, position, false).impactForce);
        }
    }
}
