using UnityEngine;

namespace Ravenfield.BotDiagnostics
{
    internal sealed class RemoteBotDamageTarget : Hurtable
    {
        private CapsuleCollider capsule;
        private int actorIndex;
        private float deathTimestamp;
        private bool seated;

        public static RemoteBotDamageTarget Create(Transform parent, int id, int team)
        {
            var body = new GameObject("Remote Bot hitbox");
            body.layer = Hitbox.LAYER;
            body.transform.SetParent(parent, false);
            var target = body.AddComponent<RemoteBotDamageTarget>();
            target.actorIndex = id;
            target.team = team;
            target.capsule = body.AddComponent<CapsuleCollider>();
            target.capsule.radius = 0.32f;
            target.capsule.isTrigger = false;
            var hitbox = body.AddComponent<Hitbox>();
            hitbox.parent = target;
            hitbox.team = team;
            hitbox.multiplier = 1f;
            return target;
        }

        public void UpdateState(float timestamp, int state)
        {
            deathTimestamp = timestamp;
            capsule.enabled = (state & RealBotSnapshot.EnclosedSeat) == 0;
            float height = (state & RealBotSnapshot.Prone) != 0 ? 0.75f :
                (state & (RealBotSnapshot.Crouched | RealBotSnapshot.Seated)) != 0 ? 1.2f : 1.8f;
            capsule.height = height;
            capsule.center = new Vector3(0f, height * 0.5f, 0f);
            seated = (state & (RealBotSnapshot.Seated | RealBotSnapshot.Prone | RealBotSnapshot.LiveRagdoll)) != 0;
            // The remote hitbox is independent of the native vehicle hull and uses the infantry raycast layer.
            gameObject.layer = Hitbox.LAYER;
            transform.localPosition = Vector3.zero;
            transform.localRotation = Quaternion.identity;
        }

        internal void AlignExposedOccupant(Vector3 hips, Vector3 head)
        {
            if (!seated || !capsule.enabled)
                return;
            Vector3 torso = head - hips;
            if (torso.sqrMagnitude < 0.01f)
                return;
            Vector3 lower = hips - torso * 0.65f;
            transform.SetPositionAndRotation((lower + head) * 0.5f, Quaternion.FromToRotation(Vector3.up, torso));
            capsule.center = Vector3.zero;
            capsule.height = (head - lower).magnitude + capsule.radius * 2f;
        }

        public Vector3 DamageCenter => transform.TransformPoint(capsule.center);

        internal bool Raycast(Ray ray, float distance, out RaycastHit hit)
        {
            hit = default;
            return isActiveAndEnabled && capsule.enabled && capsule.Raycast(ray, out hit, distance);
        }

        public override bool Damage(DamageInfo info) =>
            isActiveAndEnabled && capsule.enabled && BotDiagnosticsPlugin.SendRemoteBotDamage(actorIndex, deathTimestamp, info);
    }
}
