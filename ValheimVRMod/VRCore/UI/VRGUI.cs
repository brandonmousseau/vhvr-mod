using ValheimVRMod.VRCore.Backends;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using ValheimVRMod.Patches;
using ValheimVRMod.Utilities;
using ValheimVRMod.Scripts;
using System.Collections.Generic;

using static ValheimVRMod.Utilities.LogUtils;
using UnityEngine.InputSystem.UI;
using UnityEngine.Rendering;
using System.Linq;

namespace ValheimVRMod.VRCore.UI
{
    /**
     * Translates the Valheim GUI into VR
     *
     * It converts the existing GUI Canvas renderMode property to 
     * WorldSpace, assigns a camera to that GUI, assigns a RenderTexture
     * to the camera, and passes that texture as the input to either
     * an OpenVR Overlay or simple Quad with texture set to the
     * output of the GUI camera. Originally this only used an Overlay,
     * but I found that there was no way to pass depth information
     * to OpenVR Overlays. This meant that inserting the VR controls/player
     * hands into the game was not going to work very well as the Overlay
     * would always be drawn on over top of them and there was no way to
     * fix it. If only playing with mouse and keyboard, Overlay is better
     * because it produces a cleaner GUI image with less flickering as the
     * camera rotates.
     *
     * However, if you want to play with the motion controllers, as explained,
     * the Overlay isn't a good option as you can't interact with the GUI. With
     * the simple Quad mesh, we can set the layer of the Quad to its own layer and
     * have a separate camera rendering only that layer with a higher depth than
     * the world (and thus it is drawn on top of everything in the world). At the
     * same time I can put the Player's hand models on their own layer and use a
     * third camera with a depth even higher than the GUI. That way the GUI
     * won't be obstructed by things in the world as the player moves around (like trees,
     * rocks, etc...) but the hands will still be drawn over top the GUI, so we can
     * use them like a laser pointer for mouse input.
     * 
     * VRGUI attaches a SoftwareCursor to the main UI Canvas to use instead of the real one.
     * This makes use of a Harmony patch to fake Unity's "Input.mousePosition" that is
     * used to retrieve the "real" hardware mouse position with the value calcualated
     * in SoftwareCursor. That allows us to control the mouse position in whatever
     * way we want without having to do anything messy with the existing user input system
     * and all the GUI interaction stuff just works out of the box.
     */
    [DefaultExecutionOrder(int.MaxValue)]
    class VRGUI : MonoBehaviour
    {
        public static Vector2 GUI_DIMENSIONS = VHVRConfig.GetUiPanelResolution();
        public static Vector2 originalResolution;
        public static bool originalFullScreen;
        public static bool isResized;
        public static readonly string MENU_GUI_CANVAS = "GUI";
        public static readonly string PASSWORD_CANVAS = "Password";
        public static readonly string HUD_GUI_CANVAS = "HUD";
        public static readonly string CURSOR_GUI_CANVAS = "UnifiedPopup";
        public static readonly string CHAT_BOX = "Chat_box";
        public static readonly string[] ADDITIONAL_GUI_CANVAS_NAMES = new string[]
        {
            "Chat",
            "Connecting",
            "EnemyHud",
            "TextViewer",
            "JoinCodeOverlay",
            "Store_Screen",
            "ClosedCaptions",
            "Inventory_screen",
            "Menu",
            "MiniMap",
            "TopLeftMessage",
            "TextInput",
            "HudMessage",
            "ConnectionPanel",
            "Tutorial",
            "BarberGui",
            "Scaled 3D Viewport"
        };
        private static readonly string OVERLAY_KEY = "VALHEIM_VR_MOD_OVERLAY";
        private static readonly string OVERLAY_NAME = "Valheim VR";
        private static readonly string UI_PANEL_NAME = "VRUIPanel";
        private static readonly Vector3 DESIRED_HAND_ATTACHED_LOCAL_POSITION = new Vector3(0f, 0.0625f, 0.125f);
        private static readonly Quaternion DESIRED_ROTATION_ON_LEFT_HAND = Quaternion.Euler(75, 270, 300);
        private static readonly Quaternion DESIRED_ROTATION_ON_RIGHT_HAND = Quaternion.Euler(75, 90, 60);
        private static readonly string HAND_PANEL_RENDER_ORIGIN_NAME = "VHVRHandPanelRenderOrigin";
        private static readonly string HAND_PANEL_PROXY_NAME = "VHVRHandPanelProxy";
        private static readonly string LASER_PROXY_NAME = "VHVRLaserProxy";
        // How far the real panel may be from its place on the hand to still count as held, see placeHandPanelProxy().
        private const float HAND_PANEL_PROXY_MAX_DISTANCE_FROM_HAND = 0.1f;
        // How far from the world origin, along any axis, the rig has to be for the panel to be drawn at the origin
        // instead, see updateUiPanelCameraAnchoring(), and how much closer it has to come back before it is not.
        private const float PANEL_ORIGIN_ANCHOR_MIN_DISTANCE = 200f;
        private const float PANEL_ORIGIN_ANCHOR_HYSTERESIS = 20f;
        // The angle difference that is acceptable for the GUI being
        // considered to be "centered"
        private static readonly float RECENTERED_TOLERANCE = 1f;
        private static Vector3 desiredSize;
        private static Vector3 desiredHandAttachedSize;
        private static Vector3 desiredOffset;
        private static bool isBuildMenuOpen
        {
            // Since Valheim 1.0 the build menu is the BuildUi component; the legacy
            // m_pieceSelectionWindow still exists but Hud.Awake() deactivates it and never brings it
            // back, so checking it here left the panel permanently unattachable.
            get { return Hud.IsPieceSelectionVisible(); }
        }

        private float OVERLAY_CURVATURE = 0.25f; /* 0f - 1f */
        private bool USING_OVERLAY = true;

        private Camera _uiPanelCamera;
        // Draws the hand attached panel near the world origin, see updateUiPanelCameraAnchoring().
        private Transform _handPanelRenderOrigin;
        private Renderer _handPanelProxy;
        // The UI panel camera while it is moved under _handPanelRenderOrigin, and its local pose under the VR
        // camera to restore afterwards.
        private Camera anchoredUiPanelCamera;
        private Vector3 uiPanelCameraLocalPosition;
        private Quaternion uiPanelCameraLocalRotation;
        private Vector3 uiPanelCameraLocalScale;
        private int lastHandPanelProxyPlacementFrame = -1;
        // Copies of the left and right laser beams drawn at the origin along with the panel, and the real beams.
        private readonly Renderer[] _laserProxies = new Renderer[2];
        private readonly Renderer[] realLasers = new Renderer[2];
        private readonly bool[] isLaserProxyShown = new bool[2];
        // What onCameraPreCull() hid from the camera being rendered, for onCameraPostRender() to show again.
        private readonly List<Renderer> hiddenFromCurrentCamera = new List<Renderer>();
        // [Graphics] MergeUiCameras: the camera (the hands camera) that draws the panel with panelCommandBuffer instead
        // of VRUICamera, else null. See onCameraPreRender().
        private Camera panelDrawingCamera;
        private CommandBuffer panelCommandBuffer;
        private const CameraEvent PANEL_DRAW_EVENT = CameraEvent.BeforeForwardOpaque;
        // Whether the panel drawn relative to the rig matched its world space draw when checked once; while false
        // it is drawn with world space matrices instead. See checkPanelInEye().
        private bool eyeOffsetsTrusted = true;
        private bool hasCheckedEyeOffsets;
        // Each eye's pose in the camera (left, right), see getEyeInCamera(), and how far from the world origin, in
        // metres, it is read afresh.
        private readonly bool[] hasEyeInCamera = new bool[2];
        private readonly Vector3[] eyeOffsetInCamera = new Vector3[2];
        private readonly Quaternion[] eyeRotationInCamera = new Quaternion[2];
        private const float EYE_IN_CAMERA_READ_RANGE = 1000f;
        private static VRGUI instance;
        // The GUI panel camera (VRUICamera) once created, else null.
        public static Camera uiPanelCamera { get { return instance != null ? instance._uiPanelCamera : null; } }
        private Camera _guiCamera;
        private List<Canvas> _guiCanvases = new List<Canvas>();
        private Canvas _cursorGuiCanvas;
        private Canvas _hudGuiCanvas;
        private Canvas _chatBox;
        private static Transform _uiPanel;
        // Whether onGuiCanvasFound() has run, which is where the GUI camera is positioned and given its
        // orthographic size. Before that it still has Unity's default size of 5, so anything laid out in
        // GUI_DIMENSIONS units would be drawn hugely magnified.
        private static bool hasConfiguredGuiCamera;
        private static bool hasCreatedOverlay;
        private Transform _uiPanelTransformLocker;
        private RenderTexture _guiTexture;
        private RenderTexture _overlayTexture;

        private VRLaserPointer _leftPointer;
        private VRLaserPointer _rightPointer;

        private VRGUI_InputModule _inputModule;
        // How far the laser pointer may drift on the panel while the trigger is held before a click becomes a drag.
        // Both have to be exceeded: the distance in metres keeps a small panel with densely packed pixels, such as
        // the one attached to the hand, from being too sensitive, and the one in pixels keeps the pointer on a large
        // panel from leaving the dead zone before it has moved further than Unity's drag threshold, past which a drag
        // starts at once and cancels the click of a button in a scroll view, e. g. a recipe in the crafting menu.
        private const float LASER_CLICK_DEAD_ZONE_METERS = 0.005f;
        private const float LASER_CLICK_DEAD_ZONE_PIXELS = 16f;
        // Where on the panel, in its local coordinates, the laser cursor was last placed. While a click is held in
        // its dead zone, this is where the trigger was pressed.
        private Vector3 cursorLocalHit;

        // Holding ScrollUp/ScrollDown scrolls one step, then keeps repeating after a short delay.
        private const float SCROLL_REPEAT_DELAY = 0.4f;
        private const float SCROLL_REPEAT_INTERVAL = 0.1f;
        private int heldScrollDirection;
        private float nextScrollRepeatTime;

        private static bool isRecentering = false;
        private bool wasMenuOpen;
        private bool movingLastFrame = false;
        private Quaternion lastVrPlayerRotation = Quaternion.identity;
        private bool showingChatBox = false;
        private bool isAttachableToHandAsInventoryOrBuildMenu;
        private bool attachedToHand;
        // Whether the panel was last detached from the hand because the SteamVR keyboard opened, and so
        // should go back on the hand once the keyboard closes.
        private bool reattachWhenKeyboardCloses;

        // Native handle to OpenVR overlay
        private ulong _overlay = VROverlay.InvalidHandle;
        private int updateTicker = 0;
        private int textureUpdateTicker = 0;

        public void Awake()
        {
            instance = this;
            USING_OVERLAY = VHVRConfig.GetUseOverlayGui();
            OVERLAY_CURVATURE = VHVRConfig.GetOverlayCurvature();
            _inputModule = EventSystem.current.gameObject.AddComponent<VRGUI_InputModule>();
            UpdateUIPanelSize();
        }

        public void OnEnable()
        {
            Camera.onPreCull += onCameraPreCull;
            Camera.onPreRender += onCameraPreRender;
            Camera.onPostRender += onCameraPostRender;
            creatGuiCamera();
            if (USING_OVERLAY)
            {
                createOverlay();
            }
        }

        // The frame the panel was last placed in the render phase, see OnRenderObject().
        private int lastPanelRenderFrame = -1;

        public void OnRenderObject()
        {
            if (ensureGuiCanvas() && !USING_OVERLAY)
            {
                // Placing the panel gives the same pose after every camera render of a frame, except while it is
                // recentering, which steps towards its target by the frame time on each call, so its speed as seen
                // depends on that number of calls: that keeps running after every render, as before.
                if (!isRecentering && !RenderPhase.ShouldRun(ref lastPanelRenderFrame))
                {
                    countTextureUpdate();
                    return;
                }
                updateUiPanel();
                maybeInitializePointers();
            }
        }

        public void FixedUpdate()
        {
            if (!ensureGuiCanvas())
            {
                return;
            }

            bool wasShowingChatBox = showingChatBox;
            showingChatBox = _chatBox != null && _chatBox.isActiveAndEnabled;
            if (!wasShowingChatBox && showingChatBox)
            {
                _chatBox.worldCamera = _guiCamera;
                _chatBox.renderMode = RenderMode.WorldSpace;
                _chatBox.GetComponent<RectTransform>().anchoredPosition = new Vector2(GUI_DIMENSIONS.x / 2, GUI_DIMENSIONS.y / 2);
            }

            if (++updateTicker >= 16)
            {
                GUI_DIMENSIONS = VHVRConfig.GetUiPanelResolution();
                foreach (Canvas guiCanvas in _guiCanvases)
                {
                    if (guiCanvas == null)
                    {
                        // GUI canvases must have changed, clear them to force finding them again.
                        _guiCanvases.Clear();
                        return;
                    }
                    if (guiCanvas.name == PASSWORD_CANVAS)
                    {
                        guiCanvas.GetComponent<RectTransform>().anchoredPosition = new Vector2(GUI_DIMENSIONS.x / 2, GUI_DIMENSIONS.y / 2);
                        continue;
                    }
                    guiCanvas.GetComponent<RectTransform>().SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal, GUI_DIMENSIONS.x);
                    guiCanvas.GetComponent<RectTransform>().SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, GUI_DIMENSIONS.y);
                }

            }
            CrosshairManager.instance.maybeReparentCrosshair();
            if (VHVRConfig.ShowRepairHammer() && RepairModePositionIndicator.instance != null)
            {
                RepairModePositionIndicator.instance.Update();
            }

            if (updateTicker < 16)
            {
                return;
            }
            updateTicker = 0;

            maybeTriggerGuiRecenter();
            if (USING_OVERLAY)
            {
                checkAndSetCurvatureUpdates();
                updateOverlay();
            }
        }

        public void Update()
        {
            disableVanillaInputSystemUiInputModule();
            if (VHVRConfig.UseVrControls() && VRInputActions.valheim_ToggleMenu.GetStateDown(VRInputSource.Any))
            {
                ModConfigurationManagerBridge.CloseWindow();
            }
            if (VHVRConfig.UseVrControls())
            {
                if (attachedToHand)
                {
                    UpdateMouseButtonsFromLaserPointer();
                }
                UpdateScrollFromLaserPointer();
                return;
            }
            bool leftButtonPressed = Input.GetMouseButton(0);
            bool rightButtonPressed = Input.GetMouseButton(1);
            bool middleButtonPressed = Input.GetMouseButton(2);
            _inputModule.UpdateButtonStates(leftButtonPressed, rightButtonPressed, middleButtonPressed);
            _inputModule.UpdateScroll(Input.mouseScrollDelta);
        }

        public static void UpdateUIPanelSize()
        {
            GUI_DIMENSIONS = VHVRConfig.GetUiPanelResolution();
            var ratio = GUI_DIMENSIONS.x / GUI_DIMENSIONS.y;
            desiredSize.x = VHVRConfig.GetUiPanelSize() * ratio;
            desiredSize.y = VHVRConfig.GetUiPanelSize();
            desiredSize.z = 0.00001f;
            desiredHandAttachedSize.x = 0.375f * ratio;
            desiredHandAttachedSize.y = 0.375f;
            desiredHandAttachedSize.z = 0.00001f;
            desiredOffset.y = VHVRConfig.GetUiPanelVerticalOffset();
            desiredOffset.z = VHVRConfig.GetUiPanelDistance();
        }

        // The Input system was replaced and it is incompabible. We now rely on inserting mouse controls
        // via the StandaloneInputModule. So we'll disable this one to avoid conflicts (e.g. double
        // mouse cursors interacting with UI).
        private void disableVanillaInputSystemUiInputModule()
        {
            if (EventSystem.current?.gameObject == null)
            {
                return;
            }

            var inputUiModule = EventSystem.current.GetComponent<InputSystemUIInputModule>();

            if (inputUiModule == null)
            {
                return;
            }

            inputUiModule.enabled = true;

            if (!VHVRConfig.UseVrControls())
            {
                // Mouse input is already fed to VRGUI_InputModule at the simulated cursor position, but
                // the vanilla module would also handle it at the hardware cursor position, which is locked
                // to the screen center. That hits whatever happens to be there, e.g. clicks land on the
                // inventory's drop outside area, so an item picked up from the inventory would immediately
                // get dropped, and hovering highlights a second, unrelated inventory slot.
                // Assigned every frame since the game may reassign the module's actions.
                inputUiModule.point = null;
                inputUiModule.scrollWheel = null;
                inputUiModule.leftClick = null;
                inputUiModule.rightClick = null;
                inputUiModule.middleClick = null;
            }
        }

        public void LateUpdate()
        {
            // Needs to go into LateUpdate to ensure it runs after VRIK calculations
            // since the model HumanBodyBones are being referenced
            VRHud.instance.Update();
            updateUiPanelCameraAnchoring();
        }

        public void OnDisable()
        {
            Camera.onPreCull -= onCameraPreCull;
            Camera.onPreRender -= onCameraPreRender;
            Camera.onPostRender -= onCameraPostRender;
            showHiddenRenderers();
            setUiPanelCameraAnchored(false);
            setPanelDrawingCamera(null);
            destroyOverlay();
        }

        private void tryToggleInventory()
        {
            if (!canToggleInventory())
            {
                return;
            }

            if (InventoryGui.IsVisible())
            {
                InventoryGui.instance.Hide();
                return;
            }

            InventoryGui.instance.Show(null);
        }

        private bool canToggleInventory()
        {
            if (Chat.instance != null && Chat.instance.HasFocus())
            {
                return false;
            }

            if (global::Console.IsVisible() ||
                Player.m_localPlayer == null ||
                Player.m_localPlayer.InCutscene() ||
                GameCamera.InFreeFly() ||
                Minimap.IsOpen() ||
                Menu.IsVisible())
            {
                return false;
            }

            if (TextViewer.instance && TextViewer.instance.IsVisible())
            {
                return false;
            }

            // TODO: also check this.m_craftTimer < 0f

            return true;
        }

        private void checkAndSetCurvatureUpdates()
        {
            if (Input.GetKeyDown(KeyCode.Minus))
            {
                OVERLAY_CURVATURE -= 0.01f;
            }
            if (Input.GetKeyDown(KeyCode.Equals))
            {
                OVERLAY_CURVATURE += 0.01f;
            }
            OVERLAY_CURVATURE = Mathf.Clamp(OVERLAY_CURVATURE, 0f, 1f);
            VHVRConfig.UpdateOverlayCurvature(OVERLAY_CURVATURE);
        }

        private void updateUiPanel()
        {
            if (!ensureUIPanel())
            {
                return;
            }
            if (_uiPanelCamera == null)
            {
                createUiPanelCamera();
            }
            updateUiPanelScaleAndPosition();
            // Here, where the panel has just been placed, rather than when a laser pointer reports hitting it: that
            // is in Update, where the panel still is where the previous frame left it while the pointer has already
            // moved with the player, so the cursor would be off by the travel in between.
            UpdateCursorPosition();
            countTextureUpdate();
        }

        // Puts the GUI texture back on the panel every 128 calls of OnRenderObject, also those that skip placing it.
        private void countTextureUpdate()
        {
            if (_uiPanel != null && _guiCanvases.Count > 0 && _guiTexture != null && ++textureUpdateTicker > 128)
            {
                textureUpdateTicker = 0;
                _uiPanel.GetComponent<Renderer>().material.mainTexture = _guiTexture;
            }
        }

        private void updateUiPanelScaleAndPosition()
        {
            if (BarberMirror.IsActive)
            {
                if (attachedToHand)
                {
                    // E. g. the inventory was opened on the hand right before sitting down.
                    detachPanelFromHand(resetSize: true);
                }
                BarberMirror.GetGuiPose(
                    desiredOffset, VRPlayer.instance.transform.position, VRPlayer.instance.transform.up,
                    out Vector3 position, out Quaternion rotation);
                _uiPanel.SetPositionAndRotation(position, rotation);
                _uiPanel.transform.localScale = desiredSize;
                return;
            }

            if (!useDynamicallyPositionedGui())
            {
                _uiPanel.rotation = VRPlayer.instance.transform.rotation;
                _uiPanel.position = VRPlayer.instance.transform.TransformPoint(desiredOffset);
                _uiPanel.transform.localScale = desiredSize;
                return;
            }

            bool wasAttachableUI = isAttachableToHandAsInventoryOrBuildMenu;
            // Nothing goes on the hands while the HUD is the legacy one, whatever the settings say.
            bool allowsHandAttachment = !VRHud.UsesLegacyHud();
            bool attachableToHandAsInventory =
                allowsHandAttachment && InventoryGui.IsVisible() && VHVRConfig.AttachInventoryToHand();
            bool attachableToHandAsBuildMenu =
                allowsHandAttachment && isBuildMenuOpen && VHVRConfig.AttachBuildMenuToHand();
            isAttachableToHandAsInventoryOrBuildMenu = attachableToHandAsInventory || attachableToHandAsBuildMenu;
            if (!isAttachableToHandAsInventoryOrBuildMenu)
            {
                reattachWhenKeyboardCloses = false;
            }
            if (attachedToHand)
            {
                if (shouldInstantlyDetachPanelFromHand())
                {
                    // Instantly reset UI to normal position
                    detachPanelFromHand(resetSize: true);
                    reattachWhenKeyboardCloses = InputManager.keyboardActive;
                }
                else if (!isAttachableToHandAsInventoryOrBuildMenu)
                {
                    // Smoothly move UI to normal position
                    detachPanelFromHand(resetSize: false);
                }
            }
            else if ((!wasAttachableUI || reattachWhenKeyboardCloses) && isAttachableToHandAsInventoryOrBuildMenu && !shouldInstantlyDetachPanelFromHand())
            {
                attachPanelToHand();
            }

            bool isMenuOpen = menuIsOpen();
            bool menuJustOpened = isMenuOpen && !wasMenuOpen;
            wasMenuOpen = isMenuOpen;
            if (menuJustOpened && !attachedToHand && !Player.m_localPlayer.IsAttachedToShip())
            {
                // A menu opens in front of where the player is looking, instead of wherever the GUI last settled.
                // Placed at once rather than by recentering, which moves gradually and which locking the GUI while
                // a menu is open cancels.
                var menuDirection = getTargetGuiDirection();
                if (menuDirection != Vector3.zero)
                {
                    var menuRotation = Quaternion.LookRotation(menuDirection, VRPlayer.instance.transform.up);
                    _uiPanel.SetPositionAndRotation(
                        Player.m_localPlayer.transform.position + menuRotation * desiredOffset, menuRotation);
                    _uiPanel.transform.localScale = desiredSize;
                    _uiPanelTransformLocker.SetPositionAndRotation(_uiPanel.position, _uiPanel.rotation);
                    lastVrPlayerRotation = VRPlayer.instance.transform.rotation;
                    isRecentering = false;
                }
            }

            if (shouldLockDynamicGuiPosition())
            {
                // Restore the locked position and rotation of GUI's relative to the VR camera rig.
                _uiPanel.SetPositionAndRotation(_uiPanelTransformLocker.position, _uiPanelTransformLocker.rotation);
                isRecentering = false;
                return;
            }

            var localPlayer = Player.m_localPlayer;

            if (localPlayer.IsAttachedToShip())
            {
                // Always lock the UI to the forward direction of ship when sailing.
                Vector3 shipForward = Player.m_localPlayer.m_attachPoint.forward;
                Vector3 roomUp = VRPlayer.instance.transform.up;
                Vector3 forwardDirection = Vector3.ProjectOnPlane(shipForward, roomUp).normalized;
                _uiPanel.rotation = Quaternion.LookRotation(forwardDirection, roomUp);
                _uiPanel.position = VRPlayer.instance.transform.position + _uiPanel.rotation * desiredOffset;
                return;
            }

            if (attachedToHand)
            {
                UpdateHandAttachedTransform();
                return;
            }

            // Record the GUI's transform in case it will be locked in that position and rotation.
            _uiPanelTransformLocker.SetPositionAndRotation(_uiPanel.position, _uiPanel.rotation);
            var currentDirection = getCurrentGuiDirection();
            if (isRecentering)
            {
                // We are currently recentering, so calculate a new rotation a step towards the targe rotation
                // and set the GUI position using that rotation. If the new rotation is close enough to
                // the target rotation, then stop recentering for the next frame.
                var targetDirection = getTargetGuiDirection();
                var angularRecenterStep = VHVRConfig.GuiRecenterSpeed() * Mathf.Deg2Rad * Time.unscaledDeltaTime;

                bool smoothenRotationOnly = (desiredSize.x - _uiPanel.transform.localScale.x < 0.0625f);
                if (smoothenRotationOnly)
                {
                    var stepDirection = Vector3.Slerp(currentDirection, targetDirection, angularRecenterStep);
                    var stepRotation = Quaternion.LookRotation(stepDirection, VRPlayer.instance.transform.up);
                    _uiPanel.rotation = stepRotation;
                    // If we are not smooth transitioning the scale, avoid smooth transitioning the position
                    // so that the distance of the panel stays stable
                    _uiPanel.position = localPlayer.transform.position + stepRotation * desiredOffset;
                    _uiPanel.transform.localScale = desiredSize;
                }
                else
                {
                    var targetRotation =
                        Quaternion.LookRotation(targetDirection, VRPlayer.instance.transform.up);
                    _uiPanel.rotation =
                        Quaternion.Lerp(_uiPanel.transform.rotation, targetRotation, angularRecenterStep);
                    // If we are smooth transitioning the scale, we might as well smooth transition the position                    {
                    _uiPanel.position =
                        Vector3.MoveTowards(
                            _uiPanel.position,
                            localPlayer.transform.position + targetRotation * desiredOffset,
                            Time.unscaledDeltaTime);
                    _uiPanel.transform.localScale =
                        Vector3.MoveTowards(
                            _uiPanel.transform.localScale, desiredSize, Time.unscaledDeltaTime * 2);
                }

                lastVrPlayerRotation = VRPlayer.instance.transform.rotation;
                maybeResetIsRecentering(currentDirection, targetDirection);
            }
            else
            {
                // We are not recentering, so keep the GUI in front of the player. Need to account for
                // any rotation of the VRPlayer instance caused by mouse or joystick input since the last frame.
                float rotationDelta =
                    VRPlayer.instance.transform.rotation.eulerAngles.y - lastVrPlayerRotation.eulerAngles.y;
                lastVrPlayerRotation = VRPlayer.instance.transform.rotation;
                var newRotation = Quaternion.LookRotation(currentDirection, VRPlayer.instance.transform.up);
                newRotation *= Quaternion.AngleAxis(rotationDelta, Vector3.up);
                _uiPanel.rotation = newRotation;
                _uiPanel.position = localPlayer.transform.position + newRotation * desiredOffset;
                _uiPanel.transform.localScale = desiredSize;
            }

        }

        private bool shouldLockDynamicGuiPosition()
        {
            return VHVRConfig.LockGuiWhileMenuOpen() && menuIsOpen() && !attachedToHand && !Player.m_localPlayer.IsAttachedToShip(); 
        }

        private bool menuIsOpen()
        {
            return StoreGui.IsVisible() || InventoryGui.IsVisible() || Menu.IsVisible() || Minimap.IsOpen();
        }

        private bool shouldInstantlyDetachPanelFromHand()
        {
            if (InputManager.keyboardActive)
            {
                // The SteamVR keyboard takes input focus, leaving the hands untracked and VRIK disabled until it
                // closes, so a hand-attached panel would be stuck at hand size wherever the hand was last seen.
                return true;
            }

            if (Minimap.instance != null && Minimap.instance.m_mode == Minimap.MapMode.Large)
            {
                return true;
            }

            if (!VHVRConfig.AttachInventoryToHand() && InventoryGui.IsVisible())
            {
                return true;
            }

            if (VRHud.UsesLegacyHud())
            {
                return true;
            }

            return InventoryGui.instance == null ||
                !VHVRConfig.UseVrControls() ||
                InventoryGui.instance.IsContainerOpen() ||
                Player.m_localPlayer == null ||
                Player.m_localPlayer.m_inCraftingStation ||
                Player.m_localPlayer.IsAttachedToShip();
        }

        private void attachPanelToHand()
        {
            attachedToHand = true;
            reattachWhenKeyboardCloses = false;
            _uiPanel.transform.localScale = desiredHandAttachedSize;
            // if (VHVRConfig.LeftHanded())
            // {
            //     _uiPanel.transform.parent = VRPlayer.rightHand.transform;
            //     _uiPanel.transform.localRotation = DESIRED_ROTATION_ON_RIGHT_HAND;
            // }
            // else
            // {
            //     _uiPanel.transform.parent = VRPlayer.leftHand.transform;
            //     _uiPanel.transform.localRotation = DESIRED_ROTATION_ON_LEFT_HAND;
            // }
            //_uiPanel.localPosition = DESIRED_HAND_ATTACHED_LOCAL_POSITION;
            //_uiPanel.gameObject.layer = LayerUtils.getUiPanelLayer();
        }

        private void detachPanelFromHand(bool resetSize)
        {
            attachedToHand = false;
            if (resetSize)
            {
                _uiPanel.transform.localScale = desiredSize;
            }
            //_uiPanel.transform.parent = null;
            //_uiPanel.gameObject.layer = LayerUtils.getUiPanelLayer();
            triggerGuiRecenter();
        }

        private bool ensureUIPanel()
        {
            if (_uiPanel != null && _uiPanelTransformLocker != null)
            {
                return true;
            }
            var vrCam = CameraUtils.getCamera(CameraUtils.VR_CAMERA);
            if (VRPlayer.instance == null || _guiTexture == null 
                || vrCam == null || vrCam.gameObject == null || vrCam.transform.parent == null)
            {
                return false;
            }

            createUiPanelCamera();

            if (_uiPanel == null)
            {
                _uiPanel = GameObject.CreatePrimitive(PrimitiveType.Quad).transform;
                _uiPanel.name = UI_PANEL_NAME;
                _uiPanel.gameObject.layer = LayerUtils.getUiPanelLayer();
                Material mat = VRAssetManager.GetAsset<Material>("vr_panel_unlit");
                _uiPanel.GetComponent<Renderer>().material = mat;
                _uiPanel.GetComponent<Renderer>().material.mainTexture = _guiTexture;
                _uiPanel.GetComponent<MeshCollider>().convex = true;
                _uiPanel.GetComponent<MeshCollider>().isTrigger = true;
            }

            if (_uiPanelTransformLocker == null)
            {
                _uiPanelTransformLocker = new GameObject().transform;
                // The locker should move with the vr camera rig in case we need to use it to lock the UI panel in place.
                _uiPanelTransformLocker.SetParent(vrCam.transform.parent, false);
            }

            return _uiPanel != null && _uiPanelTransformLocker != null;
        }

        private void maybeInitializePointers()
        {
            if (VRPlayer.instance == null)
            {
                return;
            }
            if (_leftPointer == null)
            {
                _leftPointer = VRPlayer.leftPointer;
                if (_leftPointer != null)
                {
                    _leftPointer.PointerTracking += OnPointerTrackingLeftHand;
                }
            }
            if (_rightPointer == null)
            {
                _rightPointer = VRPlayer.rightPointer;
                if (_rightPointer != null)
                {
                    _rightPointer.PointerTracking += OnPointerTracking;
                }
            }
        }

        private void createUiPanelCamera()
        {
            var vrCam = CameraUtils.getCamera(CameraUtils.VR_CAMERA);
            if(vrCam == null || vrCam.gameObject == null)
            {
                return;
            }
            GameObject uiPanelCameraObj = new GameObject(CameraUtils.VR_UI_CAMERA);
            _uiPanelCamera = uiPanelCameraObj.AddComponent<Camera>();
            _uiPanelCamera.CopyFrom(CameraUtils.getCamera(CameraUtils.VR_CAMERA));
            // CopyFrom carries over the eye views that EyeSeparationScaler may have set on the VR camera, and they
            // would stay frozen here since nothing updates them on this camera.
            _uiPanelCamera.ResetStereoViewMatrices();
            _uiPanelCamera.depth = _guiCamera.depth;
            _uiPanelCamera.clearFlags = CameraClearFlags.Depth;
            _uiPanelCamera.renderingPath = RenderingPath.Forward;
            _uiPanelCamera.cullingMask = LayerUtils.UI_PANEL_LAYER_MASK;
            _uiPanelCamera.transform.SetParent(vrCam.transform);
        }


        public void OnPointerTrackingLeftHand(object p, VRPointerEventArgs e)
        {
            // When the UI panel is attached to hand, improve responsiveness by updating cursor location
            // even if the raycast hits something other than UI panel
            if (!isUiPanel(e.target)) // && !(attachedToHand && e.distance < 1))
            {
                return;
            }

            // A panel that is not held in the hand still is where the previous frame left it, its cursor is
            // updated once it has been placed for this frame instead, see updateUiPanel().
            if (attachedToHand)
            {
                // TODO: consider parenting _uiPanel to hand when inventory is open
                UpdateHandAttachedTransform();
                UpdateCursorPosition();
            }
            UpdateMouseButtonsFromLaserPointer();
        }

        public void OnPointerTracking(object p, VRPointerEventArgs e)
        {
            if (!_leftPointer.pointerIsActive() && !_rightPointer.pointerIsActive())
            {
                // Updating button states are expensive and only needs to be done when the user is using a laser pointer.
                return;
            }

            // When the UI panel is attached to hand, improve responsiveness by updating cursor location
            // even if the raycast hits something other than UI panel
            if (!isUiPanel(e.target) && !(attachedToHand && e.distance < 1))
            {
                return;
            }

            // A panel that is not held in the hand still is where the previous frame left it, its cursor is
            // updated once it has been placed for this frame instead, see updateUiPanel().
            if (attachedToHand)
            {
                // TODO: consider parenting _uiPanel to hand when inventory is open
                UpdateHandAttachedTransform();
                UpdateCursorPosition();
            }

            _inputModule.UpdateButtonStates(e.buttonStateLeft, e.buttonStateRight, false);
        }

        private void UpdateCursorPosition()
        {
            // The pointers may not be there yet: the panel is placed from the first frame on, before the hands are.
            if (_leftPointer == null || _rightPointer == null || VRPlayer.activePointer == null ||
                (!_leftPointer.pointerIsActive() && !_rightPointer.pointerIsActive()))
            {
                return;
            }

            if (!tryGetPreciseRayInHeldPanel(VRPlayer.activePointer, out Vector3 localStart, out Vector3 localDir))
            {
                // The ray is taken off the pointer as it is right now, rather than as the pointer's last Update left
                // it: this is called right after the panel is placed, and the two only line up while the player is
                // moving, e.g. sliding on ice, if they are from the same instant.
                GameObject holder = VRPlayer.activePointer.holder;
                Vector3 rayStart =
                    holder != null ? holder.transform.position : VRPlayer.activePointer.rayStartingPosition;
                Vector3 rayForward =
                    holder != null ? holder.transform.forward : VRPlayer.activePointer.rayDirection * Vector3.forward;
                localDir = _uiPanel.InverseTransformVector(rayForward);
                localStart = _uiPanel.InverseTransformPoint(rayStart);
            }
            // This is more precise than using raycast hit position especially when the player is moving fast
            var correctedLocalHit = localStart - localDir * (localStart.z / localDir.z);
            if (!attachedToHand &&
                (localStart.z * localDir.z >= 0 ||
                    Mathf.Abs(correctedLocalHit.x) > 0.5f || Mathf.Abs(correctedLocalHit.y) > 0.5f))
            {
                // Pointing away from the panel or past its edge, the cursor stays where it last was on it.
                return;
            }

            if (_inputModule.inLaserClickDeadZone)
            {
                // Pulling or releasing the trigger tilts the controller, which would otherwise carry the cursor off
                // the button that was pressed, or far enough to start dragging the scroll view it sits in, and
                // either way lose the click. So the cursor stays where the press was until the ray has clearly
                // moved away on purpose.
                float drift = _uiPanel.TransformVector(correctedLocalHit - cursorLocalHit).magnitude;
                float pixelDrift =
                    Vector2.Distance(
                        convertLocalUiPanelCoordinatesToCursorCoordinates(correctedLocalHit),
                        convertLocalUiPanelCoordinatesToCursorCoordinates(cursorLocalHit));
                if (drift <= LASER_CLICK_DEAD_ZONE_METERS || pixelDrift <= LASER_CLICK_DEAD_ZONE_PIXELS)
                {
                    return;
                }
                _inputModule.LeaveLaserClickDeadZone();
            }

            cursorLocalHit = correctedLocalHit;
            SoftwareCursor.simulatedMousePosition = convertLocalUiPanelCoordinatesToCursorCoordinates(correctedLocalHit);
        }

        private void UpdateMouseButtonsFromLaserPointer()
        {
            if (_leftPointer.pointerIsActive())
            {
                UpdateMouseButtonsFromLaserPointer(VRInputSource.LeftHand);
            }
            if (_rightPointer.pointerIsActive())
            {
                UpdateMouseButtonsFromLaserPointer(VRInputSource.RightHand);
            }
        }

        private void UpdateMouseButtonsFromLaserPointer(VRInputSource hand)
        {
            // The laser pointers have no middle button of their own, UpdateButtonStates adds the MiddleClick chord.
            _inputModule.UpdateButtonStates(
                LaserPointerChords.leftClickAction.GetState(hand),
                VRInputActions.valheim_RightClick.GetState(hand),
                false);
        }

        // Scrolls whatever is under the simulated cursor, e.g. the recipe list or a container, from the
        // ContextScroll trackpad of a hand whose laser pointer is active (index, holographic) and from the
        // ScrollUp/ScrollDown buttons (right grip + right stick on touch controllers). Called once per frame.
        private void UpdateScrollFromLaserPointer()
        {
            if (_leftPointer == null || _rightPointer == null ||
                (!_leftPointer.pointerIsActive() && !_rightPointer.pointerIsActive()))
            {
                heldScrollDirection = 0;
                return;
            }

            float steps = GetScrollButtonSteps();
            if (_leftPointer.pointerIsActive())
            {
                steps += VRInputActions.valheim_ContextScroll.GetAxis(VRInputSource.LeftHand).y;
            }
            if (_rightPointer.pointerIsActive())
            {
                steps += VRInputActions.valheim_ContextScroll.GetAxis(VRInputSource.RightHand).y;
            }
            _inputModule.ScrollBySteps(steps);
        }

        // The steps to scroll this frame from the ScrollUp/ScrollDown buttons: one when pressed, then one every
        // SCROLL_REPEAT_INTERVAL while held. Only read while the inventory (which includes crafting and containers)
        // or the build menu is open, since the same buttons zoom the minimap elsewhere.
        private float GetScrollButtonSteps()
        {
            int direction = 0;
            if (InventoryGui.IsVisible() || Hud.IsPieceSelectionVisible())
            {
                direction = VRControls.instance.getScrollButtonDirection();
            }

            if (direction == 0)
            {
                heldScrollDirection = 0;
                return 0;
            }
            if (direction != heldScrollDirection)
            {
                heldScrollDirection = direction;
                nextScrollRepeatTime = Time.unscaledTime + SCROLL_REPEAT_DELAY;
                return direction;
            }
            if (Time.unscaledTime < nextScrollRepeatTime)
            {
                return 0;
            }
            nextScrollRepeatTime = Time.unscaledTime + SCROLL_REPEAT_INTERVAL;
            return direction;
        }

        // Selects the item under the pointer in the player's or the open container's inventory with the given
        // modifier, as vanilla does for modified clicks: Move moves the item between the inventory and the open
        // container, or drops it when no container is open, and Split opens the split dialog for a stack. Called
        // by LaserPointerChords for the DiscardItem/SplitStack chords, which resolve to this the same way a plain
        // click resolves to whatever InventoryGrid.GetHoveredElement() (also laser-pointer-aware, see
        // ControlPatches) says the pointer is over.
        public static void SelectHoveredInventoryItem(InventoryGrid.Modifier modifier)
        {
            InventoryGui inventoryGui = InventoryGui.instance;
            if (!InventoryGui.IsVisible() || inventoryGui == null || inventoryGui.m_dragGo != null)
            {
                return;
            }
            foreach (InventoryGrid grid in new InventoryGrid[] { inventoryGui.m_playerGrid, inventoryGui.m_containerGrid })
            {
                if (grid == null || !grid.isActiveAndEnabled || grid.GetInventory() == null)
                {
                    continue;
                }
                InventoryElement element = grid.GetHoveredElement();
                if (element == null)
                {
                    continue;
                }
                Vector2i position = grid.GetElementPos(element);
                ItemDrop.ItemData item = grid.GetInventory().GetItemAt(position.x, position.y);
                if (item != null)
                {
                    inventoryGui.OnSelectedItem(grid, item, position, modifier);
                }
                return;
            }
        }

        private void UpdateHandAttachedTransform()
        {
            if (!attachedToHand)
            {
                return;
            }

            Transform hand = getPanelHoldingHand().transform;
            _uiPanel.SetPositionAndRotation(
                hand.TransformPoint(DESIRED_HAND_ATTACHED_LOCAL_POSITION),
                hand.rotation * getPanelRotationOnHand());
        }

        // Use off-hand (non-dominant hand) to hold the inventory panel
        private static VRHand getPanelHoldingHand()
        {
            return VHVRConfig.LeftHanded() ? VRPlayer.rightHand : VRPlayer.leftHand;
        }

        private static Quaternion getPanelRotationOnHand()
        {
            return VHVRConfig.LeftHanded() ? DESIRED_ROTATION_ON_RIGHT_HAND : DESIRED_ROTATION_ON_LEFT_HAND;
        }

        // Far from the world origin, e. g. at the edge of the world some 10 km out, world space positions are only
        // precise to about a millimeter. A panel held 30 cm from the eyes visibly shakes from that, as the panel,
        // the camera and the panel's vertices on the GPU all snap to that grid independently, and no amount of
        // precision in local coordinates helps since everything is drawn through world space. So while far from the
        // origin, the UI panel camera and a copy of the panel are moved under a stand-in for the VR camera rig at
        // the world origin, at their poses relative to the rig. For the panel held in the hand, those are small and
        // keep their full precision. A panel placed some other way is further away, where the error it keeps from
        // its world space pose does not show. The real panel stays where it is, for the laser pointers to hit and
        // for the flat screen cameras to show.
        //
        // The UI panel camera is only ever reparented here, between frames, and no camera is ever added, enabled
        // or disabled for this: doing that to an XR camera while the cameras are rendering can leave another
        // camera with the headset's eye projection, flipping the whole view upside down.
        private void updateUiPanelCameraAnchoring()
        {
            Camera vrCam = VRPlayer.vrCam;
            Transform rig = vrCam == null ? null : vrCam.transform.parent;
            if (anchoredUiPanelCamera != null && anchoredUiPanelCamera != _uiPanelCamera)
            {
                // The UI panel camera was replaced, the old one is not to be restored any more.
                anchoredUiPanelCamera = null;
            }

            // Some leeway before going back, so that it does not keep switching around the boundary.
            float minDistance = anchoredUiPanelCamera != null ?
                PANEL_ORIGIN_ANCHOR_MIN_DISTANCE - PANEL_ORIGIN_ANCHOR_HYSTERESIS : PANEL_ORIGIN_ANCHOR_MIN_DISTANCE;
            // The settings for the camera locked HUD use the UI panel camera's transform as their reference.
            // Not while the panel is drawn by the merged UI camera, which draws it relative to the rig anyway.
            bool anchor =
                !USING_OVERLAY && !SettingCallback.configRunning && panelDrawingCamera == null &&
                _uiPanel != null && _uiPanelCamera != null && rig != null &&
                getMaxAbsCoordinate(rig.position) > minDistance &&
                tryGetPoseInAncestor(vrCam.transform, rig, out _, out _, out _) &&
                ensureHandPanelRenderer();
            setUiPanelCameraAnchored(anchor);
        }

        private void setUiPanelCameraAnchored(bool anchor)
        {
            if (anchor == (anchoredUiPanelCamera != null) || _uiPanelCamera == null)
            {
                return;
            }

            Camera vrCam = VRPlayer.vrCam;
            Transform cameraTransform = _uiPanelCamera.transform;
            if (anchor)
            {
                anchoredUiPanelCamera = _uiPanelCamera;
                uiPanelCameraLocalPosition = cameraTransform.localPosition;
                uiPanelCameraLocalRotation = cameraTransform.localRotation;
                uiPanelCameraLocalScale = cameraTransform.localScale;
                cameraTransform.SetParent(_handPanelRenderOrigin, false);
                cameraTransform.localScale = Vector3.one;
                placeHandPanelProxy();
            }
            else
            {
                anchoredUiPanelCamera = null;
                cameraTransform.SetParent(vrCam == null ? null : vrCam.transform, false);
                cameraTransform.localPosition = uiPanelCameraLocalPosition;
                cameraTransform.localRotation = uiPanelCameraLocalRotation;
                cameraTransform.localScale = uiPanelCameraLocalScale;
            }
        }

        // Moves the UI panel camera and the copy of the panel under the origin stand-in to where the VR camera and
        // the real panel are in the rig. Called once a frame before the cameras render, when the head and hand
        // poses for the frame are final, as well as right after anchoring.
        private void placeHandPanelProxy()
        {
            lastHandPanelProxyPlacementFrame = Time.frameCount;
            Camera vrCam = VRPlayer.vrCam;
            if (anchoredUiPanelCamera == null || _uiPanel == null || _handPanelRenderOrigin == null ||
                _handPanelProxy == null || vrCam == null || vrCam.transform.parent == null)
            {
                return;
            }
            Transform rig = vrCam.transform.parent;
            if (!tryGetPoseInAncestor(vrCam.transform, rig, out Vector3 cameraPosition, out Quaternion cameraRotation, out _))
            {
                return;
            }

            Vector3 rigScale = rig.lossyScale;
            _handPanelRenderOrigin.SetPositionAndRotation(Vector3.zero, rig.rotation);
            _handPanelRenderOrigin.localScale = rigScale;
            anchoredUiPanelCamera.transform.localPosition = cameraPosition;
            anchoredUiPanelCamera.transform.localRotation = cameraRotation;

            Transform proxy = _handPanelProxy.transform;
            if (tryGetHeldPanelPoseInRig(rig, out Vector3 heldPanelPosition, out Quaternion heldPanelRotation))
            {
                proxy.localPosition = heldPanelPosition;
                proxy.localRotation = heldPanelRotation;
            }
            else
            {
                // Wherever the real panel is instead, only as precise as its world space pose.
                proxy.localPosition = rig.InverseTransformPoint(_uiPanel.position);
                proxy.localRotation = Quaternion.Inverse(rig.rotation) * _uiPanel.rotation;
            }
            // The real panel has no parent, so its local scale is its world scale.
            Vector3 panelScale = _uiPanel.localScale;
            proxy.localScale = new Vector3(panelScale.x / rigScale.x, panelScale.y / rigScale.y, panelScale.z / rigScale.z);
            Renderer panelRenderer = _uiPanel.GetComponent<Renderer>();
            if (panelRenderer != null)
            {
                _handPanelProxy.sharedMaterial = panelRenderer.sharedMaterial;
            }

            placeLaserProxy(0, VRPlayer.leftPointer, rig);
            placeLaserProxy(1, VRPlayer.rightPointer, rig);
        }

        // The panel's pose in the rig, composed from the hand's local pose, while it is held in the hand. False if
        // it is not, e. g. while the GUI position is locked. The real panel is only moved after the first camera has
        // rendered, so it may trail the hand a little.
        private bool tryGetHeldPanelPoseInRig(Transform rig, out Vector3 position, out Quaternion rotation)
        {
            position = Vector3.zero;
            rotation = Quaternion.identity;
            VRHand hand = getPanelHoldingHand();
            if (!attachedToHand || hand == null || _uiPanel == null ||
                Vector3.Distance(_uiPanel.position, hand.transform.TransformPoint(DESIRED_HAND_ATTACHED_LOCAL_POSITION))
                    > HAND_PANEL_PROXY_MAX_DISTANCE_FROM_HAND ||
                !tryGetPoseInAncestor(hand.transform, rig, out Vector3 handPosition, out Quaternion handRotation, out Vector3 handScale))
            {
                return false;
            }
            position = handPosition + handRotation * Vector3.Scale(handScale, DESIRED_HAND_ATTACHED_LOCAL_POSITION);
            rotation = handRotation * getPanelRotationOnHand();
            return true;
        }

        // The laser beams need the same treatment as the panel: they are only a couple of millimeters thick and end
        // on the panel, so a beam drawn at its world space pose visibly shakes against it.
        private void placeLaserProxy(int index, VRLaserPointer laser, Transform rig)
        {
            isLaserProxyShown[index] = false;
            if (laser == null || laser.pointer == null || !laser.pointer.activeInHierarchy)
            {
                return;
            }
            Renderer laserRenderer = laser.pointer.GetComponent<Renderer>();
            if (laserRenderer == null || !laserRenderer.enabled ||
                !tryGetPoseInAncestor(laser.pointer.transform, rig, out Vector3 position, out Quaternion rotation, out Vector3 scale))
            {
                return;
            }
            if (_laserProxies[index] == null)
            {
                _laserProxies[index] = createProxyRenderer(PrimitiveType.Cube, LASER_PROXY_NAME);
            }
            Transform proxy = _laserProxies[index].transform;
            proxy.localPosition = position;
            proxy.localRotation = rotation;
            proxy.localScale = scale;
            _laserProxies[index].sharedMaterial = laserRenderer.sharedMaterial;
            realLasers[index] = laserRenderer;
            isLaserProxyShown[index] = true;
        }

        // The laser pointer ray in the local space of the panel held in the hand, composed from the local poses of
        // the pointer and the hand in the rig, rather than from their world space poses. False unless the panel is
        // held in the hand while it is being drawn at the origin.
        private bool tryGetPreciseRayInHeldPanel(VRLaserPointer laser, out Vector3 localStart, out Vector3 localDirection)
        {
            localStart = Vector3.zero;
            localDirection = Vector3.forward;
            Camera vrCam = VRPlayer.vrCam;
            if (anchoredUiPanelCamera == null || laser == null || laser.holder == null || _uiPanel == null ||
                vrCam == null || vrCam.transform.parent == null)
            {
                return false;
            }
            Transform rig = vrCam.transform.parent;
            if (!tryGetHeldPanelPoseInRig(rig, out Vector3 panelPosition, out Quaternion panelRotation) ||
                !tryGetPoseInAncestor(laser.holder.transform, rig, out Vector3 rayStart, out Quaternion rayRotation, out _))
            {
                return false;
            }
            Vector3 rigScale = rig.lossyScale;
            Vector3 panelScale = _uiPanel.localScale;
            Vector3 panelScaleInRig = new Vector3(panelScale.x / rigScale.x, panelScale.y / rigScale.y, panelScale.z / rigScale.z);
            Quaternion toPanel = Quaternion.Inverse(panelRotation);
            localStart = divide(toPanel * (rayStart - panelPosition), panelScaleInRig);
            localDirection = divide(toPanel * (rayRotation * Vector3.forward), panelScaleInRig);
            return true;
        }

        private static Vector3 divide(Vector3 a, Vector3 b)
        {
            return new Vector3(a.x / b.x, a.y / b.y, a.z / b.z);
        }

        private static float getMaxAbsCoordinate(Vector3 position)
        {
            return Mathf.Max(Mathf.Abs(position.x), Mathf.Abs(position.y), Mathf.Abs(position.z));
        }

        // The pose of the transform in the space of an ancestor, composed from the local poses in between rather
        // than derived from the world space ones, so that it stays precise however far the ancestor is from the
        // world origin. False if the ancestor is not an ancestor.
        private static bool tryGetPoseInAncestor(
            Transform transform, Transform ancestor, out Vector3 position, out Quaternion rotation, out Vector3 scale)
        {
            position = Vector3.zero;
            rotation = Quaternion.identity;
            scale = Vector3.one;
            for (Transform current = transform; current != ancestor; current = current.parent)
            {
                if (current == null)
                {
                    return false;
                }
                position = current.localPosition + current.localRotation * Vector3.Scale(current.localScale, position);
                rotation = current.localRotation * rotation;
                scale = Vector3.Scale(current.localScale, scale);
            }
            return true;
        }

        private bool ensureHandPanelRenderer()
        {
            // Scene objects, so a scene load destroys them and they are made again.
            if (_handPanelRenderOrigin == null)
            {
                _handPanelRenderOrigin = new GameObject(HAND_PANEL_RENDER_ORIGIN_NAME).transform;
            }
            if (_handPanelProxy == null)
            {
                _handPanelProxy = createProxyRenderer(PrimitiveType.Quad, HAND_PANEL_PROXY_NAME);
            }
            return true;
        }

        private Renderer createProxyRenderer(PrimitiveType primitive, string name)
        {
            GameObject proxy = GameObject.CreatePrimitive(primitive);
            proxy.name = name;
            // Not for the laser pointers to hit: they aim at the real objects.
            Destroy(proxy.GetComponent<Collider>());
            proxy.layer = LayerUtils.getUiPanelLayer();
            proxy.transform.SetParent(_handPanelRenderOrigin, false);
            Renderer renderer = proxy.GetComponent<Renderer>();
            renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            // Only ever shown to the anchored UI panel camera, see onCameraPreCull(). Being on the UI panel layer,
            // it would otherwise show up near the world origin for every other camera that draws that layer.
            renderer.enabled = false;
            return renderer;
        }

        // Culling happens per camera after onPreCull, so a renderer toggled here only affects the camera about to
        // render. It is restored before the next camera culls, and not only by onCameraPostRender(): that is not
        // reliably called for the XR cameras rendering to the headset, which would leave the real panel hidden from
        // the flat screen cameras rendering after them.
        private void onCameraPreCull(Camera camera)
        {
            showHiddenRenderers();
            // Camera references rather than names: this runs for every camera render, ~10 a frame, and each read of
            // camera.name is a native call and a new string.
            if (camera == VRPlayer.thirdPersonCam)
            {
                maybeHideFromFlatscreenCamera();
                return;
            }
            if (anchoredUiPanelCamera == null)
            {
                return;
            }
            bool isAnchoredUiPanelCamera = camera == anchoredUiPanelCamera;
            // The headset cameras that may draw the real laser beams, whatever layer those are on.
            bool isVrCamera = camera == VRPlayer.vrCam;
            bool isHandsCamera = camera == VRPlayer.handsCam;
            if (!isVrCamera && !isHandsCamera && !isAnchoredUiPanelCamera)
            {
                return;
            }
            // Once a frame, before the first of these cameras renders (normally the VR camera).
            if (lastHandPanelProxyPlacementFrame != Time.frameCount)
            {
                placeHandPanelProxy();
            }

            for (int i = 0; i < _laserProxies.Length; i++)
            {
                if (!isLaserProxyShown[i] || _laserProxies[i] == null || realLasers[i] == null)
                {
                    continue;
                }
                if (isAnchoredUiPanelCamera)
                {
                    _laserProxies[i].enabled = true;
                }
                else
                {
                    hide(realLasers[i]);
                }
            }

            if (!isAnchoredUiPanelCamera || _uiPanel == null || _handPanelProxy == null)
            {
                return;
            }
            Renderer panelRenderer = _uiPanel.GetComponent<Renderer>();
            if (panelRenderer.enabled && _uiPanel.gameObject.activeInHierarchy)
            {
                hide(panelRenderer);
                _handPanelProxy.enabled = true;
            }
        }

        // [Graphics] MergeUiCameras, from VRPlayer.enableCameras() between frames: the camera that draws the panel in
        // place of VRUICamera, or null to leave that to VRUICamera again.
        public static void SetPanelDrawingCamera(Camera camera)
        {
            if (instance != null)
            {
                instance.setPanelDrawingCamera(camera);
            }
        }

        private void setPanelDrawingCamera(Camera camera)
        {
            if (ReferenceEquals(camera, panelDrawingCamera))
            {
                return;
            }
            if (panelDrawingCamera != null && panelCommandBuffer != null)
            {
                panelDrawingCamera.RemoveCommandBuffer(PANEL_DRAW_EVENT, panelCommandBuffer);
            }
            panelDrawingCamera = camera;
            if (camera == null)
            {
                return;
            }
            if (panelCommandBuffer == null)
            {
                panelCommandBuffer = new CommandBuffer { name = "VHVR GUI panel" };
            }
            panelCommandBuffer.Clear();
            camera.AddCommandBuffer(PANEL_DRAW_EVENT, panelCommandBuffer);
            setUiPanelCameraAnchored(false);
        }

        // Fills the panel's command buffer for the eye about to render, after culling, when the eye's matrices are
        // set. Order within that camera stays as it was across the separate cameras: the panel first (the world is
        // already there, the camera clears only depth), then a depth clear, so that the hands and the world space UI
        // still draw over the whole panel as before; then the hands (opaque) and the world space UI (transparent).
        private void onCameraPreRender(Camera camera)
        {
            if (panelDrawingCamera == null || camera != panelDrawingCamera || panelCommandBuffer == null)
            {
                return;
            }
            panelCommandBuffer.Clear();
            if (USING_OVERLAY || _uiPanel == null || !_uiPanel.gameObject.activeInHierarchy)
            {
                return;
            }
            Renderer panelRenderer = _uiPanel.GetComponent<Renderer>();
            MeshFilter panelMesh = _uiPanel.GetComponent<MeshFilter>();
            if (panelRenderer == null || !panelRenderer.enabled || panelRenderer.sharedMaterial == null ||
                panelMesh == null || panelMesh.sharedMesh == null)
            {
                return;
            }
            bool stereo = camera.stereoEnabled && camera.stereoActiveEye != Camera.MonoOrStereoscopicEye.Mono;
            Camera.StereoscopicEye eye = camera.stereoActiveEye == Camera.MonoOrStereoscopicEye.Right ?
                Camera.StereoscopicEye.Right : Camera.StereoscopicEye.Left;
            Matrix4x4 cameraView = stereo ? camera.GetStereoViewMatrix(eye) : camera.worldToCameraMatrix;
            Matrix4x4 projection = stereo ? camera.GetStereoProjectionMatrix(eye) : camera.projectionMatrix;
            if (!tryGetPanelMatricesInRig(camera, stereo, eye, cameraView, out Matrix4x4 view, out Matrix4x4 model))
            {
                // World space, as VRUICamera draws it near the origin.
                view = cameraView;
                model = _uiPanel.localToWorldMatrix;
            }
            panelCommandBuffer.SetViewProjectionMatrices(view, projection);
            panelCommandBuffer.DrawMesh(panelMesh.sharedMesh, model, panelRenderer.sharedMaterial, 0, 0);
            // Back to the camera's own for the hands and the world space UI.
            panelCommandBuffer.SetViewProjectionMatrices(cameraView, projection);
            panelCommandBuffer.ClearRenderTarget(true, false, Color.clear);
        }

        // The panel and the eye in the space of the camera rig moved to the world origin (its rotation and scale
        // kept), composed from local poses: the same precision fix as updateUiPanelCameraAnchoring(), at any distance
        // from the origin, without moving any camera or copying the panel. The eye's offset from the head comes from
        // the camera's own eye view, see getEyeInCamera(). False to draw in world space.
        private bool tryGetPanelMatricesInRig(
            Camera camera, bool stereo, Camera.StereoscopicEye eye, Matrix4x4 cameraView,
            out Matrix4x4 view, out Matrix4x4 model)
        {
            view = Matrix4x4.identity;
            model = Matrix4x4.identity;
            Camera vrCam = VRPlayer.vrCam;
            Transform rig = vrCam == null ? null : vrCam.transform.parent;
            if (rig == null || !eyeOffsetsTrusted ||
                !tryGetPoseInAncestor(camera.transform, rig, out Vector3 cameraPosition, out Quaternion cameraRotation, out _))
            {
                return false;
            }
            getEyeInCamera(camera, stereo, eye, cameraView, rig, out Vector3 eyeOffset, out Quaternion eyeRotation);

            Quaternion rigRotation = rig.rotation;
            Vector3 rigScale = rig.lossyScale;
            Matrix4x4 rigAtOrigin = Matrix4x4.TRS(Vector3.zero, rigRotation, rigScale);
            // Camera matrices leave scale out: the eye's pose at the origin, as a view matrix (looking down -z).
            Vector3 eyePosition = rigAtOrigin.MultiplyPoint3x4(cameraPosition) + rigRotation * cameraRotation * eyeOffset;
            Quaternion eyeWorldRotation = rigRotation * cameraRotation * eyeRotation;
            view = Matrix4x4.Scale(new Vector3(1, 1, -1)) * Matrix4x4.TRS(eyePosition, eyeWorldRotation, Vector3.one).inverse;

            // Where the real panel is, also while held: the laser beams and the cursor go by the real panel, and a
            // panel drawn at the pose composed from the hand sits visibly off from them while the hand moves.
            Vector3 panelPosition = rig.InverseTransformPoint(_uiPanel.position);
            Quaternion panelRotation = Quaternion.Inverse(rigRotation) * _uiPanel.rotation;
            // The panel has no parent, so its local scale is its world scale.
            Vector3 panelScale = _uiPanel.localScale;
            model = rigAtOrigin * Matrix4x4.TRS(panelPosition, panelRotation, divide(panelScale, rigScale));

            if (!hasCheckedEyeOffsets)
            {
                checkPanelInEye(eye, eyeOffset, cameraView, view, model);
            }
            return eyeOffsetsTrusted;
        }

        // The eye's pose relative to the camera, from the very view the camera renders the world with (the headset's
        // own eye poses were found ~4 mm off from it, enough to put the panel out of step between the eyes). Read
        // from world space matrices, so only within a millimetre or so far out: it hardly changes (only with the
        // headset's IPD), so out there the last one read near the origin is kept.
        private void getEyeInCamera(
            Camera camera, bool stereo, Camera.StereoscopicEye eye, Matrix4x4 cameraView, Transform rig,
            out Vector3 offset, out Quaternion rotation)
        {
            offset = Vector3.zero;
            rotation = Quaternion.identity;
            if (!stereo)
            {
                return;
            }
            int index = eye == Camera.StereoscopicEye.Left ? 0 : 1;
            if (!hasEyeInCamera[index] || rig.position.sqrMagnitude < EYE_IN_CAMERA_READ_RANGE * EYE_IN_CAMERA_READ_RANGE)
            {
                // The view matrix looks down -z: un-flipped it is the inverse of the eye's world pose.
                Matrix4x4 cameraInEye = Matrix4x4.Scale(new Vector3(1, 1, -1)) * cameraView *
                    Matrix4x4.TRS(camera.transform.position, camera.transform.rotation, Vector3.one);
                Matrix4x4 eyeInCamera = cameraInEye.inverse;
                eyeOffsetInCamera[index] = eyeInCamera.GetColumn(3);
                eyeRotationInCamera[index] = eyeInCamera.rotation;
                hasEyeInCamera[index] = true;
            }
            offset = eyeOffsetInCamera[index];
            rotation = eyeRotationInCamera[index];
        }

        // Once: the panel seen from the eye through the rig has to be where the camera's own eye view and the panel's
        // world pose put it, or it would sit off from the world in that eye (e. g. a camera pose in the rig gone
        // wrong, which would be centimetres). Within 1 cm, since the world space matrices themselves are only
        // precise to about a millimetre 10 km out. If not, the panel stays drawn in world space for the session.
        private void checkPanelInEye(
            Camera.StereoscopicEye eye, Vector3 eyeOffset, Matrix4x4 cameraView, Matrix4x4 view, Matrix4x4 model)
        {
            hasCheckedEyeOffsets = true;
            Matrix4x4 expected = cameraView * _uiPanel.localToWorldMatrix;
            Matrix4x4 composed = view * model;
            float distance = Vector3.Distance(expected.GetColumn(3), composed.GetColumn(3));
            float angle = Mathf.Max(
                Vector3.Angle(expected.GetColumn(0), composed.GetColumn(0)),
                Vector3.Angle(expected.GetColumn(1), composed.GetColumn(1)));
            eyeOffsetsTrusted = distance < 0.01f && angle < 0.5f;
            string message = "MergeUiCameras: the GUI panel in the " + eye + " eye (eye offset " + eyeOffset.ToString("F4") +
                ") is " + (distance * 1000).ToString("F2") + " mm and " + angle.ToString("F2") + " deg from its world space draw";
            if (eyeOffsetsTrusted)
            {
                LogInfo(message + ": the GUI panel is drawn relative to the rig.");
            }
            else
            {
                LogWarning(message + ": the GUI panel is drawn in world space instead (it may shake far from the world origin).");
            }
        }

        // Hides the panel, wherever it is, and the real laser beams by renderer rather than by culling layer, since
        // the beams are not on a layer of their own. Left alone in the main menu, where the flat screen camera looks
        // at the panel and would otherwise show nothing.
        private void maybeHideFromFlatscreenCamera()
        {
            if (VHVRConfig.DisplayVRGUIOnFlatScreen() || Player.m_localPlayer == null)
            {
                return;
            }
            if (_uiPanel != null)
            {
                Renderer panelRenderer = _uiPanel.GetComponent<Renderer>();
                if (panelRenderer != null)
                {
                    hide(panelRenderer);
                }
            }
            hideLaser(VRPlayer.leftPointer);
            hideLaser(VRPlayer.rightPointer);
        }

        private void hideLaser(VRLaserPointer laser)
        {
            if (laser == null || laser.pointer == null)
            {
                return;
            }
            Renderer laserRenderer = laser.pointer.GetComponent<Renderer>();
            if (laserRenderer != null)
            {
                hide(laserRenderer);
            }
        }

        private void onCameraPostRender(Camera camera)
        {
            showHiddenRenderers();
        }

        private void hide(Renderer renderer)
        {
            if (renderer.enabled)
            {
                renderer.enabled = false;
                hiddenFromCurrentCamera.Add(renderer);
            }
        }

        private void showHiddenRenderers()
        {
            foreach (Renderer renderer in hiddenFromCurrentCamera)
            {
                if (renderer != null)
                {
                    renderer.enabled = true;
                }
            }
            hiddenFromCurrentCamera.Clear();
            if (_handPanelProxy != null)
            {
                _handPanelProxy.enabled = false;
            }
            foreach (Renderer laserProxy in _laserProxies)
            {
                if (laserProxy != null)
                {
                    laserProxy.enabled = false;
                }
            }
        }

        private Vector2 convertLocalUiPanelCoordinatesToCursorCoordinates(Vector3 localCoordinates)
        {
            float x = Mathf.Clamp01(localCoordinates.x + 0.5f);
            float y = Mathf.Clamp01(localCoordinates.y + 0.5f);
            return new Vector2(GUI_DIMENSIONS.x * x, GUI_DIMENSIONS.y * y);
        }

        private bool isUiPanel(Transform t)
        {
            return (t != null) && (t.gameObject != null) &&
                t.gameObject.name == UI_PANEL_NAME;
        }

        private void createOverlay()
        {
            var overlay = VRBackend.Active.Overlay;
            if (overlay != null)
            {
                _overlayTexture = new RenderTexture(new RenderTextureDescriptor((int)GUI_DIMENSIONS.x, (int)GUI_DIMENSIONS.y));
                var error = overlay.CreateOverlay(OVERLAY_KEY, OVERLAY_NAME, ref _overlay);
                if (error != VROverlayError.None)
                {
                    LogError("Problem creating VR GUI Overlay. GUI is disabled.");
                    enabled = false;
                    return;
                }
                hasCreatedOverlay = true;
            }
            else
            {
                LogError("OpenVR.Overlay is null.");
            }
        }

        private void destroyOverlay()
        {
            if (_overlay != VROverlay.InvalidHandle)
            {
                var overlay = VRBackend.Active.Overlay;
                if (overlay != null)
                {
                    overlay.DestroyOverlay(_overlay);
                }
                _overlay = VROverlay.InvalidHandle;
                hasCreatedOverlay = false;
            }
        }

        private bool ensureGuiCanvas()
        {
            if (hasFoundGuiCanvas())
            {
                return true;
            }

            _guiCanvases.Clear();
            foreach (var canvas in GameObject.FindObjectsOfType<Canvas>(includeInactive: true))
            {
                if (canvas.name == MENU_GUI_CANVAS || canvas.name == PASSWORD_CANVAS)
                {
                    _hudGuiCanvas = canvas;
                    _guiCanvases.Add(canvas);
                }
                else if (canvas.name == CURSOR_GUI_CANVAS)
                {
                    _cursorGuiCanvas = canvas;
                    _guiCanvases.Add(canvas);
                }
                else if (canvas.name == HUD_GUI_CANVAS)
                {
                    _hudGuiCanvas = canvas;
                    _guiCanvases.Add(canvas);
                }
                else if (canvas.name == CHAT_BOX)
                {
                    _chatBox = canvas;
                }
                else if (ADDITIONAL_GUI_CANVAS_NAMES.Contains(canvas.name)) {
                    _guiCanvases.Add(canvas);
                }
            }

            if (hasFoundGuiCanvas())
            {
                onGuiCanvasFound();
                return true;
            }

            return false;
        }

        private bool hasFoundGuiCanvas()
        {
           return _guiCanvases.Count > 0 && _cursorGuiCanvas != null && _hudGuiCanvas != null;
        }

        private void updateOverlay()
        {
            var overlay = VRBackend.Active.Overlay;
            if (overlay == null)
            {
                return;
            }
            var error = overlay.SetOverlayCurvature(_overlay, OVERLAY_CURVATURE);
            if (error != VROverlayError.None)
            {
                LogError("Error setting overlay curvature.");
            }
            error = overlay.ShowOverlay(_overlay);
            if (error == VROverlayError.InvalidHandle || error == VROverlayError.UnknownOverlay)
            {
                LogDebug("Invalid Handle or UnknownOverlay");
                if (overlay.FindOverlay(OVERLAY_KEY, ref _overlay) != VROverlayError.None)
                    return;
            }
            // We need to blit the _guiTexture into a secondary texture upside down
            // and pass the second texture into the overlay instead to get the gui
            // to display right-side up.
            Graphics.Blit(_guiTexture, _overlayTexture, new Vector2(1, -1), new Vector2(0, 1));
            overlay.SetTexture(_overlay, _overlayTexture.GetNativeTexturePtr());
            overlay.SetOverlayAlpha(_overlay, 1.0f);
            updateOverlayGuiSizeAndPosition();
        }

        private void updateOverlayGuiSizeAndPosition()
        {
            var overlay = VRBackend.Active.Overlay;
            if (overlay == null)
            {
                return;
            }
            var offsetPosition = new Vector3(0f, VHVRConfig.GetOverlayVerticalOffset(), VHVRConfig.GetOverlayDistance());
            var offsetRotation = Quaternion.identity;
            if (useDynamicallyPositionedGui())
            {
                var currentDirection = getCurrentGuiDirection();
                if (isRecentering)
                {
                    // We are currently recentering, so calculate a new rotation a step towards the target
                    // rotation and reposition the GUI to that rotation. If the new rotation is close
                    // enough to the target, then end recentering for next frame.
                    var targetDirection = getTargetGuiDirection();
                    var stepDirection = Vector3.Slerp(currentDirection, targetDirection, VHVRConfig.GuiRecenterSpeed() * Mathf.Deg2Rad * Time.unscaledDeltaTime);
                    var stepRotation = Quaternion.LookRotation(stepDirection, VRPlayer.instance.transform.up);
                    offsetPosition = stepRotation * offsetPosition;
                    offsetRotation = stepRotation;
                    maybeResetIsRecentering(stepDirection, targetDirection);
                }
                else
                {
                    // Not recentering, so leave the GUI position where it is at
                    var currentRotation = Quaternion.LookRotation(currentDirection, VRPlayer.instance.transform.up);
                    offsetPosition = currentRotation * offsetPosition;
                    offsetRotation = currentRotation;
                }
            }
            overlay.SetWidthAndTransform(_overlay, VHVRConfig.GetOverlayWidth(), offsetPosition, offsetRotation);
        }

        private bool useDynamicallyPositionedGui()
        {
            return VRPlayer.attachedToPlayer && VRPlayer.inFirstPerson && VHVRConfig.UseLookLocomotion();
        }

        private void maybeTriggerGuiRecenter()
        {
            if (isRecentering)
            {
                return;
            }
            bool movingThisFrame = VRPlayer.isMoving;
            bool startedMovingThisFrame = movingThisFrame && !movingLastFrame;
            movingLastFrame = movingThisFrame;
            if ((startedMovingThisFrame && VHVRConfig.RecenterGuiOnMove()) || headGuiAngleExceeded(movingThisFrame))
            {
                triggerGuiRecenter();
            }
        }

        private void maybeResetIsRecentering(Vector3 newDirection, Vector3 target)
        {
            float recenterAngle = Mathf.Abs(Vector3.Angle(newDirection, target)) % 180f;
            if (recenterAngle <= RECENTERED_TOLERANCE || recenterAngle >= 180f - RECENTERED_TOLERANCE)
            {
                isRecentering = false;
            }
        }

        private Vector3 getTargetGuiDirection()
        {
            var hmd = VRBackend.Active.Rig.Player?.hmdTransform;
            if (Player.m_localPlayer == null || hmd == null || USING_OVERLAY)
            {
                return Vector3.forward;
            }

            var targetGuiDirection = hmd.forward;
            targetGuiDirection.y = 0;
            targetGuiDirection.Normalize();
            return targetGuiDirection;
        }

        private Vector3 getCurrentGuiDirection()
        {
            if (USING_OVERLAY)
            {
                var overlay = VRBackend.Active.Overlay;
                if (overlay == null)
                {
                    return Vector3.forward;
                }
                return overlay.GetDirection(_overlay);
            } else
            {
                if (!ensureUIPanel())
                {
                    return Vector3.forward;
                }
                return _uiPanel.transform.forward;
            }
        }

        private bool headGuiAngleExceeded(bool moving)
        {
            var maxAngle = moving ? VHVRConfig.MobileGuiRecenterAngle() : VHVRConfig.StationaryGuiRecenterAngle();
            return Mathf.Abs(Vector3.Angle(getCurrentGuiDirection(), getTargetGuiDirection())) % 360f > maxAngle;
        }

        public static void triggerGuiRecenter()
        {
            isRecentering = true;
        }

        private void onGuiCanvasFound()
        {
            LogDebug("Found GUI Canvases");
            SoftwareCursor.instance.GetComponent<RectTransform>().SetParent(_cursorGuiCanvas.transform, false);
            SoftwareCursor.instance.GetComponent<SoftwareCursor>().parent = _cursorGuiCanvas.GetComponent<RectTransform>();
            CrosshairManager.instance.guiCanvas = _hudGuiCanvas;

            foreach (Canvas guiCanvas in _guiCanvases)
            {
                configureGuiCanvas(guiCanvas);
            }
            _guiCamera.gameObject.transform.position = new Vector3(Screen.width * 0.5f, Screen.height * 0.5f, -1);
            _guiCamera.orthographicSize = GUI_DIMENSIONS.y * 0.5f;
            hasConfiguredGuiCamera = true;
            
        }

        private void configureGuiCanvas(Canvas guiCanvas)
        {
            // Need to assign the camera to enable UI interactions
            guiCanvas.worldCamera = _guiCamera;
            guiCanvas.renderMode = RenderMode.WorldSpace;
            guiCanvas.GetComponent<RectTransform>().SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal, GUI_DIMENSIONS.x);
            guiCanvas.GetComponent<RectTransform>().SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, GUI_DIMENSIONS.y);
        }

        // The canvas of the cursor and the popups, which is drawn over the rest of the GUI. Null until it is found.
        public static Canvas cursorCanvas
        {
            get { return instance != null && instance.hasFoundGuiCanvas() ? instance._cursorGuiCanvas : null; }
        }

        public static bool addGuiCanvas(Canvas canvas)
        {
            if (instance == null || canvas == null || !instance.hasFoundGuiCanvas())
            {
                return false;
            }
            if (!instance._guiCanvases.Contains(canvas))
            {
                instance._guiCanvases.Add(canvas);
            }
            instance.configureGuiCanvas(canvas);
            return true;
        }

        private void creatGuiCamera()
        {
            LogDebug("Creating GUI Camera");
            _guiTexture = new RenderTexture(new RenderTextureDescriptor((int)GUI_DIMENSIONS.x, (int)GUI_DIMENSIONS.y));
            GameObject guiCamObj = new GameObject(CameraUtils.VRGUI_SCREENSPACE_CAM);
            DontDestroyOnLoad(guiCamObj);
            _guiCamera = guiCamObj.AddComponent<Camera>();
            _guiCamera.orthographic = true;
            // Assign the RenderTexture to the camera
            _guiCamera.targetTexture = _guiTexture;
            _guiCamera.depth = 1;
            _guiCamera.useOcclusionCulling = false;
            _guiCamera.renderingPath = RenderingPath.Forward;
            // This enables transparency on the GUI
            // I tried "Depth" for the clear flags, but
            // it had weird/unexpected results and Color
            // just works...
            _guiCamera.clearFlags = CameraClearFlags.Color;
            // Required to actually capture only the GUI layer
            _guiCamera.cullingMask = (1 << LayerMask.NameToLayer("UI"));
            _guiCamera.farClipPlane = 5f;
            _guiCamera.nearClipPlane = 0.1f;
            _guiCamera.enabled = true;
        }

        // What the VRGUI camera renders, i. e. the image shown on the UI panel or overlay.
        public static Texture guiTexture
        {
            get { return instance == null ? null : instance._guiTexture; }
        }

        public static GameObject getUiPanel()
        {
            return _uiPanel == null ? null : _uiPanel.gameObject;
        }

        // Whether the GUI is far enough along to display a cinematic on it: VR is running, the GUI camera
        // exists and has been configured, and there is a surface the player can actually see it on. This is
        // stricter than `VRPlayer.instance != null` on purpose, since a cinematic is laid out in
        // GUI_DIMENSIONS units and would be unreadable until the GUI camera has been sized to match.
        public static bool isReadyToShowCinematic
        {
            get
            {
                return !VHVRConfig.NonVrPlayer() &&
                    VRPlayer.instance != null &&
                    hasConfiguredGuiCamera &&
                    CameraUtils.getCamera(CameraUtils.VRGUI_SCREENSPACE_CAM) != null &&
                    (_uiPanel != null || hasCreatedOverlay);
            }
        }

        class VRGUI_InputModule : StandaloneInputModule
        {

            Dictionary<PointerEventData.InputButton, bool> lastButtonStateMap = new Dictionary<PointerEventData.InputButton, bool>();
            // For the desktop mouse.
            private bool inDragDeadZone;
            // For the laser pointers: whether the left button is held and the pointer hasn't yet moved far enough
            // since the press to start a drag.
            public bool inLaserClickDeadZone { get; private set; }

            public VRGUI_InputModule() {
                lastButtonStateMap[PointerEventData.InputButton.Left] = false;
                lastButtonStateMap[PointerEventData.InputButton.Right] = false;
                lastButtonStateMap[PointerEventData.InputButton.Middle] = false;
            }

            public void UpdateButtonStates(bool leftButtonPressed, bool rightButtonPressed, bool middleButtonPressed) {
                // Use the existing EventSystems input module input as the
                // input for our custom input module.
                m_InputOverride = EventSystem.current.currentInputModule.input;
                if (VHVRConfig.UseVrControls())
                {
                    // Hide laser pointer clicks that are part of a chord action (e.g. grip + trigger to add a map pin).
                    if (LaserPointerChords.isLeftClickSuppressed)
                    {
                        CancelPress(PointerEventData.InputButton.Left);
                    }
                    if (LaserPointerChords.isRightClickSuppressed)
                    {
                        CancelPress(PointerEventData.InputButton.Right);
                    }
                    leftButtonPressed = LaserPointerChords.FilterLeftClick(leftButtonPressed);
                    rightButtonPressed = LaserPointerChords.FilterRightClick(rightButtonPressed);
                    // Laser pointers have no middle button of their own; it comes from the MiddleClick chord action.
                    middleButtonPressed = middleButtonPressed || LaserPointerChords.middleClick;
                }
                UpdateButtonState(leftButtonPressed, PointerEventData.InputButton.Left);
                UpdateButtonState(rightButtonPressed, PointerEventData.InputButton.Right);
                UpdateButtonState(middleButtonPressed, PointerEventData.InputButton.Middle);
            }

            // Drops a press that is still held, for when the click turns out to be part of a chord, e.g. when the
            // trigger is pressed before the grip. Releasing it instead would deliver the pointer up and click that the
            // chord is meant to replace.
            private void CancelPress(PointerEventData.InputButton button)
            {
                if (!lastButtonStateMap[button])
                {
                    return;
                }
                lastButtonStateMap[button] = false;
                if (button == PointerEventData.InputButton.Left)
                {
                    inLaserClickDeadZone = false;
                }
                PointerEventData buttonData = GetMousePointerEventData().GetButtonState(button).eventData.buttonData;
                buttonData.eligibleForClick = false;
                buttonData.pointerPress = null;
                buttonData.rawPointerPress = null;
                buttonData.pointerDrag = null;
                buttonData.dragging = false;
            }

            // How far one VR scroll step moves a scroll view, in its content's units.
            private const float SCROLL_STEP_SIZE = 50f;

            private readonly List<RaycastResult> scrollRaycastResults = new List<RaycastResult>();

            // Scrolls whatever is under the simulated cursor by the real mouse wheel's delta, outside VR, mirroring
            // the scroll part of StandaloneInputModule.ProcessMouseEvent().
            public void UpdateScroll(Vector2 scrollDelta)
            {
                if (Mathf.Approximately(scrollDelta.sqrMagnitude, 0f))
                {
                    return;
                }
                PointerEventData pointerData =
                    GetMousePointerEventData().GetButtonState(PointerEventData.InputButton.Left).eventData.buttonData;
                pointerData.scrollDelta = scrollDelta;
                GameObject scrollHandler =
                    ExecuteEvents.GetEventHandler<IScrollHandler>(pointerData.pointerCurrentRaycast.gameObject);
                ExecuteEvents.ExecuteHierarchy(scrollHandler, pointerData, ExecuteEvents.scrollHandler);
            }

            // Scrolls the scroll view under the simulated cursor vertically by the given number of steps (positive
            // is up). Unlike the mouse wheel this looks through every UI element under the cursor rather than only
            // the topmost one, so an overlay without a scroll view of its own (the cursor, a tooltip) cannot swallow
            // the scroll. Each step moves the view by SCROLL_STEP_SIZE regardless of its scroll sensitivity, which
            // vanilla tunes for the mouse wheel rather than for VR controls.
            public void ScrollBySteps(float steps)
            {
                if (Mathf.Approximately(steps, 0f) || EventSystem.current == null)
                {
                    return;
                }
                PointerEventData pointerData = new PointerEventData(EventSystem.current);
                pointerData.position = SoftwareCursor.simulatedMousePosition;

                // A tooltip that scrolls (Epic Loot's item tooltip does) sits beside the cursor rather than under it,
                // and while it is open the controls cannot be aimed at it, so it takes the scroll wherever the cursor is.
                ScrollRect scrollRect = GetOverflowingTooltipScrollRect();
                if (scrollRect != null)
                {
                    ScrollBySteps(scrollRect, pointerData, steps);
                    return;
                }

                scrollRaycastResults.Clear();
                EventSystem.current.RaycastAll(pointerData, scrollRaycastResults);

                foreach (RaycastResult result in scrollRaycastResults)
                {
                    // The mod configuration manager window is drawn with IMGUI, which has scroll views of its own.
                    ModConfigurationManagerPanel modConfigurationManagerPanel = result.gameObject.GetComponent<ModConfigurationManagerPanel>();
                    if (modConfigurationManagerPanel != null)
                    {
                        modConfigurationManagerPanel.ScrollBySteps(steps);
                        return;
                    }
                    scrollRect = result.gameObject.GetComponentInParent<ScrollRect>();
                    if (scrollRect != null && scrollRect.isActiveAndEnabled)
                    {
                        break;
                    }
                    scrollRect = null;
                }
                if (scrollRect == null)
                {
                    LogDebug("VR scroll found no scroll view under the cursor at " + pointerData.position + ", top hit: " +
                        (scrollRaycastResults.Count > 0 ? scrollRaycastResults[0].gameObject.name : "none"));
                    return;
                }

                ScrollBySteps(scrollRect, pointerData, steps);
            }

            private static void ScrollBySteps(ScrollRect scrollRect, PointerEventData pointerData, float steps)
            {
                float sensitivity = scrollRect.scrollSensitivity > 0 ? scrollRect.scrollSensitivity : 1;
                pointerData.scrollDelta = new Vector2(0, steps * SCROLL_STEP_SIZE / sensitivity);
                scrollRect.OnScroll(pointerData);
            }

            private readonly List<ScrollRect> tooltipScrollRects = new List<ScrollRect>();

            // The scroll view of the shown tooltip, if it has one whose content does not fit, else null.
            private ScrollRect GetOverflowingTooltipScrollRect()
            {
                GameObject tooltip = UITooltip.m_tooltip;
                if (tooltip == null || !tooltip.activeInHierarchy)
                {
                    return null;
                }
                tooltipScrollRects.Clear();
                tooltip.GetComponentsInChildren(false, tooltipScrollRects);
                ScrollRect overflowing = null;
                foreach (ScrollRect scrollRect in tooltipScrollRects)
                {
                    if (scrollRect.isActiveAndEnabled && scrollRect.vertical && scrollRect.content != null &&
                        scrollRect.viewport != null &&
                        scrollRect.content.rect.height > scrollRect.viewport.rect.height + 1f)
                    {
                        overflowing = scrollRect;
                        break;
                    }
                }
                tooltipScrollRects.Clear();
                return overflowing;
            }

            private void UpdateButtonState(bool state, PointerEventData.InputButton button)
            {
                var buttonState = PointerEventData.FramePressState.NotChanged;
                bool lastButtonState = lastButtonStateMap[button];
                if (lastButtonState != state)
                {
                    if (state)
                    {
                        buttonState = PointerEventData.FramePressState.Pressed;
                    }
                    else
                    {
                        buttonState = PointerEventData.FramePressState.Released;
                    }
                }
                lastButtonStateMap[button] = state;
                SimulateButtonState(buttonState, button);
            }

            private void SimulateButtonState(PointerEventData.FramePressState state, PointerEventData.InputButton button)
            {
                MouseState mousePointerEventData = GetMousePointerEventData();
                // Retrieve button state data for intended button
                MouseButtonEventData buttonState = mousePointerEventData.GetButtonState(button).eventData;
                // Set the mouse button state to required state
                buttonState.buttonState = state;
                ProcessMousePress(buttonState);
                if (button != PointerEventData.InputButton.Left)
                {
                    return;
                }
                ProcessMove(buttonState.buttonData);

                if (VHVRConfig.UseVrControls())
                {
                    // The laser dead zone is measured and left in VRGUI.UpdateCursorPosition, which knows the panel's
                    // geometry and holds the cursor still until then, so no drag can start before it is left.
                    if (state == PointerEventData.FramePressState.Pressed)
                    {
                        inLaserClickDeadZone = true;
                    }
                    else if (state == PointerEventData.FramePressState.Released)
                    {
                        inLaserClickDeadZone = false;
                    }
                    if (!inLaserClickDeadZone)
                    {
                        ProcessDrag(buttonState.buttonData);
                    }
                    return;
                }

                if (state == PointerEventData.FramePressState.Pressed) {
                    inDragDeadZone = true;
                }

                if (inDragDeadZone && Vector2.Distance(buttonState.buttonData.pressPosition, buttonState.buttonData.position) > 15) {
                    inDragDeadZone = false;
                }

                if (!inDragDeadZone) {
                    ProcessDrag(buttonState.buttonData);
                }
            }

            public void LeaveLaserClickDeadZone()
            {
                inLaserClickDeadZone = false;
            }
        }
    }
}
