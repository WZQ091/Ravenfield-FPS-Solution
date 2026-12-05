using System;
using UnityEngine;

namespace Ravenfield.BotDiagnostics
{
    internal static class RemoteWeaponVisual
    {
        public static uint Key(WeaponManager.WeaponEntry entry)
        {
            if (entry == null || entry.prefab == null)
                return 0;

            // A stable identifier across game processes, independent of the workshop list order.
            uint hash = 2166136261;
            foreach (char character in entry.name ?? string.Empty)
                hash = unchecked((hash ^ character) * 16777619);
            hash = unchecked((hash ^ (uint)'|') * 16777619);
            foreach (char character in entry.prefab.name)
                hash = unchecked((hash ^ character) * 16777619);
            return hash == 0 ? 1u : hash;
        }

        public static GameObject Create(Transform socket, uint key, out int pose)
        {
            pose = 0;
            if (key == 0 || WeaponManager.instance == null || WeaponManager.instance.allWeapons == null)
                return null;

            foreach (WeaponManager.WeaponEntry entry in WeaponManager.instance.allWeapons)
            {
                if (Key(entry) != key)
                    continue;
                Weapon weapon = entry.prefab.GetComponent<Weapon>();
                if (weapon == null)
                    return null;
                if (weapon.configuration != null)
                    pose = weapon.configuration.pose;
                if (socket == null)
                    return null;

                var root = new GameObject(entry.name + " (remote visual)");
                root.transform.SetParent(socket, false);
                Transform source = weapon.thirdPersonTransform;
                if (source != null)
                {
                    root.transform.localPosition = weapon.thirdPersonOffset;
                    root.transform.localEulerAngles = weapon.thirdPersonRotation;
                    root.transform.localScale = Vector3.one * weapon.thirdPersonScale;
                }
                else
                    source = weapon.transform;

                CopyMeshes(source, root.transform, weapon.cullInThirdPerson);
                return root;
            }
            return null;
        }

        public static AudioClip FindShotClip(uint key)
        {
            if (key == 0 || WeaponManager.instance == null || WeaponManager.instance.allWeapons == null)
                return null;
            foreach (WeaponManager.WeaponEntry entry in WeaponManager.instance.allWeapons)
            {
                if (Key(entry) != key)
                    continue;
                Weapon weapon = entry.prefab.GetComponent<Weapon>();
                AudioClip clip = weapon != null ? weapon.GetComponent<AudioSource>()?.clip : null;
                if (clip != null)
                    return clip;
                AudioClip[] alternatives = weapon?.playerFireSound?.clips;
                return alternatives != null && alternatives.Length > 0 ? alternatives[0] : null;
            }
            return null;
        }

        private static void CopyMeshes(Transform source, Transform destination, GameObject[] hidden)
        {
            var renderer = source.GetComponent<MeshRenderer>();
            var filter = source.GetComponent<MeshFilter>();
            if (renderer != null && renderer.enabled && filter != null && filter.sharedMesh != null)
            {
                destination.gameObject.AddComponent<MeshFilter>().sharedMesh = filter.sharedMesh;
                destination.gameObject.AddComponent<MeshRenderer>().sharedMaterials = renderer.sharedMaterials;
            }

            foreach (Transform child in source)
            {
                if (!child.gameObject.activeSelf || (hidden != null && Array.IndexOf(hidden, child.gameObject) >= 0))
                    continue;
                var copy = new GameObject(child.name).transform;
                copy.SetParent(destination, false);
                copy.localPosition = child.localPosition;
                copy.localRotation = child.localRotation;
                copy.localScale = child.localScale;
                CopyMeshes(child, copy, hidden);
            }
        }
    }
}
