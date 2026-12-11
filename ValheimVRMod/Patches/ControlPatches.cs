using ValheimVRMod.VRCore.Backends;
using System;
using System.Collections.Generic;
using ValheimVRMod.VRCore;
using ValheimVRMod.VRCore.UI;
using HarmonyLib;
using System.Reflection;
using ValheimVRMod.Scripts;
using ValheimVRMod.Utilities;
using System.Reflection.Emit;
using UnityEngine;
using ValheimVRMod.Scripts.Block;

namespace ValheimVRMod.Patches {
    // These patches are used to inject the VR inputs into the game's control system

    [HarmonyPatch(typeof(ZInput), nameof(ZInput.GetButtonDown))]
    class ZInput_GetButtonDown_Patch {
        private static HashSet<string> pendingButtons = new HashSet<string>();

        static public void EmulateButtonDown(string name)
        {
            pendingButtons.Add(name);
        }

        static bool Prefix(string name, ref bool __result) {
            if (pendingButtons.Remove(name)) {
                __result = true;
                return false;
            }

            // Need to bypass original function for any required ZInputs that begin
            // with "Joy" to ensure the VR Controls still work when
            // Gamepad is disabled.
            if (VRControls.mainControlsActive && !ZInput.IsGamepadEnabled() && isUsedJoyZinput(name)) {
                __result = VRControls.instance.GetButtonDown(name);
                return false;
            }

            return true;
        }

        private static bool isUsedJoyZinput(string name) {
            return name == "JoyMenu" ||
                   name == "JoyPlace" ||
                   name == "JoyPlace" ||
                   name == "JoyRemove";
        }

        static void Postfix(string name, ref bool __result) {
            if (VRControls.mainControlsActive) {
                __result = __result || VRControls.instance.GetButtonDown(name);
            }
        }
    }

    [HarmonyPatch(typeof(ZInput), nameof(ZInput.GetButtonUp))]
    class ZInput_GetButtonUp_Patch {
        static void Postfix(string name, ref bool __result) {
            if (VRControls.mainControlsActive) {
                __result = __result || VRControls.instance.GetButtonUp(name);
            }
        }
    }

    [HarmonyPatch(typeof(ZInput), nameof(ZInput.GetButton))]
    class ZInput_GetButton_Patch {
        static void Postfix(string name, ref bool __result) {
            if (VRControls.mainControlsActive) {
                __result = __result || VRControls.instance.GetButton(name);
            }
        }
    }

    [HarmonyPatch(typeof(ZInput), nameof(ZInput.GetKeyDown))]
    class ZInput_GetKeyDown_Patch
    {
        private static HashSet<KeyCode> pendingKeys = new HashSet<KeyCode>();

        static public void EmulateKeyDown(KeyCode key)
        {
            pendingKeys.Add(key);
        }

        static bool Prefix(KeyCode key, ref bool __result)
        {
            if (pendingKeys.Remove(key))
            {
                __result = true;
                return false;
            }
            // F2 cycles ConnectPanel through the connection info, the performance panel and hidden. Read the action
            // only when the game asks for the key, so that one press steps the panel once.
            if (key == KeyCode.F2 && !VHVRConfig.NonVrPlayer() &&
                VRInputActions.valheim_ToggleInfoPanel != null &&
                VRInputActions.valheim_ToggleInfoPanel.GetStateDown(VRInputSource.Any))
            {
                __result = true;
                return false;
            }
            return true;
        }
    }

    // PlayerController#FixedUpdate reads the left stick through this Vector2 overload; GetJoyLeftStickX() and
    // GetJoyLeftStickY() are only thin wrappers over it, so this single postfix reaches every caller. Patching
    // the wrappers as well would apply the VR input twice for the menus that read them.
    [HarmonyPatch(typeof(ZInput), nameof(ZInput.GetJoyLeftStick))]
    class ZInput_GetJoyLeftStick_Patch {
        static void Postfix(ref Vector2 __result) {
            if (!VRControls.mainControlsActive) {
                return;
            }

            var joystick = VRControls.instance.GetJoyLeftStickInput();

            // GetJoyLeftStickY() returns this vector's y axis negated, and VRControls reports forward/backward
            // in that same flipped convention, so the y injection is applied against the flip and flipped back.
            // Getting this wrong inverts forward and backward instead of failing visibly.
            float forward = -__result.y;

            // Add a dead zone to ship control so that it is harder to change speed or heading by accident.
            // Forward/backward moves the sail a whole step at a time, so it needs a wider one than steering.
            if (Player.m_localPlayer != null && Player.m_localPlayer.IsAttached()) {
                __result.x = ApplyDeadZone(__result.x, joystick.x, 0.3f);
                __result.y = -ApplyDeadZone(forward, joystick.y, 0.9f);
                return;
            }

            __result.x += VRControls.smoothWalkX / VHVRConfig.AutoRunThreshold() + (VRPlayer.gesturedLocomotionManager?.stickOutputX ?? 0);
            __result.y = -(forward + VRControls.smoothWalkY / VHVRConfig.AutoRunThreshold() + (VRPlayer.gesturedLocomotionManager?.stickOutputY ?? 0));
        }

        private static float ApplyDeadZone(float vanillaAxis, float vrAxis, float deadZone) {
            return vrAxis > -deadZone && vrAxis < deadZone ? 0f : vanillaAxis + vrAxis;
        }
    }

    [HarmonyPatch(typeof(ZInput), nameof(ZInput.GetJoyRightStickX))]
    class ZInput_GetJoyRightStickX_Patch {
        static void Postfix(ref float __result) {
            if (VRControls.mainControlsActive) {

                if (ZInput_GetJoyRightStickY_Patch.hasRunInput 
                    && VRControls.instance.GetJoyRightStickX() > -0.5f 
                    && VRControls.instance.GetJoyRightStickX() < 0.5f)
                {
                    return;
                }

                if (VRPlayer.inImmersiveDodge)
                {
                    return;
                }

                // When toggling running, disable turning left or right if the the x-rotation amount of the stick is less than the y-rotation amount.
                // This prevents unwanted accidental turning when moving the stick forward or backward.
                // TODO: examine whether this check should be enabled for smooth-turn mode as well.
                if (VHVRConfig.SnapTurnEnabled() && Mathf.Abs(VRControls.instance.GetJoyRightStickX()) < Mathf.Abs(VRControls.instance.GetJoyRightStickY()))
                {
                    return;
                }

                __result = __result + VRControls.instance.GetJoyRightStickX();
            }
        }
    }

    [HarmonyPatch(typeof(ZInput), nameof(ZInput.GetJoyRightStickY))]
    class ZInput_GetJoyRightStickY_Patch {

        private const float TOGGLE_RUN_SENSITIVITY = -0.85f;

        public static bool togglingRun { get; private set; }
        public static bool hasRunInput { get { return togglingRun; } }

        static void Postfix(ref float __result) {
            if (!VRControls.mainControlsActive)
            {
                return;
            }

            var joystick = VRControls.instance.GetJoyRightStickY();

            togglingRun = joystick < TOGGLE_RUN_SENSITIVITY;

            __result = __result + joystick;
        }
    }

    [HarmonyPatch(typeof(PlayerController), "LateUpdate")]
    class PlayerController_LateUpdate_Patch
    {
        private static MethodInfo IsGamepadActive =
             AccessTools.Method(typeof(ZInput), nameof(ZInput.IsGamepadActive));
        private static MethodInfo IsMouseActive =
             AccessTools.Method(typeof(ZInput), nameof(ZInput.IsMouseActive));

        private static bool UsingVrControls()
        {
            return !VHVRConfig.NonVrPlayer() && VHVRConfig.UseVrControls();
        }

        private static bool IsGamepadActivePatched()
        {
            // Make the vanilla game believe that the gamepad is active so that it will use ZInput.GetJoyRightStickX() which we patch to turn the player left/right.
            return UsingVrControls() || ZInput.IsGamepadActive();
        }

        private static bool IsMouseActivePatched()
        {
            // The look-input branch only falls through to the gamepad right stick when the mouse is
            // inactive. A VR player's input source is still KeyboardMouse, so without this the right
            // stick is never read and thumbstick turning does nothing.
            return !UsingVrControls() && ZInput.IsMouseActive();
        }

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var gamepadReplacement =
                AccessTools.Method(
                    typeof(PlayerController_LateUpdate_Patch), nameof(IsGamepadActivePatched));
            var mouseReplacement =
                AccessTools.Method(
                    typeof(PlayerController_LateUpdate_Patch), nameof(IsMouseActivePatched));
            // Only the look-input branch should be redirected. The earlier ZInput.IsGamepadActive()
            // call guards the take-input-delay early return and must keep its vanilla meaning,
            // otherwise the delay would suppress turning for VR players only. The mouse check marks
            // the start of the look-input branch, so patch gamepad checks after it.
            bool inLookInputBranch = false;
            int patchedCount = 0;
            foreach (var instruction in instructions)
            {
                if (instruction.Calls(IsMouseActive))
                {
                    inLookInputBranch = true;
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = mouseReplacement;
                    patchedCount++;
                }
                else if (inLookInputBranch && instruction.Calls(IsGamepadActive))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = gamepadReplacement;
                    patchedCount++;
                }
                yield return instruction;
            }

            if (patchedCount < 2)
            {
                LogUtils.LogError(
                    "PlayerController.LateUpdate: patched only " + patchedCount +
                    " of the 2 expected input source checks, thumbstick turning may not work.");
            }
        }
    }

    // Patch to enable rotation of pieces using VR control actions
    [HarmonyPatch(typeof(Player), nameof(Player.UpdatePlacement))]
    class Player_Update_Placement_PieceRotationPatch {
        static void Postfix(Player __instance, bool takeInput, ref int ___m_placeRotation) {
            if (!VRControls.mainControlsActive || __instance != Player.m_localPlayer || !takeInput ||
                !__instance.InPlaceMode() || Hud.IsPieceSelectionVisible()) {
                return;
            }

            ___m_placeRotation += VRControls.instance.getPieceRotation();
            var directRotate = VRControls.instance.getDirectPieceRotation();
            if (directRotate != 999)
            {
                ___m_placeRotation = directRotate;
            }
        }
    }

    //Force position nearby snap points
    [HarmonyPatch(typeof(Player), nameof(Player.UpdatePlacementGhost))]
    class PlacementSnapPoint
    {
        private static bool Prefix(Player __instance, GameObject ___m_placementGhost, GameObject ___m_placementMarkerInstance)
        {
            if (!VRControls.mainControlsActive || __instance != Player.m_localPlayer || !___m_placementGhost || !___m_placementGhost.transform ||
               !__instance.InPlaceMode())
            {
                return true;
            }

            if (!EnsureBuildingManager(__instance))
            {
                return true;
            }

            if (BuildingManager.instance.isCurrentlyFreeMode())
            {
                ___m_placementGhost.SetActive(true);
                BuildingManager.instance.PrecisionUpdate(___m_placementGhost);
                if (___m_placementMarkerInstance)
                {
                    ___m_placementMarkerInstance.SetActive(false);
                }
                BuildingManager.instance.ValidateBuildingPiece(___m_placementGhost);
                return false;
            }
            return true;
        }

        private static void Postfix(Player __instance, GameObject ___m_placementGhost)
        {
            if (!VRControls.mainControlsActive || __instance != Player.m_localPlayer || !___m_placementGhost || !___m_placementGhost.transform ||
                !__instance.InPlaceMode() || !BuildingManager.instance)
            {
                return;
            }

            if (BuildingManager.instance.isSnapMode() && !VRPlayer.IsClickableGuiOpen)
            {
                BuildingManager.instance.UpdateSelectedSnapPoints(___m_placementGhost);
            }

            BuildingManager.instance.UpdateRotationAdvanced(___m_placementGhost);

            if (BuildingManager.instance.isSnapMode())
            {
                return;
            }

            BuildingManager.instance.ValidateBuildingPiece(___m_placementGhost);
        }

        private static bool EnsureBuildingManager(Player player)
        {
            if (BuildingManager.instance != null || !player.InPlaceMode() || player.m_visEquipment == null)
            {
                return BuildingManager.instance;
            }
            
            var item = player.m_visEquipment.m_rightItemInstance;
            if (item == null)
            {
                return false;
            }

            if (item.GetComponentInChildren<BuildingManager>() != null)
            {
                LogUtils.LogError("Found potentially leaked BuildingManager instance");
                return false;
            }

            var meshFilter = item.GetComponentInChildren<MeshFilter>();
            if (meshFilter == null)
            {
                return false;
            }

            // Add building manager in case we missed it earlier (e. g. for modded building tools)
            meshFilter.gameObject.AddComponent<BuildingManager>();

            return true;
        }
    }
    [HarmonyPatch(typeof(Player), "PieceRayTest")]
    class Player_PieceRayTest
    {
        static void Postfix(Player __instance, Piece piece)
        {
            if (!VRControls.mainControlsActive || __instance != Player.m_localPlayer ||
               !__instance.InPlaceMode() || !BuildingManager.instance)
            {
                return;
            }

            if (piece)
            {
                BuildingManager.instance.rayTracedPiece = piece;
            }
        }
    }

    [HarmonyPatch(typeof(Player), "FindClosestSnappoint")]
    class ChangeSnapPointMaxDistance
    {
        private static void Prefix(Player __instance, ref float maxDistance)
        {
            if (!VRControls.mainControlsActive || __instance != Player.m_localPlayer ||
                !__instance.InPlaceMode() || !BuildingManager.instance)
            {
                return;
            }

            if (BuildingManager.instance.IsReferenceMode())
            {
                maxDistance = 10f;
            }
        }
    }

    [HarmonyPatch(typeof(Minimap), nameof(Minimap.UpdateMap))]
    class Minimap_UpdateMap_Patch {
        private static MethodInfo getJoyLeftStickX =
            AccessTools.Method(typeof(ZInput), nameof(ZInput.GetJoyLeftStickX), new Type[0]);

        private static MethodInfo getJoyLeftStickY =
            AccessTools.Method(typeof(ZInput), nameof(ZInput.GetJoyLeftStickY), new Type[0]);

        private static float getJoyLeftStickXPatched() {
            if (VRControls.mainControlsActive) {
                return 0.0f;
            }

            return ZInput.GetJoyLeftStickX();
        }

        private static float getJoyLeftStickYPatched() {
            if (VRControls.mainControlsActive) {
                return 0.0f;
            }

            return ZInput.GetJoyLeftStickY();
        }

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) {
            var original = new List<CodeInstruction>(instructions);
            var patched = new List<CodeInstruction>();
            foreach (var instruction in original) {
                // If using VR controls, disable the joystick for the purposes
                // of moving the map around since that will be done with
                // simulated mouse cursor click and drag via laser pointer.
                if (instruction.Calls(getJoyLeftStickX)) {
                    patched.Add(CodeInstruction.Call(typeof(Minimap_UpdateMap_Patch),
                        nameof(getJoyLeftStickXPatched), new Type[0]));
                }
                else if (instruction.Calls(getJoyLeftStickY)) {
                    patched.Add(CodeInstruction.Call(typeof(Minimap_UpdateMap_Patch),
                        nameof(getJoyLeftStickYPatched), new Type[0]));
                }
                else if (instruction.Calls(GetButtonPatchUtils.GetButtonDownOriginal))
                {
                    // Necessary for map zoom in case ZInput prefix/postfix stops working
                    patched.Add(CodeInstruction.Call(typeof(GetButtonPatchUtils),
                        nameof(GetButtonPatchUtils.GetButtonDownPatched), new[] { typeof(string) }));
                }
                else {
                    patched.Add(instruction);
                }
            }
            return patched;
        }
    }

    // We need to track when the piece selection menu was just hidden
    // as a result of the user clicking on it so that we don't
    // cause a placement right after the menu is closed and the
    // trigger is released.
    // The close is recorded as a timestamp rather than a flag so that it expires on its own: a
    // close that is not followed by a placement input must not keep suppressing later placements.
    static class BuildHudTracker
    {
        // Roughly matches the PlayerController.SetTakeInputDelay(0.2f) that vanilla itself applies
        // when closing the build menu.
        private const float SUPPRESS_PLACEMENT_DURATION = 0.25f;

        private static float buildHudClosedTime = -9999f;

        public static bool buildHudJustToggledOff
        {
            get { return Time.time - buildHudClosedTime < SUPPRESS_PLACEMENT_DURATION; }
        }

        public static void NotifyBuildHudClosed()
        {
            buildHudClosedTime = Time.time;
        }

        public static void ClearBuildHudClosed()
        {
            buildHudClosedTime = -9999f;
        }
    }

    // Since Valheim 1.0 the build menu is the BuildUi component and selecting a piece closes it via
    // Hud.CloseBuildUi(), so this is the path behind an accidental placement on piece selection.
    [HarmonyPatch(typeof(Hud), nameof(Hud.CloseBuildUi))]
    class Hud_CloseBuildUi_Patch
    {
        static void Postfix()
        {
            BuildHudTracker.NotifyBuildHudClosed();
        }
    }

    [HarmonyPatch(typeof(Hud), nameof(Hud.TogglePieceSelection))]
    class Hud_TogglePieceSelection_Patch
    {
        static void Postfix()
        {
            if (!Hud.IsPieceSelectionVisible())
            {
                BuildHudTracker.NotifyBuildHudClosed();
            }
        }
    }

    // Legacy close path, kept because some gamepad flows still route through it.
    [HarmonyPatch(typeof(Hud), nameof(Hud.HidePieceSelection))]
    class Hud_HidePieceSelection_Patch
    {
        static void Postfix()
        {
            BuildHudTracker.NotifyBuildHudClosed();
        }
    }
    
    [HarmonyPatch(typeof(Player), nameof(Player.UpdatePlacement))]
    class Player_UpdatePlacement_BuildInputPatch
    {
        private static readonly string placementInput = "JoyPlace";
    
        private static bool ShouldTriggerBuildPlacement(string inputName)
        {
            if (inputName != placementInput)
            {
                return GetButtonPatchUtils.GetButtonDownPatched(inputName);
            }
    
            if (WeaponCollision.hasPendingToolUsageOutput)
            {
                WeaponCollision.hasPendingToolUsageOutput = false;
                return true;
            }
    
            if (!BuildingManager.instance)
            {
                return GetButtonPatchUtils.GetButtonDownPatched(inputName);
            }
            // Only the ray hand's trigger places the piece: normally the dominant hand, whose pointer the placement
            // ray comes from, or the free hand while it casts the ray at the ground beneath it instead (see
            // PlaceModeRayVectorProvider). The other trigger is left to the building controls,
            // e.g. both triggers together for JoyAltPlace. The build hud flag is still cleared by either trigger,
            // since either hand can have picked the piece that closed it.
            if (VHVRConfig.BuildOnRelease())
            {
                bool inputReceived = GetButtonPatchUtils.GetButtonUpPatched(inputName);
                if (BuildHudTracker.buildHudJustToggledOff && inputReceived)
                {
                    // Since the build hud was just toggled off and the input was receieved,
                    // we won't trigger the placement. Instead just clear the recorded close time.
                    LogUtils.LogDebug("Resetting buildHudToggledFlag");
                    BuildHudTracker.ClearBuildHudClosed();
                    return false;
                } else
                {
                    inputReceived = inputReceived &&
                        LaserPointerChords.leftClickAction.GetStateUp(PlaceModeRayVectorProvider.rayHandInputSource);
                    if (inputReceived && !BuildingManager.instance.isCurrentlyMoving() && VHVRConfig.FreePlaceAutoReturn())
                    {
                        BuildingManager.instance.ExitPreciseMode();
                    }
                    if (BuildingManager.instance.isHoldingJump())
                        return false;
                    return inputReceived;
                }
            }
            else
            {
                bool inputReceived = GetButtonPatchUtils.GetButtonDownPatched(inputName);
                if (BuildHudTracker.buildHudJustToggledOff && inputReceived)
                {
                    LogUtils.LogDebug("Resetting buildHudToggledFlag");
                    BuildHudTracker.ClearBuildHudClosed();
                    return false;
                }
                inputReceived = inputReceived &&
                    LaserPointerChords.leftClickAction.GetStateDown(PlaceModeRayVectorProvider.rayHandInputSource);
                if (inputReceived && !BuildingManager.instance.isCurrentlyMoving() && VHVRConfig.FreePlaceAutoReturn())
                {
                    BuildingManager.instance.ExitPreciseMode();
                }
                return inputReceived;
            }
        }
    
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var original = new List<CodeInstruction>(instructions);
            var patched = new List<CodeInstruction>();
            if (!VHVRConfig.UseVrControls())
            {
                return original;
            }
            int patchedCount = 0;
            for (int i = 0; i < original.Count; i++)
            {
                var instruction = original[i];
                patched.Add(instruction);
                if (instruction.opcode != OpCodes.Ldstr || i + 1 >= original.Count)
                {
                    continue;
                }
                if (original[i + 1].Calls(GetButtonPatchUtils.GetButtonDownOriginal))
                {
                    patched.Add(
                        CodeInstruction.Call(
                            typeof(Player_UpdatePlacement_BuildInputPatch),
                            nameof(ShouldTriggerBuildPlacement)));
                }
                else if (original[i + 1].Calls(GetButtonPatchUtils.GetButtonUpOriginal)) {
                    patched.Add(
                        CodeInstruction.Call(
                            typeof(GetButtonPatchUtils),
                            nameof(GetButtonPatchUtils.GetButtonUpPatched)));
                }
                else
                {
                    continue;
                }
                patchedCount++;
                i++; // skip the next instruction cause we are replacing it
            }

            if (patchedCount == 0)
            {
                LogUtils.LogError(
                    "Player.UpdatePlacement: found no ZInput button checks to patch, VR build placement will not work.");
            }

            return patched;
        }
    }

    [HarmonyPatch(typeof(Player), nameof(Player.SetControls))]
    class Player_SetControls_RunPatch
    {

        private static bool lastToggleRunInput = false;
        private static bool runToggledOn = false;

        static void Prefix(Player __instance, ref bool run)
        {
            if (__instance != Player.m_localPlayer || !VHVRConfig.UseVrControls())
            {
                return;
            }

            if (__instance.IsRiding())
            {
                run = run || toggleRun();
                return;
            }

            if (holdRun())
            {
                run = true;
                runToggledOn = lastToggleRunInput = false;
                VRControls.isAutoRunActive = false;
            }
            else
            {
                handleRunToggle(ref run);
            }

            run = run || VRControls.isAutoRunActive;
        }

        private static void handleRunToggle(ref bool run)
        {
            bool togglingRun = toggleRun();
            bool runIsTriggered = togglingRun && !lastToggleRunInput;
            bool crouchApplied = LaserPointerChords.IsHeldWithoutLaserScroll(VRInputActions.valheim_ToggleCrouch);
            if (crouchApplied || !VRPlayer.isMoving || Player.m_localPlayer.m_stamina < 1)
            {
                // If the player presses crouch or stops moving, then always stop running.
                runToggledOn = false;
            }
            else if (runIsTriggered)
            {
                if (VRControls.isAutoRunActive)
                {
                    VRControls.isAutoRunActive = runToggledOn = false;
                }
                else
                {
                    // If the player applies sprint input this update, toggle the sprint.
                    runToggledOn = !runToggledOn;
                }
            }
            run = runToggledOn;
            lastToggleRunInput = togglingRun;
        }

        // Run inputs are ignored on a hand that is scrolling with its laser pointer since the scroll chords may
        // share the run stick. Without a binding, toggling run falls back to the right stick; holding run has no
        // fallback.
        private static bool toggleRun()
        {
            if (LaserPointerChords.IsHeldWithoutLaserScroll(VRInputActions.valheim_HoldRun))
            {
                return false;
            }
            return VRInputActions.valheim_ToggleRun.activeBinding ?
                LaserPointerChords.IsHeldWithoutLaserScroll(VRInputActions.valheim_ToggleRun) :
                (ZInput_GetJoyRightStickY_Patch.togglingRun &&
                    !LaserPointerChords.IsScrollingWithLaser(VRInputSource.RightHand));
        }

        private static bool holdRun()
        {
            return VRInputActions.valheim_HoldRun.activeBinding &&
                LaserPointerChords.IsHeldWithoutLaserScroll(VRInputActions.valheim_HoldRun);
        }
    }

    [HarmonyPatch(typeof(Player), nameof(Player.SetControls))]
    public class Player_SetControls_SneakPatch
    {

        public static bool isJoystickSneaking { get { return _isJoystickSneaking; } }
        private static bool _isJoystickSneaking = false;

        // Used for joystick crouch to make sure the player
        // returns the joystick out of "crouch" position to reset
        // it so it doesn't toggle continuously while held down
        private static bool lastUpdateCrouchInput = false;

        // bool crouch is a toggle
        static void Prefix(Player __instance, ref bool crouch)
        {
            if (__instance != Player.m_localPlayer || !VHVRConfig.UseVrControls() || VRPlayer.ShouldPauseMovement)
            {
                return;
            }
            // Indicates whether the crouch is toggled on or not
            //bool isCrouchToggled = AccessTools.FieldRefAccess<Player, bool>(__instance, "m_crouchToggled");
            bool isCrouchToggled = __instance.m_crouchToggled;
            if (VHVRConfig.RoomScaleSneakEnabled())
            {
                handleRoomscaleSneak(__instance, ref crouch, isCrouchToggled);
            }
            else
            {
                handleControllerOnlySneak(__instance, ref crouch, isCrouchToggled);
            }
        }

        static void handleRoomscaleSneak(Player player, ref bool crouch, bool isCrouchToggled)
        {
            if (VRPlayer.isRoomscaleSneaking)
            {
                // First check if player is crouching in real life and
                // use that as highest priority input.
                if (!isCrouchToggled)
                {
                    crouch = true;
                }
                _isJoystickSneaking = false;
                lastUpdateCrouchInput = false;
                // Return immediately since we want to treat
                // physical crouching as higher priority
                return;
            } else if (isCrouchToggled && !_isJoystickSneaking && !player.IsSitting() && !VRPlayer.startingSit)
            {
                // Player is not crouching physically, but game character is
                // in crouch mode, so toggle it off
                lastUpdateCrouchInput = false;
                _isJoystickSneaking = false;
                crouch = true;
            } else
            {
                // Don't do any toggling.
                crouch = false;
            }
            if (!VHVRConfig.ExlusiveRoomScaleSneak())
            {
                // Player is physically standing, but may still want to crouch using joystick
                handleControllerOnlySneak(player, ref crouch, isCrouchToggled);
            }
        }

        static void handleControllerOnlySneak(Player player, ref bool crouch, bool isCrouchToggled)
        {
            bool currentToggleCrouchState = VRInputActions.valheim_ToggleCrouch.state;
            // Crouch and run inputs are ignored on a hand that is scrolling with its laser pointer, since the scroll
            // chords may share their stick. The raw crouch state is still saved below, so letting go of the scroll chord
            // with the stick still held down does not toggle crouch.
            bool crouchToggleTriggered =
                LaserPointerChords.IsHeldWithoutLaserScroll(VRInputActions.valheim_ToggleCrouch) && !lastUpdateCrouchInput;
            bool standupTriggered =
                (ZInput_GetJoyRightStickY_Patch.hasRunInput && !LaserPointerChords.IsScrollingWithLaser(VRInputSource.RightHand)) ||
                LaserPointerChords.IsHeldWithoutLaserScroll(VRInputActions.valheim_ToggleRun) ||
                LaserPointerChords.IsHeldWithoutLaserScroll(VRInputActions.valheim_HoldRun);
            if (crouchToggleTriggered)
            {
                crouch = true;
                if (isCrouchToggled)
                {
                    // Player is currently crouching, but we just set the crouch trigger to "true"
                    // which means the player will about to be not crouching anymore.
                    _isJoystickSneaking = false;
                } else
                {
                    // Player is about to be toggled to crouch position;
                    _isJoystickSneaking = true;
                }
            } else if (standupTriggered)
            {
                if (isCrouchToggled) {
                    // The standup input was applied and crouch is currently triggered on,
                    // so trigger the toggle to make it turn off
                    crouch = true;
                    _isJoystickSneaking = false;
                }
            }
            // Save for next update
            lastUpdateCrouchInput = currentToggleCrouchState;
        }
    }

    [HarmonyPatch(typeof(Player), nameof(Player.SetControls))]
    class Player_SetControls_MouseAimPatch
    {
        static void Prefix(Player __instance, ref bool attack, ref bool attackHold, ref bool secondaryAttack,
            ref bool secondaryAttackHold, bool blockHold)
        {
            MouseAim.UpdateAttackControls(__instance, ref attack, ref attackHold, ref secondaryAttack, ref secondaryAttackHold, blockHold);
        }
    }

    [HarmonyPatch(typeof(Attack), nameof(Attack.OnAttackTrigger))]
    class Attack_OnAttackTrigger_MouseAimPatch
    {
        static void Postfix(Attack __instance)
        {
            if (__instance.m_character != Player.m_localPlayer)
            {
                return;
            }
            MouseAim.OnAttackTriggered();
        }
    }

    [HarmonyPatch(typeof(Player), nameof(Player.SetControls))]
    class Player_SetControls_EquipPatch {
        protected static float timer = 2f;
        protected static float timeEnd = 2f;
        static void Prefix(Player __instance, ref bool attack, ref bool attackHold, ref bool block, ref bool blockHold,
            ref bool secondaryAttack) {
            if (!VHVRConfig.UseVrControls() || __instance != Player.m_localPlayer) {
                return;
            }
            timer = timer <= timeEnd ? timer + Time.deltaTime : timeEnd;

            if (EquipScript.CurrentOffHandEquipType() == EquipType.Bow) {
                if (BowLocalManager.aborting) {
                    block = true;
                    blockHold = true;
                    BowLocalManager.aborting = false;
                }
                else if (BowLocalManager.startedPullingArrow) {
                    if (Player.m_localPlayer.GetLeftItem().m_shared.m_attack.m_bowDraw)
                        attack = true;
                    BowLocalManager.startedPullingArrow = false;
                }
                else {
                    if (Player.m_localPlayer.GetLeftItem().m_shared.m_attack.m_bowDraw)
                    {
                        attackHold = BowLocalManager.isPullingArrow;
                    }
                    else
                    {
                        
                        // TODO: this reads the right hand trigger rather than the hand actually pulling the
                        // string (BowLocalManager's pullingSource), so it is wrong for a left handed player, as
                        // is the right handed haptic feedback below. Preserved as-is for now.
                        if (BowLocalManager.isPullingArrow &&
                            VRInputActions.valheim_Use.GetState(VRInputSource.RightHand) &&
                            timer >= timeEnd)
                        {
                            timeEnd = 2f;
                            timer = 0f;
                            attack = true;
                            attackHold = true;
                            VRPlayer.rightHand.hapticAction.Execute(0, 0.1f, 75, 0.3f, VRInputSource.RightHand);
                        }
                        else
                        {
                            attack = false;
                            attackHold = false;
                        }
                        var currentAnimatorClipInfo = Player.m_localPlayer.m_animator.GetCurrentAnimatorClipInfo(0)?[0];
                        if (currentAnimatorClipInfo != null && ((AnimatorClipInfo)currentAnimatorClipInfo).clip?.name == "Bow Aim Recoil")
                        {
                            timeEnd = ((AnimatorClipInfo)currentAnimatorClipInfo).clip.length / PatchFixedUpdate.lastSpeedUp;
                        }
                    }
                    
                }
                return;
            }

            if (EquipScript.CurrentOffHandEquipType() == EquipType.Shield) {
                blockHold = ShieldBlock.instance?.isBlocking() ?? false;
            }

            // This is the only place that may consume a summoner attack when not riding.
            if (SummonerManager.instance != null && SummonerManager.instance.ConsumeAttemptingAttack())
            {
                attack = true;
                attackHold = true;
            }

            if (OrbManager.instance != null && OrbManager.instance.AttemptingAttack)
            {
                // While riding, MountedAttackUtils initiates the attack instead and only the hold may be raised
                // here, for the same reason as the magic staff case below.
                attack = !MountedAttackUtils.IsRiding();
                attackHold = true;
            }

            // While riding, MountedAttackUtils polls this instead: IsPullingTrigger() reports a pull at most once
            // (see its own lastPullingTriggerFrame), so if this consumed it here too while riding, vanilla's own
            // attack flags below would do nothing (vanilla does not support attacking while riding) and the
            // MountedAttackUtils call that actually fires it would see the pull as already consumed.
            if (!MountedAttackUtils.IsRiding() &&
                EquipScript.CurrentOffHandEquipType() == EquipType.Crossbow &&
                CrossbowManager.IsPullingTrigger(out bool useSecondaryCrossbowAttack))
            {
                if (useSecondaryCrossbowAttack)
                {
                    secondaryAttack = true;
                }
                else
                {
                    attack = true;
                    attackHold = true;
                }
            }

            switch (EquipScript.CurrentMainHandEquipType()) {
                case EquipType.Fishing:
                    if (FishingManager.isThrowing) {
                        attack = true;
                        attackHold = true;
                        FishingManager.isThrowing = false;
                    }
                    
                    blockHold = FishingManager.isPulling;
                    break;

                case EquipType.Spear:
                    if (ThrowableManager.isThrowing) {
                        secondaryAttack = true;
                        ThrowableManager.isThrowing = false;
                    }
                    
                    break;
                
                case EquipType.SpearChitin:
                case EquipType.ThrowObject:
                    if (ThrowableManager.isThrowing) {
                        attack = true;
                        ThrowableManager.isThrowing = false;
                    }

                    break;
                
                case EquipType.Tankard:
                    if (WeaponCollision.isDrinking) {
                        attack = true;
                        WeaponCollision.isDrinking = false;
                    }

                    break;
                case EquipType.Magic:
                    var staff = MagicStaffManagers.Current;
                    if (staff != null && staff.AttemptingAttack)
                    {
                        //Check if there's secondary attack or not, if not, fallback to normal attack
                        if (staff.IsSecondaryAttack)
                        {
                            var canSecondaryAttack = staff.TrySecondaryAttack;
                            attack = canSecondaryAttack;
                            attackHold = canSecondaryAttack;
                            secondaryAttack = canSecondaryAttack;
                        }
                        else
                        {
                            attack = true;
                            attackHold = true;
                        }
                        if (MountedAttackUtils.IsRiding())
                        {
                            // While riding it is MountedAttackUtils that initiates the attack, because vanilla
                            // SetControls clears both the attack trigger and the attack hold whenever the trigger
                            // is raised while mounted. Raising only the hold leaves it untouched, which a looping
                            // staff attack (the staff of frost) needs: Player#PlayerAttackInput aborts such an
                            // attack as soon as the hold drops, cutting it off during its wind-up.
                            attack = false;
                            secondaryAttack = false;
                        }
                        SwingLaunchManager.isThrowing = false;
                    }
                    break;

                case EquipType.RuneSkyheim:
                    if (VRInputActions.valheim_Use.GetState(VRInputSource.RightHand) &&
                        VRInputActions.valheim_Grab.GetState(VRInputSource.Any) && timer >= timeEnd)
                    {
                        timeEnd = 2f;
                        timer = 0f;
                        attack = true;
                    }
                    var currentAnimatorClip = Player.m_localPlayer.m_animator.GetCurrentAnimatorClipInfo(0)?[0].clip;
                    if (currentAnimatorClip?.name == "spear_throw")
                    {
                        timeEnd = currentAnimatorClip.length / PatchFixedUpdate.lastSpeedUp;
                    }
                    break;
            }

            if (EquipScript.IsThrowable(__instance.GetRightItem()) && ThrowableManager.isThrowing)
            {
                secondaryAttack = true;
                ThrowableManager.isThrowing = false;
            }
        }
    }

    [HarmonyPatch(typeof(Player), nameof(Player.StartDoodadControl))]
    class SadleStartPatch
    {
        static void Postfix(Player __instance)
        {
            if (VHVRConfig.UseVrControls())
            {
                __instance.GetComponent<Reining>()?.SetReinAttach();
            }
        }
    }

    [HarmonyPatch(typeof(Sadle), nameof(Sadle.ApplyControlls))]
    class SadleControlPatch
    {
        static void Prefix(ref Vector3 lookDir, ref bool block)
        {
            if (VHVRConfig.NonVrPlayer())
            {
                return;
            }
            if (VHVRConfig.UseVrControls())
            {
                block = Reining.turnInPlace;
            }
            lookDir =
                Reining.shouldOverrideSpeedOrDirection ?
                (Vector3)Reining.targetDirection :
                VRBackend.Active.Rig.Player.hmdTransform.forward; // This makes the mounts try to follow the hmd eyedir
        }
    }

    [HarmonyPatch(typeof(Player), "Update")]
    class PlayerUpdateSadleStayPatch
    {
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            if (!VHVRConfig.UseVrControls()) {
                return instructions;
            }

            var original = new List<CodeInstruction>(instructions);
            for (int i = 0; i < original.Count; i++)
            {
                if (original[i].Calls(MountedAttackUtils.stopDoodadControlMethod))
                {
                    // Do not let the player unmount unless jumping.
                    // This prevents interactions such as range weapon attack from unmounting when riding.
                    var changed = CodeInstruction.Call(typeof(MountedAttackUtils), nameof(MountedAttackUtils.UnmountIfJumping));
                    changed.labels = original[i].labels;
                    original[i] = changed;
                }
            }
            return original;
        }
    }

    [HarmonyPatch(typeof(Player), "SetControls")]
    class PlayerSetControlsSadleStayPatch
    {
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            if (!VHVRConfig.UseVrControls()) {
                return instructions;
            }

            var original = new List<CodeInstruction>(instructions);
            for (int i = 0; i < original.Count; i++)
            {
                if (original[i].Calls(MountedAttackUtils.stopDoodadControlMethod))
                {
                    // Do not let the player unmount unless jumping.
                    // This prevents interactions such as range weapon attack from unmounting when riding.
                    var changed = CodeInstruction.Call(typeof(MountedAttackUtils), nameof(MountedAttackUtils.UnmountIfJumping));
                    changed.labels = original[i].labels;
                    original[i] = changed;
                }
            }
            return original;
        }
    }

    // Used to make stack splitting easier
    [HarmonyPatch(typeof(InventoryGui), "Awake")]
    class InventoryGui_Awake_Patch {
        static void Prefix(InventoryGui __instance)
        {
            if (VHVRConfig.NonVrPlayer())
            {
                return;
            }
            __instance.m_splitDialog.m_splitSlider.gameObject.AddComponent<SliderSelector>();
        }
    }

    [HarmonyPatch(typeof(InventoryGrid), nameof(InventoryGrid.GetHoveredElement))]
    static class InventoryGrid_GetHoveredElement_Patch
    {
        static bool Prefix(InventoryGrid __instance, ref InventoryElement __result)
        {
            if (VHVRConfig.NonVrPlayer())
            {
                return true;
            }
            // Test against the canvas camera rather than treating the cursor as a raw world point,
            // so this resolves the same element the EventSystem hovers and the tooltip patch accepts.
            var canvas = __instance.GetComponentInParent<Canvas>();
            var camera = canvas == null ? null : canvas.rootCanvas.worldCamera;
            foreach (InventoryElement element in __instance.m_elements)
            {
                if (RectTransformUtility.RectangleContainsScreenPoint(
                    element.transform as RectTransform, SoftwareCursor.simulatedMousePosition, camera))
                {
                    __result = element;
                    return false;
                }
            }
            __result = null;
            return false;
        }
    }

    class SnapTurnPatches
    {
        [HarmonyPatch(typeof(Player), nameof(Player.SetMouseLook))]
        class Player_SetMouseLook_Patch
        {

            private static readonly float MINIMUM_SNAP_SENSITIVITY = 1f;
            private static readonly float SMOOTH_SNAP_INCREMENT_TIME_DELTA = 0.01f;
            private static bool snapTriggered = false;
            private static bool isSmoothSnapping = false;

            private static float currentSmoothSnapAmount = 0f;
            private static float currentDt = 0f;
            private static int smoothSnapDirection = 1;

            static void Prefix(Player __instance, ref Vector2 mouseLook)
            {
                if (__instance != Player.m_localPlayer || !VHVRConfig.UseVrControls() || !VHVRConfig.SnapTurnEnabled())
                {
                    return;
                }

                if (snapTriggered && !isSmoothSnapping)
                {
                    if (turnInputApplied(mouseLook.x))
                    {
                        mouseLook.x = 0f;
                        return;
                    }
                    snapTriggered = false;
                }
                if (VHVRConfig.SmoothSnapTurn())
                {
                    handleSmoothSnap(ref mouseLook);
                } else
                {
                    handleImmediateSnap(ref mouseLook);
                }
            }

            static void Postfix(Player __instance, Vector2 mouseLook)
            {
                if (__instance != Player.m_localPlayer || !VHVRConfig.UseVrControls() || !__instance.IsAttached())
                {
                    return;
                }

                // The player character cannot yaw when attached so we must yaw the VR rig explicitly.
                var rotation = Quaternion.Euler(0f, mouseLook.x, 0f);
                VRPlayer.instance.transform.rotation *= rotation;
                Player_Rotation_Patch.attachmentIndependentRoomRotation *= rotation;
            }

            private static void handleSmoothSnap(ref Vector2 mouseLook)
            {
                if (!isSmoothSnapping)
                {
                    // On this update, we are not currently smooth snapping.
                    // Check if the turnInput is applied and trigger the snap if it is
                    // otherwise set turn angle to zero.
                    if (turnInputApplied(mouseLook.x))
                    {
                        isSmoothSnapping = true;
                        snapTriggered = true;
                        // reset the current smooth snapped amount/dt
                        currentSmoothSnapAmount = 0f;
                        currentDt = 0f;
                        smoothSnapDirection = (mouseLook.x > 0) ? 1 : -1;
                        // Determine how much the current update should snap by
                        float snapIncrementAmount = calculateSmoothSnapAngle(mouseLook.x);
                        currentSmoothSnapAmount += snapIncrementAmount;
                        if (Mathf.Abs(currentSmoothSnapAmount) >= VHVRConfig.GetSnapTurnAngle())
                        {
                            // Immediately hit the snap target ? Config is probably weirdly set.
                            // Handle this case anyways.
                            isSmoothSnapping = false;
                        }
                        mouseLook.x = snapIncrementAmount;
                    } else
                    {
                        snapTriggered = false;
                        mouseLook.x = 0f;
                    }
                } else
                {
                    // We are in the middle of a smooth snap
                    float snapIncrementAmount = calculateSmoothSnapAngle(mouseLook.x);
                    currentSmoothSnapAmount += snapIncrementAmount;
                    if (Mathf.Abs(currentSmoothSnapAmount) >= VHVRConfig.GetSnapTurnAngle())
                    {
                        // We've exceeded our target, so disable smooth snapping
                        isSmoothSnapping = false;
                    }
                    mouseLook.x = snapIncrementAmount;
                }
            }

            private static void handleImmediateSnap(ref Vector2 mouseLook)
            {
                if (turnInputApplied(mouseLook.x))
                {
                    // The player triggered a turn this update, so incremement
                    // by the full snap angle.
                    snapTriggered = true;
                    mouseLook.x = (mouseLook.x > 0 ? VHVRConfig.GetSnapTurnAngle() : -VHVRConfig.GetSnapTurnAngle());
                    return;
                }
                else
                {
                    snapTriggered = false;
                    mouseLook.x = 0f;
                }
            }

            private static float calculateSmoothSnapAngle(float mouseX)
            {
                float dt = Time.unscaledDeltaTime;
                currentDt += dt;
                if (currentDt < SMOOTH_SNAP_INCREMENT_TIME_DELTA)
                {
                    return 0f;
                } else
                {
                    // We've hit our deltaT target, so reset it and continue
                    // with calculating the next increment.
                    currentDt = 0f;
                }
                float finalSnapTarget = VHVRConfig.GetSnapTurnAngle() * smoothSnapDirection;
                float smoothSnapIncrement = VHVRConfig.SmoothSnapSpeed() * smoothSnapDirection;
                if (Mathf.Abs(finalSnapTarget) > Mathf.Abs(currentSmoothSnapAmount + smoothSnapIncrement))
                {
                    // We can still increment by the full "smoothSnapIncrement" and 
                    // be below our final target.
                    return smoothSnapIncrement;
                } else
                {
                    // If we increment by the full amount, we'll exceed our target, so
                    // we should only return the difference
                    return (Mathf.Abs(finalSnapTarget) - Mathf.Abs(currentSmoothSnapAmount)) * smoothSnapDirection;
                }
            }

            private static bool turnInputApplied(float angle)
            {
                return Mathf.Abs(angle) > MINIMUM_SNAP_SENSITIVITY;
            }
        }
    }
    //Add vibration to the controller when fish is biting the bait
    [HarmonyPatch(typeof(FishingFloat), "RPC_Nibble")]
    class FishGetCatch
    {
        static void Postfix(FishingFloat __instance)
        {
            if (!VRControls.mainControlsActive || !__instance || !FishingManager.instance)
            {
                return ;
            }
            FishingManager.instance.TriggerVibrateFish(__instance);
        }
    }
    // ENABLE DODGE
    [HarmonyPatch(typeof(Player), "Update")]
    class Player_UpdateDodge_Patch
    {
        public static bool wasDodging = false;
        static void Postfix(Player __instance)
        {
            if (VHVRConfig.NonVrPlayer() || __instance != Player.m_localPlayer)
            {
                return;
            }

            if (VRPlayer.vrPlayerInstance == null)
            {
                return;
            }

            if (VRPlayer.vrPlayerInstance.wasDodging)
            {
                // Give VRPlayer a chance to reset camera position and rotation after immersive dodge roll.
                return;
            }

            Vector3? dir;
            if (VRInputActions.valheim_Dodge.state)
            {
                dir = __instance.GetMoveDir();
                if (dir == Vector3.zero)
                {
                    return;
                }
            }
            else
            {
                dir = VRPlayer.gesturedLocomotionManager?.dodgeDirection;
                if (dir == null)
                {
                    return;
                }
            }

            if (__instance.m_stamina < __instance.m_dodgeStaminaUsage)
            {
                // FIXME: Mystlands probably changed this from StaminaBarNoStaminaFlash
                Hud.instance.StaminaBarEmptyFlash();
                return;
            }

            __instance.Dodge(dir.Value);

            wasDodging = true;
        }
    }

    [HarmonyPatch(typeof(Player), "UpdateDodge")]
    class UpdateDodgeVr
    {
        public static float currdodgetimer { get; private set; } = 0f;
        static Vector3 currDodgeDir;
        static bool Prefix(Player __instance, float dt, ref bool ___m_beenHitWhileDodging)
        {
            if (__instance != Player.m_localPlayer || !VHVRConfig.UseVrControls())
            {
                return true;
            }

            __instance.m_queuedDodgeTimer -= dt;
            currdodgetimer -= dt;
            bool vrDodging = false;

            if (__instance.m_queuedDodgeTimer > 0f &&
                __instance.IsOnGround() && !__instance.IsDead() && !__instance.InAttack() && !__instance.IsEncumbered() &&
                !__instance.InDodge() && !__instance.IsStaggering() &&
                !VRPlayer.vrPlayerInstance.wasDodging)
            {
                float staminaCost =
                    __instance.m_dodgeStaminaUsage * (1 + __instance.GetEquipmentDodgeStaminaModifier()) - __instance.m_dodgeStaminaUsage * __instance.GetEquipmentDodgeStaminaModifier();
                __instance.m_seman.ModifyDodgeStaminaUsage(staminaCost, ref staminaCost, true);
                staminaCost *= Mathf.Lerp(1f, 0.5f, __instance.m_skills.GetSkillFactor(Skills.SkillType.Dodge));
                if (__instance.HaveStamina(staminaCost))
                {
                    __instance.ClearActionQueue();
                    __instance.m_queuedDodgeTimer = 0f;
                    currdodgetimer = 0.8f;
                    if (VHVRConfig.ImmersiveDodgeRoll())
                    {
                        var roomPosition = VRPlayer.instance.transform.position;
                        var roomRotation = VRPlayer.instance.transform.rotation;
                        __instance.transform.rotation = Quaternion.LookRotation(__instance.m_queuedDodgeDir);
                        __instance.m_body.rotation = __instance.transform.rotation;
                        VRPlayer.instance.transform.SetPositionAndRotation(roomPosition, roomRotation);
                    }
                    currDodgeDir = __instance.transform.forward;
                    __instance.m_dodgeInvincible = vrDodging = true;
                    __instance.m_zanim.SetTrigger("dodge");
                    __instance.AddNoise(5f);
                    __instance.UseStamina(staminaCost);
                    __instance.m_dodgeEffects.Create(__instance.transform.position, Quaternion.identity, __instance.transform, 2f, -1);
                }
            }

            bool inDodge = __instance.m_animator.GetBool(Player.s_animatorTagDodge) || __instance.GetNextOrCurrentAnimHash() == Player.s_animatorTagDodge;
            bool dodgeInvincible = vrDodging || (inDodge && __instance.m_dodgeInvincible);
            if (__instance.m_dodgeInvincibleCached != dodgeInvincible)
            {
                __instance.m_nview.GetZDO().Set(ZDOVars.s_dodgeinv, dodgeInvincible);
            }
            __instance.m_dodgeInvincibleCached = dodgeInvincible;
            if (!__instance.m_inDodge)
            {
                ___m_beenHitWhileDodging = false;
            }
            __instance.m_inDodge = inDodge;
            if (currdodgetimer > 0)
            {
                __instance.m_rootMotion = (__instance.m_queuedDodgeDir.normalized / 11) - (currDodgeDir / 15);
            }
            else
            {
                Player_UpdateDodge_Patch.wasDodging = false;
            }
            return false;
        }
    }

    [HarmonyPatch(typeof(Player), nameof(Player.SetMouseLook))]
    class Player_SmoothTurnSpeed_Patch
    {
        static void Prefix(ref Vector2 mouseLook)
        {
            if (!VHVRConfig.UseVrControls() || VHVRConfig.SnapTurnEnabled())
            {
                return;
            }
            mouseLook.x *= VHVRConfig.SmoothTurnSpeed();
        }
    }
}
