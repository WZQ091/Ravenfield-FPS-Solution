using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace Ravenfield.BotDiagnostics
{
    internal sealed class NativeSoldierVisual
    {
        private readonly Animator animator;
        private readonly SkinnedMeshRenderer mesh;
        private Transform hips;
        private Transform head;

        internal bool TryGetHitboxPose(out Vector3 hipsPosition, out Vector3 headPosition)
        {
            if (hips == null && animator.isHuman && animator.avatar != null && animator.avatar.isValid)
            {
                hips = animator.GetBoneTransform(HumanBodyBones.Hips);
                head = animator.GetBoneTransform(HumanBodyBones.Head);
            }
            hipsPosition = hips != null ? hips.position : Vector3.zero;
            headPosition = head != null ? head.position : Vector3.zero;
            return hips != null && head != null;
        }
        internal void ApplyActorTrigger(int trigger)
        {
            if (animator != null && animator.isActiveAndEnabled)
                animator.SetTrigger(trigger);
        }
        private readonly Transform weaponSocket;
        private readonly MeshRenderer parachute;
        private readonly Animation parachuteAnimation;
        private bool parachuteOpen;
        private GameObject heldWeapon;
        private uint weaponKey;
        private NativeBonePose streamedPose;
        private readonly ActiveRaggy originalRagdoll;
        private readonly Dictionary<Transform, Transform> animatedBones;
        private readonly int team;
        private static readonly AccessTools.FieldRef<ActiveRaggy, List<Transform>> OriginalAnimatedBones =
            AccessTools.FieldRefAccess<ActiveRaggy, List<Transform>>("animatedTransforms");
        private static readonly AccessTools.FieldRef<ActiveRaggy, List<Transform>> OriginalPhysicsBones =
            AccessTools.FieldRefAccess<ActiveRaggy, List<Transform>>("ragdollTransforms");

        private NativeSoldierVisual(Animator animator, SkinnedMeshRenderer mesh, Transform weaponSocket,
            MeshRenderer parachute, Animation parachuteAnimation, ActiveRaggy originalRagdoll,
            Dictionary<Transform, Transform> animatedBones, int team)
        {
            this.animator = animator;
            this.mesh = mesh;
            this.weaponSocket = weaponSocket;
            this.parachute = parachute;
            this.parachuteAnimation = parachuteAnimation;
            this.originalRagdoll = originalRagdoll;
            this.animatedBones = animatedBones;
            this.team = team;
        }

        public static NativeSoldierVisual Create(Transform parent, int team)
        {
            ActorManager manager = ActorManager.instance;
            Actor source = manager != null && manager.actorPrefab != null
                ? manager.actorPrefab.GetComponentInChildren<Actor>(true) : null;
            if (!TryGetRig(source, out Animator original, out SkinnedMeshRenderer originalMesh))
            {
                source = manager != null ? manager.player : null;
                if (!TryGetRig(source, out original, out originalMesh))
                    return null;
            }

            var model = new GameObject("Native soldier visual");
            model.transform.SetParent(parent, false);
            model.SetActive(false);
            var bones = new Dictionary<Transform, Transform> { [source.transform] = model.transform };
            Transform rig = CopyTransform(original.transform, bones);
            foreach (Transform child in original.GetComponentsInChildren<Transform>(true))
                CopyTransform(child, bones);

            Transform meshTransform = CopyTransform(originalMesh.transform, bones);
            var mesh = meshTransform.gameObject.AddComponent<SkinnedMeshRenderer>();
            mesh.sharedMesh = originalMesh.sharedMesh;
            mesh.sharedMaterials = originalMesh.sharedMaterials;
            mesh.localBounds = originalMesh.localBounds;
            mesh.rootBone = CopyTransform(originalMesh.rootBone, bones);
            Transform[] meshBones = originalMesh.bones;
            for (int i = 0; i < meshBones.Length; ++i)
                meshBones[i] = CopyTransform(meshBones[i], bones);
            mesh.bones = meshBones;
            if (mesh.rootBone != null)
                ActorManager.ApplyGlobalTeamSkin(mesh, team);

            MeshRenderer chute = null;
            Animation chuteAnimation = null;
            MeshRenderer originalChute = source.parachuteRenderer;
            if (originalChute == null && source.parachuteParent != null)
                originalChute = source.parachuteParent.GetComponentInChildren<MeshRenderer>(true);
            if (originalChute != null && originalChute.transform.IsChildOf(source.transform) &&
                originalChute.GetComponent<MeshFilter>() is MeshFilter originalChuteMesh)
            {
                GameObject target = CopyTransform(originalChute.transform, bones).gameObject;
                target.AddComponent<MeshFilter>().sharedMesh = originalChuteMesh.sharedMesh;
                chute = target.AddComponent<MeshRenderer>();
                chute.sharedMaterials = originalChute.sharedMaterials;
                chute.enabled = false;
                Animation originalAnimation = source.parachuteAnimation;
                if (originalAnimation != null && originalAnimation.clip != null &&
                    originalAnimation.transform.IsChildOf(source.transform))
                {
                    chuteAnimation = CopyTransform(originalAnimation.transform, bones).gameObject.AddComponent<Animation>();
                    chuteAnimation.playAutomatically = false;
                    chuteAnimation.AddClip(originalAnimation.clip, originalAnimation.clip.name);
                    chuteAnimation.clip = originalAnimation.clip;
                }
            }

            Transform sourceSocket = source.controller is AiActorController ai ? ai.TpWeaponParent() : null;
            Transform socket = sourceSocket != null && sourceSocket.IsChildOf(source.transform)
                ? CopyTransform(sourceSocket, bones) : null;
            var animator = rig.gameObject.AddComponent<Animator>();
            animator.avatar = original.avatar;
            animator.runtimeAnimatorController = original.runtimeAnimatorController;
            animator.applyRootMotion = false;
            animator.fireEvents = false;
            animator.cullingMode = AnimatorCullingMode.CullUpdateTransforms;
            model.SetActive(true);
            animator.SetBool(Actor.ANIM_PAR_UNARMED, true);
            if (socket == null && animator.isHuman && animator.avatar != null && animator.avatar.isValid)
                socket = animator.GetBoneTransform(HumanBodyBones.RightHand);
            return new NativeSoldierVisual(animator, mesh, socket, chute, chuteAnimation,
                source.ragdoll != null ? source.ragdoll : source.GetComponentInChildren<ActiveRaggy>(true), bones, team);
        }

        private static bool TryGetRig(Actor actor, out Animator animator, out SkinnedMeshRenderer mesh)
        {
            animator = actor != null ? actor.animator : null;
            mesh = null;
            if (animator == null || animator.runtimeAnimatorController == null)
                return false;

            // Actor.Awake fills skinnedRenderer on instantiated actors, not on the prefab asset.
            mesh = actor.skinnedRenderer;
            if (mesh == null)
                mesh = animator.GetComponentInChildren<SkinnedMeshRenderer>();
            if (mesh == null)
                mesh = animator.GetComponentInChildren<SkinnedMeshRenderer>(true);
            return mesh != null && mesh.rootBone != null;
        }

        private static Transform CopyTransform(Transform source, Dictionary<Transform, Transform> bones)
        {
            if (source == null)
                return null;
            if (bones.TryGetValue(source, out Transform copy))
                return copy;

            copy = new GameObject(source.name).transform;
            bones.Add(source, copy);
            copy.SetParent(CopyTransform(source.parent, bones), false);
            copy.localPosition = source.localPosition;
            copy.localRotation = source.localRotation;
            copy.localScale = source.localScale;
            return copy;
        }

        public void SetWeapon(uint key)
        {
            if (weaponKey == key)
                return;

            weaponKey = key;
            if (heldWeapon != null)
            {
                heldWeapon.SetActive(false);
                Object.Destroy(heldWeapon);
            }
            heldWeapon = RemoteWeaponVisual.Create(weaponSocket, key, out int pose);
            animator.SetBool(Actor.ANIM_PAR_UNARMED, key == 0);
            animator.SetInteger(Actor.ANIM_PAR_POSE_TYPE, pose);
        }

        public void ReceiveNativePose(byte[] packet, int offset, float time, bool ragdoll)
        {
            if (streamedPose == null)
            {
                streamedPose = new NativeBonePose(animator);
                animator.enabled = false;
            }
            streamedPose.Push(packet, offset, time, ragdoll);
        }

        public void Animate(float renderTime, int state, Vector2? hostMovement, float aimLayer, int seatPose, Transform root)
        {
            bool parachuting = (state & RealBotSnapshot.Parachuting) != 0;
            UpdateParachute(parachuting);
            if (streamedPose != null)
            {
                streamedPose.Apply(renderTime, root);
                return;
            }

            // Older replay packets carry native Animator inputs.
            animator.SetBool(Actor.ANIM_PAR_PARACHUTE, parachuting);
            animator.SetBool(Actor.ANIM_PAR_FALLING, (state & RealBotSnapshot.Falling) != 0);
            animator.SetBool(Actor.ANIM_PAR_SEATED, (state & RealBotSnapshot.Seated) != 0);
            animator.SetInteger(Actor.ANIM_PAR_SEATED_TYPE, seatPose);
            animator.SetBool(Actor.ANIM_PAR_MOVING, (state & RealBotSnapshot.Moving) != 0);
            if (hostMovement.HasValue)
            {
                animator.SetFloat(Actor.ANIM_PAR_MOVEMENT_X, hostMovement.Value.x);
                animator.SetFloat(Actor.ANIM_PAR_MOVEMENT_Y, hostMovement.Value.y);
            }
            animator.SetBool(Actor.ANIM_PAR_CROUCHED, (state & RealBotSnapshot.Crouched) != 0);
            animator.SetBool(Actor.ANIM_PAR_PRONE, (state & RealBotSnapshot.Prone) != 0);
            animator.SetBool(Actor.ANIM_PAR_RELOADING, (state & RealBotSnapshot.Reloading) != 0);
            animator.SetBool(Actor.ANIM_PAR_SPRINTING, (state & RealBotSnapshot.Sprinting) != 0);
            if (animator.layerCount > 1)
                animator.SetLayerWeight(1, aimLayer);
        }

        private void UpdateParachute(bool open)
        {
            if (parachuteOpen == open)
                return;
            parachuteOpen = open;
            if (parachute != null)
                parachute.enabled = open;
            if (parachuteAnimation != null)
            {
                parachuteAnimation.Stop();
                if (open)
                    parachuteAnimation.Play();
            }
        }


        internal void BeginLocalRagdoll(bool dropsAmmo)
        {
            SetWeapon(0);
            UpdateParachute(false);
            if (originalRagdoll == null || originalRagdoll.ragdollObject == null)
            {
                animator.SetBool(Actor.ANIM_PAR_DEAD, true);
                return;
            }

            Transform original = originalRagdoll.ragdollObject.transform;
            var staging = new GameObject("Inactive native corpse");
            staging.SetActive(false);
            staging.transform.SetParent(animator.transform.parent, false);
            GameObject corpse = Object.Instantiate(original.gameObject, staging.transform, false);
            corpse.SetActive(false);
            foreach (MonoBehaviour behaviour in corpse.GetComponentsInChildren<MonoBehaviour>(true))
                if (behaviour != null && !(behaviour is Hitbox))
                    Object.Destroy(behaviour);
            foreach (SkinnedMeshRenderer renderer in corpse.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                ActorManager.ApplyGlobalTeamSkin(renderer, team);
                renderer.enabled = true;
            }

            List<Transform> animated = OriginalAnimatedBones(originalRagdoll);
            List<Transform> physics = OriginalPhysicsBones(originalRagdoll);
            for (int i = 0; animated != null && physics != null && i < Mathf.Min(animated.Count, physics.Count); i++)
            {
                if (animated[i] == null || !animatedBones.TryGetValue(animated[i], out Transform pose))
                    continue;
                Transform joint = FindClonedBone(physics[i], original, corpse.transform);
                if (joint != null)
                    joint.SetPositionAndRotation(pose.position, pose.rotation);
            }
            mesh.enabled = false;
            animator.enabled = false;
            corpse.transform.SetParent(staging.transform.parent, true);
            Rigidbody mainBody = null;
            if (originalRagdoll.rigidbodies != null && originalRagdoll.rigidbodies.Length > 0 &&
                originalRagdoll.rigidbodies[0] != null)
            {
                Transform mainBone = FindClonedBone(originalRagdoll.rigidbodies[0].transform, original, corpse.transform);
                mainBody = mainBone != null ? mainBone.GetComponent<Rigidbody>() : null;
            }
            RemoteCorpseIdentity.Bind(corpse,
                mainBody != null ? mainBody : corpse.GetComponentInChildren<Rigidbody>(true), team, dropsAmmo);
            Object.Destroy(staging);
            ActorManager.instance.StartCoroutine(EnableCorpse(corpse));
        }

        private static System.Collections.IEnumerator EnableCorpse(GameObject corpse)
        {
            yield return null;
            if (corpse != null)
                corpse.SetActive(true);
        }

        private static Transform FindClonedBone(Transform bone, Transform source, Transform clone)
        {
            if (bone == source)
                return clone;
            if (bone == null || bone.parent == null)
                return null;
            Transform parent = FindClonedBone(bone.parent, source, clone);
            return parent != null ? parent.GetChild(bone.GetSiblingIndex()) : null;
        }
    }
}

