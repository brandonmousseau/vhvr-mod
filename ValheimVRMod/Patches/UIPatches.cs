using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Reflection.Emit;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using UnityEngine.UI;
using Valheim.SettingsGui;
using ValheimVRMod.VRCore;
using ValheimVRMod.VRCore.UI;
using ValheimVRMod.Scripts;
using ValheimVRMod.Utilities;

using static ValheimVRMod.Utilities.LogUtils;

namespace ValheimVRMod.Patches
{

    // Need this patch to ensure dynamically created pins are positioned
    // correctly in world space coordinates so they are rendered on the VRHUD
    // canvases.
    [HarmonyPatch(typeof(Minimap), nameof(Minimap.UpdatePins))]
    class Minimap_UpdatePins_SetParentPatch
    {

        private static MethodInfo setParentMethod = AccessTools.Method(typeof(Transform), "SetParent", new Type[] { typeof(Transform) });

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            if (VHVRConfig.NonVrPlayer())
            {
                return instructions;
            }
            var original = new List<CodeInstruction>(instructions);
            var patched = new List<CodeInstruction>();
            for (int i = 0; i < original.Count; i++)
            {
                var instruction = original[i];
                if (instruction.Calls(setParentMethod))
                {
                    // Push "false" onto evaluation stack
                    patched.Add(new CodeInstruction(OpCodes.Ldc_I4_0));
                    // Call SetParent method that uses the bool input
                    patched.Add(CodeInstruction.Call(typeof(Transform), "SetParent", new Type[] { typeof(Transform), typeof(bool) }));
                } else
                {
                    patched.Add(instruction);
                }
            }
            return patched;
        }
    }

    /**
     * This is required because for the VRHud we move the Minimap's Canvas
     * from the default position/rotation, so setting the absolute rotation
     * of the player icon doesn't work anymore. This changes it to use
     * the local rotation instead so it'll work regardless of canvas
     * position.
     */
    [HarmonyPatch(typeof(Minimap), nameof(Minimap.UpdatePlayerMarker))]
    public class MinimapPlayerMarkerPatch
    {
        static void Postfix(Minimap __instance, Player player, Quaternion playerRot)
        {
            if (VHVRConfig.NonVrPlayer())
            {
                return;
            }
            float angle = VHVRConfig.UseVrControls() && VRPlayer.vrCam != null ? VRPlayer.vrCam.transform.rotation.eulerAngles.y : playerRot.eulerAngles.y;
            Quaternion markerRotation = Quaternion.Euler(0f, 0f, -angle);
            __instance.m_smallMarker.localRotation = markerRotation;
            // The vanilla code copies the world rotation of the small marker onto the large one,
            // but the small marker lives on the VR HUD canvas, which can have any orientation,
            // so the large marker needs its local rotation set here too.
            if (__instance.m_mode == Minimap.MapMode.Large)
            {
                __instance.m_largeMarker.localRotation = markerRotation;
            }
            Ship controlledShip = player.GetControlledShip();
            if (controlledShip)
            {
                Quaternion shipMarkerRotation = Quaternion.Euler(0f, 0f, -controlledShip.transform.rotation.eulerAngles.y);
                __instance.m_smallShipMarker.localRotation = shipMarkerRotation;
                if (__instance.m_mode == Minimap.MapMode.Large)
                {
                    __instance.m_largeShipMarker.localRotation = shipMarkerRotation;
                }
            }
        }
    }

    /**
     * This is required because for the VRHud we move the Minimap's Canvas
     * from the default position/rotation, so setting the absolute rotation
     * of the wind marker doesn't work anymore. This changes it to use
     * the local rotation instead so it'll work regardless of canvas
     * position.
     */
    [HarmonyPatch(typeof(Minimap), nameof(Minimap.UpdateWindMarker))]
    class MinimapWindMarkerPatch
    {
        public static bool Prefix(Minimap __instance)
        {
            if (VHVRConfig.NonVrPlayer())
            {
                return true;
            }

            Quaternion quaternion = Quaternion.LookRotation(EnvMan.instance.GetWindDir());
            __instance.m_windMarker.localRotation = Quaternion.Euler(0f, 0f, -quaternion.eulerAngles.y);
            return false;
        }
    }


    /**
    * The purpose of this patch is to update the base
    * "mousePosition" getter, which is what all the rest of
    * the UnityEngine uses to determine current mouse
    * position, with the simulated mouse position.
    */
    [HarmonyPatch(typeof(Input), "get_mousePosition")]
    class Input_get_mousePosition_Patch
    {
        public static void Postfix(ref Vector3 __result)
        {
            if (VHVRConfig.NonVrPlayer()) {
                return;
            }
            __result = SoftwareCursor.simulatedMousePosition;
        }
    }

    // Same as above for ZInput.pointerPosition, which reads the Input System mouse position instead of
    // Input.mousePosition. The minimap uses it for where to add and remove pins, and the hardware cursor it
    // would otherwise return is locked to the screen center.
    [HarmonyPatch(typeof(ZInput), nameof(ZInput.Internal_GetPointerPosition))]
    class ZInput_Internal_GetPointerPosition_Patch
    {
        public static void Postfix(ref Vector3 __result)
        {
            if (VHVRConfig.NonVrPlayer() || ZInput.IsTouchActive())
            {
                return;
            }
            __result = SoftwareCursor.simulatedMousePosition;
        }
    }

    // Raven.Talk() is the dialog the player gets by interacting with Hugin or Munin, their remarks that come
    // on their own go through Raven.Say() directly instead.
    [HarmonyPatch(typeof(Raven), "Talk")]
    class Raven_Talk_Patch
    {
        public static bool isTalking { get; private set; }

        public static void Prefix()
        {
            isTalking = true;
        }

        public static void Finalizer()
        {
            isTalking = false;
        }
    }

    // The dialog of Hugin and Munin is shown on the VRGUI panel where the long tutorial text is comfortable
    // to read. Everything else an NPC says, which the player did not ask for, is shown as a bubble above its
    // head instead, which is closer to how it looks outside VR and does not cover the panel while the player
    // is doing something else.
    [HarmonyPatch(typeof(Chat), nameof(Chat.SetNpcText))]
    class Chat_SetNpcText_Patch
    {
        public static void Postfix(GameObject talker, List<Chat.NpcText> ___m_npcTexts)
        {
            if (VHVRConfig.NonVrPlayer() || Raven_Talk_Patch.isTalking)
            {
                return;
            }

            // Chat appends the text it has just created, if any, to the end of the list.
            Chat.NpcText npcText = ___m_npcTexts.LastOrDefault();
            if (npcText != null && npcText.m_go == talker)
            {
                NpcTextBubble.Create(npcText);
            }
        }
    }

    // This patch replaces the method used to determine where on the UI to print
    // the NPC text (e.g. Munin/Hugin and trader dialog). Rather than use the transpiler I'm just replacing
    // the whole method. Vanilla places the text at the talker's position projected onto the screen by the
    // main camera. In VR that is the head camera while the text is drawn on the VRGUI panel, so the text
    // would slide across the panel whenever the head turns. Instead the text is pinned to a fixed spot on
    // the panel for the duration it should remain there. Texts shown as a bubble above the talker instead
    // are positioned by NpcTextBubble and left alone here.
    [HarmonyPatch(typeof(Chat), "UpdateNpcTexts")]
    class Chat_UpdateNpcTexts_Patch
    {
        // Height of the NPC text on the GUI canvas as a fraction of the canvas height from the bottom.
        private const float NPC_TEXT_HEIGHT_FRACTION = 0.3f;

        public static bool Prefix(Chat __instance, List<Chat.NpcText> ___m_npcTexts, float dt)
        {
            if (VHVRConfig.NonVrPlayer()) {
                return true;
            }
            
            Chat.NpcText npcText = null;
            Camera mainCamera = Utils.GetMainCamera();
            foreach (Chat.NpcText mNpcText in ___m_npcTexts)
            {
                if (mNpcText.m_go)
                {
                    if (mNpcText.m_timeout)
                    {
                        mNpcText.m_ttl -= dt;
                        if (mNpcText.m_ttl <= 0f)
                        {
                            mNpcText.SetVisible(false);
                            if (mNpcText.IsVisible())
                            {
                                continue;
                            }
                            npcText = mNpcText;
                            continue;
                        }
                    }
                    Vector3 mGo = mNpcText.m_go.transform.position + mNpcText.m_offset;
                    mNpcText.SetVisible(true);
                    if (!NpcTextBubble.IsAttachedTo(mNpcText))
                    {
                        // Position relative to the canvas the text is on so that it does not depend on how VRGUI
                        // sizes and places that canvas.
                        Canvas canvas = mNpcText.m_gui.GetComponentInParent<Canvas>();
                        if (canvas != null)
                        {
                            RectTransform canvasTransform = canvas.rootCanvas.GetComponent<RectTransform>();
                            Rect canvasRect = canvasTransform.rect;
                            mNpcText.m_gui.transform.position = canvasTransform.TransformPoint(
                                new Vector3(canvasRect.center.x, canvasRect.yMin + canvasRect.height * NPC_TEXT_HEIGHT_FRACTION, 0f));
                        }
                    }
                    if (Vector3.Distance(mainCamera.transform.position, mGo) <= mNpcText.m_cullDistance)
                    {
                        continue;
                    }
                    mNpcText.SetVisible(false);
                    if (npcText != null || mNpcText.IsVisible())
                    {
                        continue;
                    }
                    npcText = mNpcText;
                }
                else
                {
                    mNpcText.m_gui.SetActive(false);
                    if (npcText != null)
                    {
                        continue;
                    }
                    npcText = mNpcText;
                }
            }
            if (npcText != null)
            {
                Chat_ClearNpcText_ReversePatch.ReversePatchClearNpcText(__instance, npcText);
            }
            if (Hud.instance.m_userHidden && ___m_npcTexts.Count > 0)
            {
                __instance.HideAllNpcTexts();
            }
            return false;
        }
    }

    // Need to call this private method from above patch
    [HarmonyPatch]
    class Chat_ClearNpcText_ReversePatch
    {
        [HarmonyReversePatch]
        [HarmonyPatch(typeof(Chat), "ClearNpcText", new Type[] { typeof(Chat.NpcText) })]
        public static void ReversePatchClearNpcText(object instance, Chat.NpcText npcText)
        {
            if (VHVRConfig.NonVrPlayer()) {
                return;
            }
            
            throw new NotImplementedException("Stub for reverse patch.");
        }
    }

    // Without these patches, where an object is placed is controlled by the
    // direction of the player camera. In VR, this meant the player has to
    // physically look at the exact spot they want to place an object. It ended
    // up being very uncomfortable & hard to do for building. With this patch,
    // the vectors being used for the Raycast are swapped out with my own that allows
    // for controlling the position of the placed objects using controls more suited
    // for comfort in VR.
    // This set of patches also updates the vectors that are used to determine what
    // the current object that is being hovered over is. Since originally it is
    // using the MainCamera, the patch updates it to use the VR Camera so the thing
    // object being selected is the center of the players view.
    class Player_RaycastVector_Patches
    {

        static Vector3 getStartingPositionPlaceMode()
        {
            return PlaceModeRayVectorProvider.startingPosition;
        }

        static Vector3 getRayDirectionPlaceMode()
        {
            return PlaceModeRayVectorProvider.rayDirection;
        }

        static Vector3 getStartingPositionCameraFacing()
        {
            Camera vrCam = CameraUtils.getCamera(CameraUtils.VR_CAMERA);
            if (vrCam == null)
            {
                return Vector3.zero;
            }
            return vrCam.transform.position;
        }

        static Vector3 getRayDirectionCameraFacing()
        {
            if (MouseAim.IsActive)
            {
                return MouseAim.Forward;
            }
            Camera vrCam = CameraUtils.getCamera(CameraUtils.VR_CAMERA);
            if (vrCam == null)
            {
                return Vector3.zero;
            }
            return vrCam.transform.forward;
        }

        [HarmonyPatch(typeof(Player), "PieceRayTest")]
        class Player_PieceRaytest_Patch
        {
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
            {
                if (VHVRConfig.NonVrPlayer()) {
                    return instructions;
                }
                return GetRaycastPatchedInstructions(instructions, 4, nameof(getStartingPositionPlaceMode), nameof(getRayDirectionPlaceMode), original);
            }
        }

        [HarmonyPatch(typeof(Player), "RemovePiece")]
        class Player_RemovePiece_Patch
        {
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
            {
                if (VHVRConfig.NonVrPlayer()) {
                    return instructions;
                }
                return GetRaycastPatchedInstructions(instructions, 5, nameof(getStartingPositionPlaceMode), nameof(getRayDirectionPlaceMode), original);
            }
        }

        [HarmonyPatch(typeof(Player), "UpdateWearNTearHover")]
        class Player_UpdateWearNTearHover_Patch
        {
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
            {
                if (VHVRConfig.NonVrPlayer()) {
                    return instructions;
                }
                return GetRaycastPatchedInstructions(instructions, 5, nameof(getStartingPositionPlaceMode), nameof(getRayDirectionPlaceMode), original);
            }
        }

        static IEnumerable<CodeInstruction> GetRaycastPatchedInstructions(IEnumerable<CodeInstruction> instructions, int popOffset, string startingPosition, string rayDirection, MethodBase original = null)
        {
            return Rayscast_VectorReplace_Transpiler.GetRaycastPatchedInstructions(instructions, typeof(Player_RaycastVector_Patches),
                startingPosition, rayDirection, popOffset, original);
        }

        static IEnumerable<CodeInstruction> GetRaycastAllPatchedInstructions(IEnumerable<CodeInstruction> instructions, int popOffset, string startingPosition, string rayDirection)
        {
            return Rayscast_VectorReplace_Transpiler.GetRaycastAllPatchedInstructions(instructions, typeof(Player_RaycastVector_Patches),
                startingPosition, rayDirection, popOffset);
        }
        class Rayscast_VectorReplace_Transpiler
        {

            private static MethodInfo raycastMethod = AccessTools.Method(typeof(Physics), "Raycast",
                new Type[] { typeof(Vector3), typeof(Vector3), typeof(RaycastHit).MakeByRefType(), typeof(float), typeof(int) });

            private static MethodInfo raycastAllMethod = AccessTools.Method(typeof(Physics), "RaycastAll",
                new Type[] { typeof(Vector3), typeof(Vector3), typeof(float), typeof(int) });


            public static IEnumerable<CodeInstruction> GetRaycastPatchedInstructions(IEnumerable<CodeInstruction> instructions,
                                                                                Type methodType,
                                                                                string startingPosition,
                                                                                string rayDirection,
                                                                                int popOffset,
                                                                                MethodBase original = null)
            {
                return GetPatchedInstructions(instructions, methodType, startingPosition, rayDirection, popOffset, raycastMethod, original);
            }

            public static IEnumerable<CodeInstruction> GetRaycastAllPatchedInstructions(IEnumerable<CodeInstruction> instructions,
                                                                        Type methodType,
                                                                        string startingPosition,
                                                                        string rayDirection,
                                                                        int popOffset)
            {
                return GetPatchedInstructions(instructions, methodType, startingPosition, rayDirection, popOffset, raycastAllMethod);
            }

            private static IEnumerable<CodeInstruction> GetPatchedInstructions(IEnumerable<CodeInstruction> instructions,
                                                                                Type methodType,
                                                                                string startingPosition,
                                                                                string rayDirection,
                                                                                int popOffset,
                                                                                MethodInfo raycastMethod,
                                                                                MethodBase patchedMethod = null)
            {
                if (raycastMethod == null)
                {
                    LogError("Raycast MethodInfo is null");
                    return instructions;
                }
                var original = new List<CodeInstruction>(instructions);
                var patched = new List<CodeInstruction>();
                int startPopIndex = 0;
                bool foundIndex = false;
                for (int i = 0; i < original.Count; i++)
                {
                    var instruction = original[i];
                    if (instruction.opcode == OpCodes.Call && instruction.Calls(raycastMethod))
                    {
                        // We will pop off the first two elements from evaluation stack
                        // starting at this index and then add the values
                        // from PlaceModeRayVectorProvider
                        startPopIndex = i - popOffset;
                        foundIndex = true;
                        break;
                    }
                }
                if (!foundIndex)
                {
                    // Seen when another mod's transpiler on the same method ran first and replaced the call (Ravengates
                    // swaps it in RemovePiece and UpdateWearNTearHover for a ray that reaches through its gates): the
                    // method then keeps aiming with the head instead of the hand.
                    LogError("Could not find Raycast Method call" +
                        (patchedMethod == null ? "" : " in " + patchedMethod.DeclaringType?.Name + "." + patchedMethod.Name) +
                        "; another patch may have replaced it, so this ray stays on the head instead of the VR hand.");
                    return instructions;
                }
                for (int i = 0; i < original.Count; i++)
                {
                    patched.Add(original[i]);
                    if (i == startPopIndex)
                    {
                        patched.Add(new CodeInstruction(OpCodes.Pop)); // Pop GameCamera.instance.transform.forward
                        patched.Add(new CodeInstruction(OpCodes.Pop)); // Pop GameCamera.instance.transform.position
                        // Now call methods from PlaceModeRayVectorProvider to get new values onto
                        // the evaluation stack.
                        patched.Add(CodeInstruction.Call(methodType, startingPosition));
                        patched.Add(CodeInstruction.Call(methodType, rayDirection));
                    }
                }
                return patched;
            }
        }
    }

    // This set of patches is used to inject some method calls into the
    // existing EnemyHud code so that the mirror EnemyHud data being used
    // to generate worlspace UI is updated properly
    class EnemyHud_Patches
    {

        // This patch is used to add a duplicate of whatever
        // HUD is added to the base class to the EnemyHudManager
        // mirror class.
        [HarmonyPatch(typeof(EnemyHud), nameof(EnemyHud.ShowHud))]
        class EnemyHud_ShowHud_Patch
        {
            public static void Prefix(Character c, bool isMount, GameObject ___m_baseHudPlayer, GameObject ___m_baseHud, GameObject ___m_baseHudMount, GameObject ___m_baseHudBoss)
            {
                if (VHVRConfig.NonVrPlayer()) {
                    return;
                }
                EnemyHudManager.instance.AddEnemyHud(c, isMount, ___m_baseHudPlayer, ___m_baseHud, ___m_baseHudMount, ___m_baseHudBoss);
            }
        }

        [HarmonyPatch(typeof(EnemyHud), "RemoveCharacterHud")]
        class EnemyHud_RemoveCharacterHud_Patch
        {
            public static void Prefix(Character character)
            {
                if (VHVRConfig.NonVrPlayer())
                {
                    return;
                }
                EnemyHudManager.instance.RemoveEnemyHud(character);
            }
        }

        // The UpdateHuds method is responsible for updating values
        // of any active Enemy huds (ie, health, level, alert status etc) as
        // well as removing any huds that should no longer active. Rather
        // than duplicate this logic for our mirror hud, we'll insert some
        // method calls to our EnemyHudManager class to update the values
        // at the right points. This requires the use of a transpiler to insert
        // the method calls at the right place in the code.
        [HarmonyPatch(typeof(EnemyHud), nameof(EnemyHud.UpdateHuds))]
        class EnemyHud_UpdateHuds_Patch
        {
            private static FieldInfo guiField = AccessTools.Field(typeof(EnemyHud.HudData), nameof(EnemyHud.HudData.m_gui));
            private static MethodInfo getHealthPercentageMethod =
                AccessTools.Method(typeof(Character), nameof(Character.GetHealthPercentage));
            private static MethodInfo getLevelMethod =
                AccessTools.Method(typeof(Character), nameof(Character.GetLevel));
            private static MethodInfo isAlertedMethod =
                AccessTools.Method(typeof(BaseAI), nameof(BaseAI.IsAlerted));
            private static MethodInfo getMaxStaminaMethod =
                AccessTools.Method(typeof(Sadle), nameof(Sadle.GetMaxStamina));
            private static MethodInfo localizeMethod =
                AccessTools.Method(typeof(Localization), nameof(Localization.Localize), new[] { typeof(string) });
            private static MethodInfo setActiveMethod =
                AccessTools.Method(typeof(GameObject), nameof(GameObject.SetActive));
            private static MethodInfo enemyHudRemoveMethod =
                AccessTools.Method(AccessTools.Field(typeof(EnemyHud), nameof(EnemyHud.m_huds)).FieldType, "Remove", new Type[] { typeof(Character) });
            private static MethodInfo worldToScreenPointMethod =
                AccessTools.Method(typeof(Utils), nameof(Utils.WorldToScreenPointScaled), new Type[] { typeof(Camera), typeof(Vector3) });

            private static bool patchedSetActiveTrue = false;
            private static bool patchedSetActiveFalse = false;

            private static void LoadCharacterField(ref List<CodeInstruction> patched)
            {
                patched.Add(new CodeInstruction(OpCodes.Ldloc_S, 6));
                patched.Add(CodeInstruction.LoadField(typeof(EnemyHud.HudData), nameof(EnemyHud.HudData.m_character)));
            }

            private static void AssertCharacter(Character c, [CallerMemberName] string caller = "")
            {
                if (c is null) Debug.LogError($"ASSERT FAILED: Character c is null in {caller}");
            }

            // Some wrapper methods to use as the Transpiler's Call targets
            private static void RemoveHud(Character c)
            {
                AssertCharacter(c);
                EnemyHudManager.instance.RemoveEnemyHud(c);
            }

            private static float UpdateHealth(float health, Character c, Player p)
            {
                AssertCharacter(c);
                EnemyHudManager.instance.UpdateHealth(p, c, health);
                // Return health so that it gets put back onto the
                // evaluation stack right after we use it
                return health;
            }

            private static int UpdateLevel(int level, Character c)
            {
                AssertCharacter(c);
                EnemyHudManager.instance.UpdateLevel(c, level);
                // Return level so that it gets put back onto the
                // evaluation stack right after we use it
                return level;
            }

            private static bool UpdateAlertAndAware(bool alerted, bool haveTarget, Character c)
            {
                AssertCharacter(c);
                bool aware = !alerted & haveTarget;
                UpdateAlerted(c, alerted);
                UpdateAware(c, aware);
                // We will call this right before alerted should be stored
                // into a local variable, so return the variable to put it
                // back onto eval stack.
                return alerted;
            }

            private static float UpdateMount(float maxStamina, float stamina, Character c)
            {
                AssertCharacter(c);
                EnemyHudManager.instance.UpdateMount(c, maxStamina, stamina);
                // We will call this right before alerted should be stored
                // into a local variable, so return the variable to put it
                // back onto eval stack.
                return maxStamina;
            }

            private static string UpdateName(string name, Character c)
            {
                AssertCharacter(c);
                EnemyHudManager.instance.UpdateName(c, name);
                // We will call this right before alerted should be stored
                // into a local variable, so return the variable to put it
                // back onto eval stack.
                return name;
            }

            private static void UpdateAlerted(Character c, bool alerted)
            {
                AssertCharacter(c);
                EnemyHudManager.instance.UpdateAlerted(c, alerted);
            }

            private static void UpdateAware(Character c, bool aware)
            {
                AssertCharacter(c);
                EnemyHudManager.instance.UpdateAware(c, aware);
            }

            private static bool UpdateActive(bool active, Character c)
            {
                AssertCharacter(c);
                EnemyHudManager.instance.SetHudActive(c, active);
                return active;
            }

            private static Vector3 UpdateLocation(Vector3 worldToScreenPoint, Character c)
            {
                AssertCharacter(c);
                EnemyHudManager.instance.UpdateHudCoordinates(c);
                return worldToScreenPoint;
            }

            // Need to insert method calls to UpdateHudCoordinates, RemoveEnemyHud, UpdateHealth,
            // UpdateLevel, UpdateAlerted, and UpdateAware and SetActive.
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                if (VHVRConfig.NonVrPlayer()) {
                    return instructions;
                }
                
                patchedSetActiveTrue = false;
                patchedSetActiveFalse = false;
                var original = new List<CodeInstruction>(instructions);
                var patched = new List<CodeInstruction>();
                for (int i = 0; i < original.Count; i++) {
                    patched.Add(original[i]);
                    MaybeAddUpdateHealthInstructions(original, ref patched, i);
                    MaybeAddUpdateLevelInstructions(original, ref patched, i);
                    MaybeAddAIAlertnessUpdateInstructions(original, ref patched, i);
                    MaybeAddMountUpdateInstructions(original, ref patched, i);
                    MaybeAddNameplateUpdateInstructions(original, ref patched, i);
                    MaybeAddSetActiveInstructions(original, ref patched, i);
                    MaybeAddRemoveEnemyHudInstruction(original, ref patched, i);
                    MaybeAddUpdateHudLocationInstructions(original, ref patched, i);
                }
                return patched;
            }

            private static void MaybeAddUpdateHudLocationInstructions(List<CodeInstruction> original, ref List<CodeInstruction> patched, int i)
            {
                var instruction = original[i];
                if (instruction.Calls(worldToScreenPointMethod))
                {
                    // Reposition our mirror hud to the world space coordinates
                    LoadCharacterField(ref patched);
                    patched.Add(CodeInstruction.Call(typeof(EnemyHud_UpdateHuds_Patch), nameof(UpdateLocation)));
                }
            }

            private static void MaybeAddRemoveEnemyHudInstruction(List<CodeInstruction> original, ref List<CodeInstruction> patched, int i)
            {
                if (i - 1 < 0)
                {
                    return;
                }
                var instruction = original[i];
                var previousInstruction = original[i - 1];
                if (instruction.opcode == OpCodes.Pop && previousInstruction.Calls(enemyHudRemoveMethod))
                {
                    // Need to remove our mirror from the enemy hud dictionary
                    patched.Add(new CodeInstruction(OpCodes.Ldloc_3));
                    patched.Add(CodeInstruction.Call(typeof(EnemyHud_UpdateHuds_Patch), nameof(RemoveHud)));
                }
            }

            private static void MaybeAddUpdateHealthInstructions(List<CodeInstruction> original, ref List<CodeInstruction> patched, int i)
            {
                var instruction = original[i];
                if (instruction.Calls(getHealthPercentageMethod))
                {
                    // Health percentage method just called, so health percentage is on eval
                    // stack. Load the character field and then call UpdateHealth
                    LoadCharacterField(ref patched);
                    patched.Add(new CodeInstruction(OpCodes.Ldarg_1));
                    patched.Add(CodeInstruction.Call(typeof(EnemyHud_UpdateHuds_Patch), nameof(UpdateHealth)));
                }
            }

            private static void MaybeAddUpdateLevelInstructions(List<CodeInstruction> original, ref List<CodeInstruction> patched, int i)
            {
                var instruction = original[i];
                if (instruction.Calls(getLevelMethod))
                {
                    // GetLevel method just called, so character's level is on eval stack.
                    // Load the character field and call UpdateLevel
                    LoadCharacterField(ref patched);
                    patched.Add(CodeInstruction.Call(typeof(EnemyHud_UpdateHuds_Patch), nameof(UpdateLevel)));
                }
            }

            private static void MaybeAddAIAlertnessUpdateInstructions(List<CodeInstruction> original, ref List<CodeInstruction> patched, int i)
            {
                var instruction = original[i];
                if (instruction.Calls(isAlertedMethod))
                {
                    // IsAlerted was just called, so it is on the eval stack. "HaveTarget" was stored
                    // into V_9, so load it onto the eval stack + the Character reference and call UpdateAlertAndAware
                    patched.Add(new CodeInstruction(OpCodes.Ldloc_S, 9)); // ldloc.s V_9
                    LoadCharacterField(ref patched);
                    patched.Add(CodeInstruction.Call(typeof(EnemyHud_UpdateHuds_Patch), nameof(UpdateAlertAndAware)));
                }
            }

            private static void MaybeAddMountUpdateInstructions(List<CodeInstruction> original, ref List<CodeInstruction> patched, int i)
            {
                var instruction = original[i];
                if (instruction.Calls(getMaxStaminaMethod))
                {
                    // MaxStamina was just called, so it is on the eval stack. "GetStamina" was stored into V_12.
                    // Before storing the value of GetStamina we detour to UpdateMound
                    patched.Add(new CodeInstruction(OpCodes.Ldloc_S, 12)); // ldloc.s V_12
                    LoadCharacterField(ref patched);
                    patched.Add(CodeInstruction.Call(typeof(EnemyHud_UpdateHuds_Patch), nameof(UpdateMount)));
                }
            }

            private static void MaybeAddNameplateUpdateInstructions(List<CodeInstruction> original, ref List<CodeInstruction> patched, int i)
            {
                var instruction = original[i];
                if (instruction.Calls(localizeMethod))
                {
                    // Localize was just called, so it is on the eval stack.
                    // We detour to UpdateName and then leave the localization on the eval stack again
                    LoadCharacterField(ref patched);
                    patched.Add(CodeInstruction.Call(typeof(EnemyHud_UpdateHuds_Patch), nameof(UpdateName)));
                }
            }

            private static void MaybeAddSetActiveInstructions(List<CodeInstruction> original, ref List<CodeInstruction> patched, int i)
            {
                var instruction = original[i];
                // Find instruction with opcode ldc.i4.1, verify next instruction is "SetActive(bool)" and previous function
                // loaded the gui field. If these conditions met, call our own SetActive function with (true).
                // For the second time we find SetActive, we'll then set it to false to disable the original enemy huds
                // except for the boss hud.
                if (instruction.opcode.Equals(OpCodes.Ldc_I4_1) && !patchedSetActiveTrue)
                {
                    if ((i + 1) < original.Count && (i - 1) >= 0) {
                        var previousInstruction = original[i - 1];
                        var nextInstruction = original[i + 1];
                        if (previousInstruction.Is(OpCodes.Ldfld, guiField) && nextInstruction.Is(OpCodes.Callvirt, setActiveMethod))
                        {
                            if (!patchedSetActiveTrue)
                            {
                                // First time we encountered the SetActive(true) call, so mirror it to our EnemeyHudsManager
                                patchedSetActiveTrue = true;
                                LoadCharacterField(ref patched);
                                patched.Add(CodeInstruction.Call(typeof(EnemyHud_UpdateHuds_Patch), nameof(UpdateActive)));
                            } else
                            {
                                // Second time we encounter it, so lets now call SetActive(false) on the original EnemyHud
                                // to make sure it is never visible. The current instruction loaded "true" onto the evalutation
                                // stack, so lets pop that off, and load false in its place.
                                patched.Add(new CodeInstruction(OpCodes.Pop)); // Pop off "true"
                                patched.Add(new CodeInstruction(OpCodes.Ldc_I4_0)); // Put false onto eval stack
                            }
                        }
                    }
                }

                // Find instruction with opcode ldc.i4.0, verify next instruction is "SetActive(bool)" and previous function
                // loaded the gui field. If these conditions met, call our own SetActive function with (false).
                // We only do this once for the SetActive false case, so set a flag to indicate it is done.
                if (instruction.opcode.Equals(OpCodes.Ldc_I4_0) && !patchedSetActiveFalse)
                {
                    if ((i + 1) < original.Count && (i - 1) >= 0)
                    {
                        var previousInstruction = original[i - 1];
                        var nextInstruction = original[i + 1];
                        if (previousInstruction.Is(OpCodes.Ldfld, guiField) && nextInstruction.Is(OpCodes.Callvirt, setActiveMethod))
                        {
                            patchedSetActiveFalse = true;
                            LoadCharacterField(ref patched);
                            patched.Add(CodeInstruction.Call(typeof(EnemyHud_UpdateHuds_Patch), nameof(UpdateActive)));
                        }
                    }
                }
            }
        }
    }

    // In the base game, ship rudder control is positioned on the rudder using
    // a worldspace -> screen space conversion, which doesn't work in VR. Instead
    // let's just move the rudder control UI to just below the ship wind indicator.
    [HarmonyPatch(typeof(Hud), "UpdateShipHud")]
    class Hud_UpdateShipHud_Patch
    {

        public static void Postfix(Hud __instance)
        {
            if (VHVRConfig.NonVrPlayer()) {
                return;
            }
            
            __instance.m_shipControlsRoot.transform.position =
                new Vector3(__instance.m_shipWindIndicatorRoot.transform.position.x,
                __instance.m_shipWindIndicatorRoot.transform.position.y -
                __instance.m_shipWindIndicatorRoot.GetComponent<RectTransform>().rect.height * 1.25f);
        }

    }

    // Minimap player marker should face the direction the player body
    // is facing, which will always match the actual forward movement
    // direction, rather than the direction the player is looking.
    [HarmonyPatch(typeof(Minimap), "UpdatePlayerMarker")]
    class Minimap_UpdatePlayerMarker_RotationPatch
    {
        public static void Prefix(Player player, ref Quaternion playerRot)
        {
            if (VHVRConfig.NonVrPlayer()) {
                return;
            }
            
            if (player != Player.m_localPlayer)
            {
                return;
            }
            playerRot = player.transform.rotation;
        }
    }

    // remove stupid keyboard/mouse hints:
    // for some reason after Hearth&Home "Awake" isn't called on the cloned hud, so to be sure we destroy it in Update
    [HarmonyPatch(typeof(KeyHints), "Update")]
    class PatchKeyHints {

        public static void Prefix(ref KeyHints __instance) {
            if (VHVRConfig.NonVrPlayer()) {
                return;
            }
            GameObject.Destroy(__instance);
        }
    }

    [HarmonyPatch(typeof(FejdStartup), "SetupGui")]
    class PatchFejd {
        public static void Postfix(FejdStartup __instance) {
            // Also shown in flatscreen, e.g. so that settings can be read through desktop translation tools.
            ConfigSettings.instantiate(__instance.m_mainMenu.transform.Find("MenuList"), __instance.m_mainMenu.transform, __instance.m_settingsPrefab, enableTransformButtons: false, isInGame: false);
        }
    }
    
    [HarmonyPatch(typeof(Menu), "Start")]
    class PatchMenu {
        public static void Postfix(Menu __instance) {
            // Also shown in flatscreen, but without the transform buttons, which position HUD panels with the VR hands.
            ConfigSettings.instantiate(__instance.m_menuDialog, __instance.transform, __instance.m_settingsPrefab, enableTransformButtons: !VHVRConfig.NonVrPlayer(), isInGame: true);
        }
    }    
    
    [HarmonyPatch(typeof(KeyboardMouseSettings), "UpdateBindings")]
    class PatchEndBindKey {
        public static void Postfix(KeyboardMouseSettings __instance) {
            ConfigSettings.keyboardMouseSettings = __instance;
            if (VHVRConfig.NonVrPlayer()) {
                return;
            }
            ConfigSettings.updateBindings();
        }
    }

    [HarmonyPatch(typeof(KeyboardMouseSettings), nameof(KeyboardMouseSettings.Update))]
    class PatchKeyboardMouseSettingsUpdate
    {
        public static bool Prefix(KeyboardMouseSettings __instance)
        {
            return !ConfigSettings.isVHVRClone(__instance);
        }
    }

    [HarmonyPatch(typeof(KeyboardMouseSettings), nameof(KeyboardMouseSettings.OnDestroy))]
    class PatchKeyboardMouseSettingsDestroy
    {
        public static bool Prefix(KeyboardMouseSettings __instance)
        {
            return !ConfigSettings.isVHVRClone(__instance);
        }
    }

    // The VHVR settings dialog is a clone of the vanilla Settings object, so its Awake overwrites
    // the static Settings.m_instance singleton. createModSettings() then destroys the clone's tab
    // buttons and their key hints, which is what Settings.m_tabKeyHints points at. ZInput.ChangeLayout()
    // reaches OnInputLayoutChanged() through that hijacked singleton (the vanilla gamepad settings tab
    // triggers it on back), where SetActive() on the destroyed hints throws. The clone has no vanilla
    // tabs to update anyway, so skip it.
    [HarmonyPatch(typeof(Settings), "OnInputLayoutChanged")]
    class PatchSettingsOnInputLayoutChanged
    {
        public static bool Prefix(Settings __instance)
        {
            // Destroying the clone does not clear Settings.m_instance, so the singleton can still
            // hold a destroyed one. Unity reports that as null while the managed call still lands
            // here, and GetComponentInParent() below would throw on it, so check for it first.
            return __instance != null && !ConfigSettings.isVHVRClone(__instance);
        }
    }

    // The clone's Settings.Awake() fills Settings.SettingsTabs from the vanilla tabs and subscribes to
    // TabHandler.ActiveTabChanged. createModSettings() then replaces the tabs with its own, which are more than
    // the vanilla ones and are no ISettingsTab, so ActiveTabChanged() would open a hidden vanilla tab for the low
    // indices and index out of range for the high ones.
    [HarmonyPatch(typeof(Settings), "ActiveTabChanged")]
    class Settings_ActiveTabChanged_VhvrSettingsPatch
    {
        static bool Prefix(Settings __instance)
        {
            return !ConfigSettings.isVHVRClone(__instance);
        }
    }

    // The menu button is ignored while the VHVR settings dialog is open, as vanilla ignores it while its own settings
    // are open (Menu.m_settingsInstance), which the VHVR dialog is not. Otherwise the menu would hide and show again
    // with the dialog left on top of it. The dialog is closed with its OK and Back buttons, so that a stray press
    // cannot throw away the edits. The button still closes the Mods window, see VRGUI.Update().
    // Only the in-game menu: the main menu has no Menu.
    [HarmonyPatch(typeof(Menu), nameof(Menu.Update))]
    class Menu_Update_VhvrSettingsPatch
    {
        static bool Prefix()
        {
            return !ConfigSettings.IsOpen || !isMenuButtonDown();
        }

        // The buttons that Menu.Update() toggles the menu with.
        private static bool isMenuButtonDown()
        {
            return ZInput.GetKeyDown(KeyCode.Escape) || ZInput.GetButtonDown("JoyMenu") || ZInput.GetButtonDown("JoyButtonB");
        }
    }

    // The dialog inherits Settings.Update(), which backs out on Escape through Settings.OnBack(). That destroys the
    // dialog without setting ConfigSettings.doSave, which still holds the last close's choice, so it could save.
    [HarmonyPatch(typeof(Settings), nameof(Settings.OnBack))]
    class Settings_OnBack_VhvrSettingsPatch
    {
        static bool Prefix(Settings __instance)
        {
            if (__instance == null || !ConfigSettings.isVHVRClone(__instance))
            {
                return true;
            }
            ConfigSettings.Close(save: false);
            return false;
        }
    }

    [HarmonyPatch(typeof(HotkeyBar), nameof(HotkeyBar.Update))]
    class HotkeyBarHidePatch
    {
        static bool Prefix(HotkeyBar __instance)
        {
            if (VHVRConfig.NonVrPlayer())
            {
                return true;
            }
            if (VHVRConfig.HideHotbar())
            {
                clearHotbar(__instance);
                return false;
            }
            return true;
        }

        private static void clearHotbar(HotkeyBar hotkeyBar)
        {
            foreach (var element in hotkeyBar.m_elements)
            {
                UnityEngine.Object.Destroy(element.m_go);
            }
            hotkeyBar.m_elements.Clear();
        }
    }
    [HarmonyPatch(typeof(Hud),nameof(Hud.UpdateStamina))]
    class StaminaPatch
    {
        private static void Postfix(RectTransform ___m_staminaBar2Root, float ___m_staminaHideTimer, Animator ___m_staminaAnimator)
        {
            if (!VHVRConfig.UseVrControls())
            {
                return;
            }
            if (VHVRConfig.AlwaysShowStamina() || SettingCallback.configRunning)
            {
                ___m_staminaAnimator.SetBool("Visible", true);
            }
            if (VHVRConfig.StaminaPanelPlacement() == "Legacy" || VHVRConfig.UseLegacyHud()) 
            {
                return;
            }
            RectTransform rectTransform = ___m_staminaBar2Root.transform as RectTransform;
            rectTransform.anchoredPosition = new Vector2(0f, 130f);
        }
    }
    //Make the message ignore the fishing distance meter when the fishing float is being reeled
    [HarmonyPatch(typeof(FishingFloat), "Message")]
    class PatchFishingText
    {
        public static bool Prefix(FishingFloat __instance,string msg)
        {
            if (VHVRConfig.NonVrPlayer()||!__instance||!FishingManager.instance)
            {
                return true;
            }

            var regex = "[0-9]+[mM]";
            if (Regex.IsMatch(msg, regex))
            {
                return false;
            }

            return true;
        }
    }
    //Make the message ignore the fishing distance meter when the fishing float is just got into water
    [HarmonyPatch(typeof(Player), "Message")]
    class PatchFishingTextPlayer
    {
        public static bool Prefix(Player __instance, string msg)
        {
            if (VHVRConfig.NonVrPlayer() || !__instance || __instance != Player.m_localPlayer || !FishingManager.instance) 
            {
                return true;
            }

            var regex = "[0-9]+[mM]";
            if (Regex.IsMatch(msg, regex))
            {
                return false;
            }

            return true;
        }
    }

    // Shows cinematics on the VRGUI instead of on CinematicsManager's own flat camera, which would also
    // disable the VR camera while playing. This includes the startup intro which IntroCinematicVrDelayPatch
    // holds back until the VRGUI is ready to show it.
    [HarmonyPatch(typeof(CinematicsManager), nameof(CinematicsManager.Play), new Type[] { typeof(CinematicsManager.VideoEntry), typeof(CinematicsManager.VideoCompleteAction) })]
    class CinematicsManager_Play_Patch
    {
        // Deliberately looser than VRGUI.isReadyToShowCinematic, which the intro gate uses: this has to be true
        // whenever VHVR owns the camera, even in the moments when the GUI panel is not up, because otherwise
        // Play() would disable the camera the headset renders with and VRPlayer.enableCameras() would rebuild
        // it. Answering true too early only costs a badly laid out video for a frame.
        private static bool ShouldPatch()
        {
            return !VHVRConfig.NonVrPlayer() && VRPlayer.instance != null && CinematicsManager.s_instance != null;
        }

        static void Prefix(CinematicsManager.VideoEntry video)
        {
            if (!ShouldPatch() || video == null)
            {
                return;
            }
            var clip = video.m_videoClip != null ? video.m_videoClip : video.m_videoClipLow;
            if (clip == null)
            {
                return;
            }
            // Set up before vanilla starts the video player.
            VRCinematicScreen.OnPlay(CinematicsManager.s_instance, clip);
        }

        static void Postfix(bool __result)
        {
            if (!__result || !ShouldPatch())
            {
                return;
            }
            // Play() still enables CinematicsManager's own camera, which would render over the VRGUI. No camera
            // needs restoring: the transpiler below leaves m_mainCamera null, so Play() disabled none, and Stop()
            // is fine with m_camera already being disabled.
            CinematicsManager.s_instance.m_camera.enabled = false;
        }

        // Hides the main camera from Play(), which stores it in m_mainCamera and disables it for the length of
        // the cinematic (Stop() enables it again). Once VR is running Utils.GetMainCamera() is the VR camera, so
        // vanilla would disable the camera the headset renders with, and VRPlayer.enableCameras() reacts to a
        // disabled VR camera by rebuilding it and destroying the follow camera along with it. Both Play() and
        // Stop() null check m_mainCamera, so leaving it null means neither touches any camera at all, and the
        // video goes to the VRGUI instead. This returns the camera unchanged only in flat screen mode or after
        // VR failed to initialize, in which case the startup intro plays flat with the vanilla camera.
        private static Camera GetMainCameraForCinematic()
        {
            return ShouldPatch() ? null : Utils.GetMainCamera();
        }

        private static readonly MethodInfo getMainCamera =
            AccessTools.Method(typeof(Utils), nameof(Utils.GetMainCamera));

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var patched = new List<CodeInstruction>();
            int patchedCount = 0;
            foreach (var instruction in instructions)
            {
                if (instruction.Calls(getMainCamera))
                {
                    patched.Add(
                        CodeInstruction.Call(
                            typeof(CinematicsManager_Play_Patch), nameof(GetMainCameraForCinematic)));
                    patchedCount++;
                }
                else
                {
                    patched.Add(instruction);
                }
            }
            if (patchedCount != 1)
            {
                LogError(
                    "CinematicsManager.Play: patched " + patchedCount +
                    " of the 1 expected Utils.GetMainCamera() call, the VR camera may be disabled by cinematics.");
            }
            return patched;
        }
    }

    [HarmonyPatch(typeof(FejdStartup), "LoadMainScene")]
    class PatchStartup1
    {
        public static void Prefix()
        {
            if (VHVRConfig.NonVrPlayer())
            {
                return;
            }
            SoftwareCursor.simulatedScreenSize = new Vector3(Screen.width, Screen.height);
            
            VRGUI.originalResolution = new Vector2(Screen.width, Screen.height);
            VRGUI.originalFullScreen = Screen.fullScreen;
            VRGUI.isResized = true;
            if (VHVRConfig.GetUiPanelResoCompatibility())
            {
                SoftwareCursor.simulatedScreenSize = new Vector3(VHVRConfig.GetUiPanelResolution().x, VHVRConfig.GetUiPanelResolution().y);
                Screen.SetResolution((int)VHVRConfig.GetUiPanelResolution().x, (int)VHVRConfig.GetUiPanelResolution().y, false);
            }
        }
    }
    [HarmonyPatch(typeof(Game), "Update")]
    class PatchStartup2
    {
        public static void Postfix()
        {
            if (VHVRConfig.NonVrPlayer())
            {
                return;
            }
            if (VRGUI.isResized)
            {
                if (SceneManager.GetActiveScene().name == "main")
                {
                    if (SceneManager.GetActiveScene().isLoaded)
                    {
                        if (VHVRConfig.GetUiPanelResoCompatibility())
                        {
                            Screen.SetResolution((int)VRGUI.originalResolution.x, (int)VRGUI.originalResolution.y, VRGUI.originalFullScreen);
                        }
                        VRGUI.isResized = false;
                    }
                }
            }
        }
    }

    [HarmonyPatch(typeof(Utils), "ClampUIToScreen")]
    class PatchTooltip
    {
        public static bool Prefix(RectTransform transform)
        {
            if (VHVRConfig.NonVrPlayer())
            {
                return true;
            }
            Vector3[] array = new Vector3[4];
            transform.GetWorldCorners(array);
            if (Utils.GetMainCamera() == null)
            {
                return false;
            }
            float num = 0f;
            float num2 = 0f;
            if (array[2].x > (float)VRGUI.GUI_DIMENSIONS.x)
            {
                num -= array[2].x - (float)VRGUI.GUI_DIMENSIONS.x;
            }
            if (array[0].x < 0f)
            {
                num -= array[0].x;
            }
            if (array[2].y > (float)VRGUI.GUI_DIMENSIONS.y)
            {
                num2 -= array[2].y - (float)VRGUI.GUI_DIMENSIONS.y;
            }
            if (array[0].y < 0f)
            {
                num2 -= array[0].y;
            }
            Vector3 position = transform.position;
            position.x += num;
            position.y += num2;
            transform.position = position;
            return false;
        }
    }

    [HarmonyPatch(typeof(Minimap), "ScreenToWorldPoint")]
    class PatchMapPinMouseFix
    {
        public static void Prefix(Minimap __instance, ref Vector3 mousePos)
        {
            if (VHVRConfig.NonVrPlayer() || __instance.m_selectedType == Minimap.PinType.Death)
            {
                return;
            }
            // Minimap.ScreenToWorldPoint resolves the point with a null camera, which makes it treat
            // mousePos as raw world coordinates rather than screen coordinates. Project the cursor onto
            // the map rect through the canvas camera and hand over the resulting world point, so the
            // click lands under the cursor no matter how the window resolution, the captured screen size
            // and the configured UI panel resolution relate to each other.
            RectTransform mapRect = __instance.m_mapImageLarge.transform as RectTransform;
            Canvas canvas = mapRect == null ? null : mapRect.GetComponentInParent<Canvas>();
            Camera camera = canvas == null ? null : canvas.rootCanvas.worldCamera;
            if (camera == null)
            {
                mousePos = SoftwareCursor.ScaledMouseVector();
                return;
            }
            Vector3 worldPoint;
            if (RectTransformUtility.ScreenPointToWorldPointInRectangle(
                mapRect, SoftwareCursor.simulatedMousePosition, camera, out worldPoint))
            {
                mousePos = worldPoint;
            }
        }
    }

    // The map shader leaves the Mistlands transparent on the VR GUI panel.
    [HarmonyPatch(typeof(Minimap), "Awake")]
    class Minimap_Awake_AlphaPatch
    {
        static void Postfix(Minimap __instance)
        {
            if (__instance.m_mapImageLarge != null)
            {
                GuiAlphaRestorer.RestoreRect(__instance.m_mapImageLarge.rectTransform);
            }
        }
    }

    // The item icons leave the world showing through their shadows on the VR GUI panel.
    [HarmonyPatch(typeof(InventoryGui), "Awake")]
    class InventoryGui_Awake_AlphaPatch
    {
        private const string PANEL_NAME = "Bkg";

        static void Postfix(InventoryGui __instance)
        {
            GuiAlphaRestorer.RestorePanel(__instance.m_player.transform, PANEL_NAME);
            GuiAlphaRestorer.RestorePanel(__instance.m_container.transform, PANEL_NAME);
            GuiAlphaRestorer.RestorePanel(__instance.m_crafting.transform, PANEL_NAME);
            GuiAlphaRestorer.RestorePanel(__instance.m_info.transform, PANEL_NAME);
            GuiAlphaRestorer.RestorePanel(__instance.m_skillsDialog.transform, "SkillsFrame/bkg");
            GuiAlphaRestorer.RestorePanel(__instance.m_trophiesPanel.transform, "TrophiesFrame/border (1)");
            GuiAlphaRestorer.RestorePanel(__instance.m_achievementsPanel.transform, "AchFrame/border (1)");
            GuiAlphaRestorer.RestorePanel(__instance.m_achievementsPanel.transform, "AchDetails/border");
        }
    }

    // As do the piece icons of the build menu.
    [HarmonyPatch(typeof(BuildUi), "Awake")]
    class BuildUi_Awake_AlphaPatch
    {
        static void Postfix(BuildUi __instance)
        {
            GuiAlphaRestorer.RestorePanel(__instance.transform, "bar/SelectionWindow/Background");
        }
    }

    [HarmonyPatch(typeof(InventoryGui), "UpdateItemDrag")]
    class PatchItemDragMouseFix
    {
        public static bool Prefix(InventoryGui __instance, GameObject ___m_dragGo)
        {
            if (VHVRConfig.NonVrPlayer())
            {
                return true;
            }
            if (__instance.m_dragGo)
            {
                // The nudge away from the cursor tip is given in cursor coordinates and projected with
                // it, so the ghost stays at the same visual offset whatever the canvas scale is.
                __instance.m_dragGo.transform.position =
                    SoftwareCursor.CursorWorldPosition(__instance.m_dragGo.transform, new Vector2(10, 50));
                Image component = __instance.m_dragGo.transform.Find("icon").GetComponent<Image>();
                TMPro.TMP_Text component2 = __instance.m_dragGo.transform.Find("name").GetComponent<TMPro.TMP_Text>();
                TMPro.TMP_Text component3 = __instance.m_dragGo.transform.Find("amount").GetComponent<TMPro.TMP_Text>();
                component.sprite = __instance.m_dragItem.GetIcon();
                component2.text = __instance.m_dragItem.m_shared.m_name;
                component3.text = ((__instance.m_dragAmount > 1) ? __instance.m_dragAmount.ToString() : "");
                if (Input.GetMouseButton(1))
                {
                    __instance.SetupDragItem(null, null, 1);
                }
            }
            return false;
        }
    }

    [HarmonyPatch(typeof(UITooltip), "LateUpdate")]
    class PatchItemTooltipHover
    {
        public static bool Prefix(UITooltip __instance)
        {
            if (VHVRConfig.NonVrPlayer())
            {
                return true;
            }
            if (UITooltip.m_current == __instance && !UITooltip.m_tooltip.activeSelf)
            {
                __instance.m_showTimer += Time.deltaTime;
                if (__instance.m_showTimer > 0.5f || (ZInput.IsGamepadActive() && !ZInput.IsMouseActive()))
                {
                    UITooltip.m_tooltip.SetActive(true);
                }
            }
            if (UITooltip.m_current == __instance)
            {
                if (UITooltip.m_hovered == null)
                {
                    UITooltip.HideTooltip();
                    return false;
                }
                if (!CursorIsWithinHovered(UITooltip.m_hovered))
                {
                    // Deliberately not HideTooltip(): that clears m_current, and Unity fires no new
                    // OnPointerEnter while the pointer stays within the same element, so the tooltip
                    // could never re-appear. Reset instead so it re-arms when the cursor comes back.
                    __instance.m_showTimer = 0f;
                    UITooltip.m_tooltip.SetActive(false);
                    return false;
                }
                UITooltip.m_tooltip.transform.position =
                    SoftwareCursor.CursorWorldPosition(UITooltip.m_tooltip.transform, Vector2.zero);
                Utils.ClampUIToScreen(UITooltip.m_tooltip.transform.GetChild(0).transform as RectTransform);
            }
            return false;
        }

        // Tested against the canvas camera and the same cursor value that Input.mousePosition is
        // patched to return, so this agrees with the hover the EventSystem itself resolved. Passing
        // no camera instead compares against raw world coordinates, which only lines up when the
        // canvas position, the captured screen size and the UI panel resolution all coincide.
        // The UITooltip component is also not necessarily on the object whose rect covers the
        // visible hover area, so accept the cursor being over any rect below it.
        private static bool CursorIsWithinHovered(GameObject hovered)
        {
            var canvas = hovered.GetComponentInParent<Canvas>();
            var camera = canvas == null ? null : canvas.rootCanvas.worldCamera;
            foreach (var rectTransform in hovered.GetComponentsInChildren<RectTransform>())
            {
                if (rectTransform != null &&
                    RectTransformUtility.RectangleContainsScreenPoint(
                        rectTransform, SoftwareCursor.simulatedMousePosition, camera))
                {
                    return true;
                }
            }
            return false;
        }
    }

    // Mods may build extra UI inside the item tooltip, e.g. Epic Loot (0.15.2+) wraps its text in a scroll box made
    // with Jotunn's GUIManager.CreateScrollView. Such objects start out on the Default layer, which the VR GUI camera
    // does not render, and get placed by the mod against the desktop screen rather than the VR GUI panel. This runs
    // after every other tooltip placement to put both right without referring to any particular mod.
    [HarmonyPatch(typeof(UITooltip), "LateUpdate")]
    [HarmonyAfter("randyknapp.mods.epicloot")]
    class PatchModdedTooltipContent
    {
        private static readonly List<Transform> tooltipTransforms = new List<Transform>();
        private static readonly Vector3[] corners = new Vector3[4];

        [HarmonyPriority(Priority.Last)]
        public static void Postfix(UITooltip __instance)
        {
            if (VHVRConfig.NonVrPlayer() || UITooltip.m_current != __instance)
            {
                return;
            }
            GameObject tooltip = UITooltip.m_tooltip;
            if (tooltip == null || !tooltip.activeInHierarchy)
            {
                return;
            }

            tooltipTransforms.Clear();
            tooltip.GetComponentsInChildren(true, tooltipTransforms);
            foreach (Transform child in tooltipTransforms)
            {
                if (child.gameObject.layer != tooltip.layer)
                {
                    child.gameObject.layer = tooltip.layer;
                }
            }
            tooltipTransforms.Clear();

            KeepNestedCanvasesOnPanel(tooltip.transform);
        }

        // Shifts the nested canvases directly below the tooltip (Epic Loot's item box and the box comparing it with
        // the equipped item) together, so that their combined bounds lie on the GUI panel. Bounds are measured through
        // the canvas camera, i.e. in pixels of the GUI texture, so the result does not depend on how the canvas
        // position, the desktop window size and the UI panel resolution relate to each other.
        private static void KeepNestedCanvasesOnPanel(Transform tooltip)
        {
            Canvas rootCanvas = tooltip.GetComponentInParent<Canvas>();
            Camera camera = rootCanvas == null ? null : rootCanvas.rootCanvas.worldCamera;
            if (camera == null)
            {
                return;
            }

            bool found = false;
            Vector2 min = Vector2.positiveInfinity;
            Vector2 max = Vector2.negativeInfinity;
            float depth = 0;
            for (int i = 0; i < tooltip.childCount; i++)
            {
                RectTransform box = tooltip.GetChild(i) as RectTransform;
                if (box == null || !box.gameObject.activeSelf || box.GetComponent<Canvas>() == null)
                {
                    continue;
                }
                box.GetWorldCorners(corners);
                foreach (Vector3 corner in corners)
                {
                    Vector3 screenPoint = camera.WorldToScreenPoint(corner);
                    min = Vector2.Min(min, screenPoint);
                    max = Vector2.Max(max, screenPoint);
                    depth = screenPoint.z;
                }
                found = true;
            }
            if (!found)
            {
                return;
            }

            Vector2 shift = Vector2.zero;
            if (max.x > camera.pixelWidth)
            {
                shift.x = camera.pixelWidth - max.x;
            }
            if (min.x + shift.x < 0)
            {
                shift.x = -min.x;
            }
            if (max.y > camera.pixelHeight)
            {
                shift.y = camera.pixelHeight - max.y;
            }
            if (min.y + shift.y < 0)
            {
                // Keep the top on the panel rather than the bottom: an oversized box is still readable from its start.
                shift.y = -min.y;
                if (max.y + shift.y > camera.pixelHeight)
                {
                    shift.y = camera.pixelHeight - max.y;
                }
            }
            if (shift == Vector2.zero)
            {
                return;
            }

            Vector3 origin = new Vector3(min.x, min.y, depth);
            Vector3 worldShift =
                camera.ScreenToWorldPoint(origin + (Vector3)shift) - camera.ScreenToWorldPoint(origin);
            for (int i = 0; i < tooltip.childCount; i++)
            {
                Transform box = tooltip.GetChild(i);
                if (box is RectTransform && box.gameObject.activeSelf && box.GetComponent<Canvas>() != null)
                {
                    box.position += worldShift;
                }
            }
        }
    }

    // Vanilla draws damage texts on the HUD canvas, at the screen position of the main camera, which only makes them
    // show up in odd places on the VR GUI panel. VR players get them from VRDamageTexts instead, or not at all if
    // they are disabled.
    [HarmonyPatch(typeof(DamageText), "AddInworldText")]
    class PatchDamageText
    {
        public static bool Prefix()
        {
            return VHVRConfig.NonVrPlayer() || VHVRConfig.ShowDamageText();
        }

        public static void Postfix(DamageText __instance, bool mySelf)
        {
            if (VHVRConfig.NonVrPlayer() || !VHVRConfig.ShowDamageText() || __instance.m_worldTexts.Count == 0)
            {
                return;
            }

            var lastText = __instance.m_worldTexts.Last();
            VRDamageTexts.Pool().CreateText(lastText.m_textField, lastText.m_worldPos, mySelf, lastText.m_duration);
            UnityEngine.Object.Destroy(lastText.m_gui);
            __instance.m_worldTexts.Remove(lastText);
        }
    }
    [HarmonyPatch(typeof(Player), nameof(Player.OnDeath))]
    class PatchDeath
    {
        public static void Postfix(Player __instance)
        {
            if (VHVRConfig.NonVrPlayer() || __instance != Player.m_localPlayer)
            {
                return;
            }
            VRHud.instance.resetHUDDeath();
            VRGUI.triggerGuiRecenter();
        }
    }
}

