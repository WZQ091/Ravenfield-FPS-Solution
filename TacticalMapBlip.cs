using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace Ravenfield.BotDiagnostics
{
    internal sealed class TacticalMapBlip
    {
        private static readonly HashSet<TacticalMapBlip> visibleBlips = new HashSet<TacticalMapBlip>();
        private static Action<MinimapUi> pushMatrix;
        private static Action<MinimapUi> popMatrix;
        private static Action<MinimapUi, int> setTeamColor;
        private static Action<MinimapUi, Vector2, float, float> blit;
        private static AccessTools.FieldRef<MinimapUi, RenderTexture> backBuffer;
        private static Matrix4x4 viewportMatrix;
        private static int textureProperty;
        private static float infantryScale;
        private static float vehicleScale;

        private Vector3 position;
        private float yaw;
        private int team;
        private Texture texture;
        private float scale;

        public static void Install(Harmony harmony)
        {
            var type = typeof(MinimapUi);
            pushMatrix = Bind<Action<MinimapUi>>("PushGLMatrix");
            popMatrix = Bind<Action<MinimapUi>>("PopGLMatrix");
            setTeamColor = Bind<Action<MinimapUi, int>>("SetBlitTeamColor");
            blit = Bind<Action<MinimapUi, Vector2, float, float>>("Blit");
            backBuffer = AccessTools.FieldRefAccess<MinimapUi, RenderTexture>("actorBlipsRTBack");
            viewportMatrix = (Matrix4x4)AccessTools.Field(type, "VIEWPORT_MATRIX").GetValue(null);
            textureProperty = (int)AccessTools.Field(type, "BLIT_TEXTURE_PROPERTY").GetValue(null);
            infantryScale = (float)AccessTools.Field(type, "DEFAULT_BLIP_SCALE").GetRawConstantValue();
            vehicleScale = (float)AccessTools.Field(type, "DEFAULT_VEHICLE_BLIP_SCALE").GetRawConstantValue();
            harmony.Patch(AccessTools.Method(type, "UpdateFrontActorRT"),
                prefix: new HarmonyMethod(typeof(TacticalMapBlip), nameof(DrawRemoteBlips)));
        }

        private static T Bind<T>(string method) where T : Delegate
        {
            return (T)Delegate.CreateDelegate(typeof(T), AccessTools.Method(typeof(MinimapUi), method));
        }

        public void Update(Vector3 position, float yaw, int team, Texture texture, bool visible, float? vehicleBlipScale = null)
        {
            if (!visible || texture == null)
            {
                Clear();
                return;
            }

            this.position = position;
            this.yaw = yaw;
            this.team = team;
            this.texture = texture;
            scale = vehicleBlipScale.HasValue ? vehicleScale * vehicleBlipScale.Value : infantryScale;
            visibleBlips.Add(this);
        }

        public void Clear()
        {
            visibleBlips.Remove(this);
            texture = null;
        }

        private static void DrawRemoteBlips(MinimapUi __instance)
        {
            if (visibleBlips.Count == 0 || MinimapCamera.instance == null)
                return;

            Camera camera = MinimapCamera.instance.camera;
            RenderTexture target = backBuffer(__instance);
            Material material = __instance.blitMaterial;
            if (camera == null || target == null || material == null)
                return;

            Matrix4x4 projection = viewportMatrix * camera.projectionMatrix * camera.worldToCameraMatrix;
            float mapYaw = camera.transform.eulerAngles.y;
            RenderTexture previous = RenderTexture.active;
            RenderTexture.active = target;
            pushMatrix(__instance);
            try
            {
                foreach (TacticalMapBlip icon in visibleBlips)
                {
                    if (icon.texture == null)
                        continue;
                    material.SetTexture(textureProperty, icon.texture);
                    setTeamColor(__instance, icon.team);
                    if (material.SetPass(0))
                        blit(__instance, projection.MultiplyPoint(icon.position), mapYaw - icon.yaw,
                            icon.scale * __instance.actorBlipScale);
                }
            }
            finally
            {
                popMatrix(__instance);
                RenderTexture.active = previous;
            }
        }
    }
}
