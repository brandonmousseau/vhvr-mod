using RootMotion.FinalIK;
using System.Collections.Generic;
using System.Reflection.Emit;
using System.Reflection;
using System.IO;
using System;
using HarmonyLib;
using UnityEngine;
using ValheimVRMod.Scripts;
using ValheimVRMod.Utilities;
using ValheimVRMod.VRCore;

using static ValheimVRMod.Utilities.LogUtils;

namespace ValheimVRMod.Patches
{

    // STEAM ONLY
    // Ensure there are no problems parsing the environment variable. One user had some issue
    // where the environment variable had an invalid format, causing the steam app id to not load
    // properly. Normally without the mod installed, the game uses steam_appid.txt, but SteamVR
    // is setting the environment variable. This patch just does some additional error checking
    // instead and falls back to the steam_appid.txt file if there is a problem with the
    // environment variable.
    class SteamManager_LoadAppId_Patch
    {
        public static bool Prefix(ref uint __result)
        {
            string environmentVariable = Environment.GetEnvironmentVariable("SteamAppId");
            if (environmentVariable != null)
            {
                ZLog.Log(string.Concat("Using environment steamid ", environmentVariable));
                try
                {
                    __result = uint.Parse(environmentVariable);
                    return false;
                } catch
                {
                    LogError("Error parsing 'SteamAppId' environment variable. Using steam_appid.txt instead.");
                }
            }
            try
            {
                string str = File.ReadAllText("steam_appid.txt");
                ZLog.Log("Using steam_appid.txt");
                __result = uint.Parse(str);
            }
            catch
            {
                ZLog.LogWarning("Failed to find APPID");
                __result = (uint)0;
            }
            return false;
        }
    }





    // Disables camera culling for all materials currently loaded (trees, grass, etc.)
    [HarmonyPatch(typeof(Game), "Awake")]
    class Game_Awake_Patches
    {
        private static void Postfix()
        {
            if(!VHVRConfig.NonVrPlayer())
            {
                foreach(Material material in Resources.FindObjectsOfTypeAll<Material>())
                    material.SetInt("_CamCull", 0);
            }
        }
    }

    // This method updates FOV on a few cameras, but this
    // just throws an error while in VR and spams the logfile
    [HarmonyPatch(typeof(GameCamera), "UpdateCamera")]
    class GameCamera_UpdateCamera_Patch
    {

        private static MethodInfo fovMethod =
            AccessTools.Method(typeof(Camera), "set_fieldOfView");

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var original = new List<CodeInstruction>(instructions);
            if (VHVRConfig.NonVrPlayer())
            {
                return original;
            }
            for (int i = 0; i < original.Count; i++)
            {
                if (i + 4 < original.Count)
                {
                    // check if 4 instructions ahead is set_fieldOfView
                    var instruction = original[i + 4];
                    if (instruction.Calls(fovMethod))
                    {
                        // Replace these five instructions with NOPs
                        original[i].opcode = OpCodes.Nop;
                        original[i + 1].opcode = OpCodes.Nop;
                        original[i + 2].opcode = OpCodes.Nop;
                        original[i + 3].opcode = OpCodes.Nop;
                        original[i + 4].opcode = OpCodes.Nop;
                    }
                }
            }
            return original;
        }
    }

    // Removes calls to set the targetFrameRate of the game
    [HarmonyPatch(typeof(Game), nameof(Game.Update))]
    [HarmonyPatch(typeof(FejdStartup), nameof(FejdStartup.Update))]
    class Application_FrameRate_Patch
    {
        private static void Nop(int ignore) { }
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            if (VHVRConfig.NonVrPlayer()) return instructions;

            var original = new List<CodeInstruction>(instructions);
            for (int i = 0; i < original.Count; i++)
            {
                if (original[i].Calls(AccessTools.Method(typeof(Application), "set_targetFrameRate", new[] { typeof(Int32) })))
                {
                    var changed = CodeInstruction.Call(typeof(Application_FrameRate_Patch), nameof(Nop), new[] { typeof(Int32) });
                    changed.labels = original[i].labels;
                    original[i] = changed;
                }
            }
            return original;
        }
    }

    // Prevents the character from spinning while paused
    [HarmonyPatch(typeof(Game), nameof(Game.UpdatePause))]
    class Prevent_Pause_Character_Spin_Patch
    {

        private static MethodInfo rotateMethod = AccessTools.Method(typeof(Transform), nameof(Transform.Rotate), new Type[] { typeof(Vector3), typeof(float) });
        private static MethodInfo setLookDirMethod = AccessTools.Method(typeof(Character), nameof(Player.SetLookDir));

        private static void FakeRotate(Transform t, Vector3 axis, float angle) {}

        private static void FakeSetLookDir(Character c, Vector3 v, float f) {}

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var original = new List<CodeInstruction>(instructions);
            if (VHVRConfig.NonVrPlayer())
            {
                return original;
            }
            var patched = new List<CodeInstruction>();
            for (int i = 0; i < original.Count; i++)
            {
                var instruction = original[i];
                if (i == 0)
                {
                    patched.Add(instruction);
                    continue;
                }
                if (instruction.Calls(rotateMethod) && original[i - 1].opcode == OpCodes.Mul)
                {
                    patched.Add(CodeInstruction.Call(typeof(Prevent_Pause_Character_Spin_Patch), nameof(Prevent_Pause_Character_Spin_Patch.FakeRotate)));
                }
                else if (instruction.Calls(setLookDirMethod))
                {
                    patched.Add(CodeInstruction.Call(typeof(Prevent_Pause_Character_Spin_Patch), nameof(Prevent_Pause_Character_Spin_Patch.FakeSetLookDir)));
                }
                else
                {
                    patched.Add(instruction);
                }
            }
            return patched;
        }
    }

    [HarmonyPatch(typeof(DistantFogEmitter), "PlaceOne")]
    class PatchFogEmitter
    {
        public static bool Prefix(DistantFogEmitter __instance)
        {
            if (VHVRConfig.NonVrPlayer() || !__instance)
            {
                return true;
            }

            Vector3 a;
            if (__instance.GetRandomPoint(__instance.transform.position, out a))
            {
                ParticleSystem.EmitParams emitParams = default(ParticleSystem.EmitParams);
                emitParams.position = a + Vector3.up * __instance.m_placeOffset;
                var num = UnityEngine.Random.Range(0, __instance.m_psystems.Length);
                __instance.m_psystems[num].Emit(emitParams, 1);
                var rend = __instance.m_psystems[num].GetComponent<ParticleSystemRenderer>();
                rend.allowRoll = false;
                rend.renderMode = ParticleSystemRenderMode.VerticalBillboard;
            }
            return false;
        }
    }

    [HarmonyPatch(typeof(ParticleMist),nameof(ParticleMist.Awake))]
    class Patch_ParticleMist
    {
        public static void Postfix(ParticleMist __instance)
        {
            if (VHVRConfig.NonVrPlayer() || !__instance)
            {
                return;
            }
            var rend = __instance.m_ps.GetComponent<ParticleSystemRenderer>();
            rend.allowRoll = false;
            rend.renderMode = ParticleSystemRenderMode.VerticalBillboard;
        }
    }


    // If the Overlay GUI is used and the Main Menu is brought up, when the game pauses, the GUI stops rendering
    // because the timeScale is set to 0. Not having a better workaround currently, I will force the game to not pause
    // and print a message to inform the user why that's happening.
    [HarmonyPatch(typeof(Game), nameof(Game.Pause))]
    class NoPauseWithOverlayGuiPatch
    {
        public static bool Prefix()
        {
            if (VHVRConfig.NonVrPlayer() || VHVRConfig.UseVrControls() || !VHVRConfig.GetUseOverlayGui())
            {
                return true;
            }
            LogUtils.LogInfo("Game Pause disabled - to enable Pausing set UseOverlayGui to false or UseVrControls to true. This is due to a conflict with pausing while the overlay is active.");
            Game.m_pause = false;
            return false;
        }
    }

    // Extends the vanilla "Level of detail" setting (QualitySettings.lodBias) per kind of object. LODGroups pick a
    // detail level, or cull the object, by how tall it is on screen. The wide VR field of view makes everything about
    // half as tall as on desktop, so objects lose detail and vanish at about half the distance, and even the highest
    // vanilla setting can be too short in VR. Dividing every transition height of an object's LODGroups by a factor
    // is the same as raising lodBias by that factor for that object only. A factor of 1 leaves objects vanilla:
    // lowering detail below vanilla is left to the vanilla setting.
    static class LodDistanceExtensor
    {
        private enum Category { None, Creature, Plant, Building }

        private class OriginalHeights
        {
            public float[] heights;
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LODGroup, OriginalHeights> originals =
            new System.Runtime.CompilerServices.ConditionalWeakTable<LODGroup, OriginalHeights>();

        private static Category GetCategory(ZNetView view)
        {
            Character character = view.GetComponent<Character>();
            if (character != null)
            {
                return character.IsPlayer() ? Category.None : Category.Creature;
            }
            // Before Piece: planted crops and saplings are pieces too.
            if (view.GetComponent<Plant>() != null || view.GetComponent<Pickable>() != null)
            {
                return Category.Plant;
            }
            if (view.GetComponent<Piece>() != null)
            {
                return Category.Building;
            }
            return Category.None;
        }

        private static float GetFactor(Category category)
        {
            switch (category)
            {
                case Category.Creature: return VHVRConfig.GetCreatureLODScaler();
                case Category.Plant: return VHVRConfig.GetPlantLODScaler();
                case Category.Building: return VHVRConfig.GetBuildingLODScaler();
                default: return 1f;
            }
        }

        public static void Apply(ZNetView view)
        {
            if (VHVRConfig.NonVrPlayer() || view == null)
            {
                return;
            }
            Category category = GetCategory(view);
            if (category == Category.None)
            {
                return;
            }
            float factor = GetFactor(category);
            foreach (LODGroup lodGroup in view.GetComponentsInChildren<LODGroup>(true))
            {
                Apply(lodGroup, factor);
            }
        }

        private static void Apply(LODGroup lodGroup, float factor)
        {
            OriginalHeights original;
            if (!originals.TryGetValue(lodGroup, out original))
            {
                if (factor <= 1.001f)
                {
                    // Never touched and nothing to change.
                    return;
                }
                LOD[] initial = lodGroup.GetLODs();
                original = new OriginalHeights { heights = new float[initial.Length] };
                for (int i = 0; i < initial.Length; i++)
                {
                    original.heights[i] = initial[i].screenRelativeTransitionHeight;
                }
                originals.Add(lodGroup, original);
            }

            // Read the LODs again: the game replaces renderers in them (Character.UpdateLodgroup, VisEquipment).
            LOD[] lods = lodGroup.GetLODs();
            if (lods.Length != original.heights.Length)
            {
                return;
            }
            for (int i = 0; i < lods.Length; i++)
            {
                lods[i].screenRelativeTransitionHeight = original.heights[i] / factor;
            }
            lodGroup.SetLODs(lods);
        }

        // Called when a slider changes, so it can be tuned while looking at the result.
        public static void ReapplyToLoadedObjects()
        {
            if (ZNetScene.instance == null)
            {
                return;
            }
            foreach (ZNetView view in ZNetScene.instance.m_instances.Values)
            {
                if (view != null)
                {
                    Apply(view);
                }
            }
        }
    }

    [HarmonyPatch(typeof(ZNetView), nameof(ZNetView.Awake))]
    class ZNetViewExtendLodPatch
    {
        public static void Postfix(ZNetView __instance)
        {
            LodDistanceExtensor.Apply(__instance);
        }
    }

    // These patches just remove a warning log that was very spammy under some circumstances
    // and resulted in poor performance. (Something to do with spiky fish...)
    [HarmonyPatch(typeof(Aoe), nameof(Aoe.OnCollisionEnter))]
    class AoeOnCollisionEnterPatch
    {
        public static bool Prefix(Aoe __instance, ref Collision collision)
        {
           
            if (!__instance.m_triggerEnterOnly)
            {
                return false;
            }
            if (!__instance.m_useTriggers)
            {
                return false;
            }
            if (__instance.m_nview != null && (!__instance.m_nview.IsValid() || !__instance.m_nview.IsOwner()))
            {
                return false;
            }
            __instance.OnHit(collision.collider, collision.collider.transform.position);
            return false;
        }
    }

    [HarmonyPatch(typeof(Aoe), nameof(Aoe.OnCollisionStay))]
    class AoeOnCollisionStayPatch
    {
        public static bool Prefix(Aoe __instance, ref Collision collision)
        {
            if (__instance.m_triggerEnterOnly)
            {
                return false;
            }
            if (!__instance.m_useTriggers)
            {
                return false;
            }
            if (__instance.m_nview != null && (!__instance.m_nview.IsValid() || !__instance.m_nview.IsOwner()))
            {
                return false;
            }
            __instance.OnHit(collision.collider, collision.collider.transform.position);
            return false;
        }
    }

    [HarmonyPatch(typeof(SE_Shield), nameof(SE_Shield.Setup))]
    class SEShieldSetupPatch
    {

        // Note: Staff of Protection uses SE_Shield
        public static void Postfix(SE_Shield __instance, Character character)
        {
            if (VHVRConfig.NonVrPlayer() ||
                !VHVRConfig.EnableMagicBarrierOverlay() ||
                character != Player.m_localPlayer ||
                character == null)
            {
                return;
            }

            var vrCam = VRPlayer.vrCam;
            if (vrCam == null)
            {
                return;
            }

            vrCam.gameObject.GetOrAddComponent<MagicBarrierVisualEffect>().Show(__instance, character);
        }
    }

    // Note: Northern Vengeance uses SE_React
    [HarmonyPatch(typeof(StatusEffect), nameof(StatusEffect.Setup))]
    class SEReactSetupPatch
    {

        public static void Postfix(StatusEffect __instance, Character character)
        {
            if (!(__instance is SE_React)) {
                return;
            }
            if (VHVRConfig.NonVrPlayer() ||
                !VHVRConfig.EnableMagicBarrierOverlay() ||
                character != Player.m_localPlayer ||
                character == null)
            {
                return;
            }

            var vrCam = VRPlayer.vrCam;
            if (vrCam == null)
            {
                return;
            }

            vrCam.gameObject.GetOrAddComponent<MagicBarrierVisualEffect>().Show(__instance, character);
        }
    }

    [HarmonyPatch(typeof(Player), nameof(Player.OnDeath))]
    class PlayerOnDeathPatch
    {
        public static void Prefix(Player __instance)
        {
            if (__instance != Player.m_localPlayer)
            {
                VRPlayerSync sync = __instance.GetComponent<VRPlayerSync>();
                if (sync != null)
                {
                    sync.DestroyVrik();
                }
                return;
            }

            VRPlayer.DestroyVrik();
            StaticObjects.destroyQuickMenus();

            var followCamera = CameraUtils.getCamera(CameraUtils.FOLLOW_CAMERA);
            if (followCamera != null)
            {
                // Disable the follow camera temporarily since it might interfere with the projection matrix of the main camera upon character death.
                // VRPlayer.enableThirdPersonCamera() only builds a new one once the VR camera is attached to the respawned player.
                followCamera.enabled = false;
                // Destroy the whole object and not just the camera component, otherwise its updater and
                // camera dot are left behind while VRPlayer builds a new follow camera object.
                GameObject.Destroy(followCamera.gameObject);
            }
        }
    }
}
