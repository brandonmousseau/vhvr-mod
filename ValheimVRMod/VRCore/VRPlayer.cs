using ValheimVRMod.VRCore.Backends;
using AmplifyOcclusion;
using RootMotion.FinalIK;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEngine.PostProcessing;
using UnityEngine.SceneManagement;
using UnityEngine.SpatialTracking;
using UnityStandardAssets.ImageEffects;
using ValheimVRMod.Patches;
using ValheimVRMod.Scripts;
using ValheimVRMod.Scripts.Block;
using ValheimVRMod.Utilities;
using ValheimVRMod.VRCore.BodyTracking;
using ValheimVRMod.VRCore.UI;
using static ValheimVRMod.Utilities.LogUtils;
using Pose = ValheimVRMod.Utilities.Pose;

/**
 * VRPlayer manages instantiating the SteamVR Player
 * prefab as well as controlling it's world position and rotation.
 * 
 * Also manages enabling and disabling the hand laser pointer
 * based on what hands are active and what the user sets as
 * their preferred hand.
 */
namespace ValheimVRMod.VRCore
{
    class VRPlayer : MonoBehaviour
    {
        private enum HeadZoomLevel
        {
            FirstPerson,
            ThirdPerson0,
            ThirdPerson1,
            ThirdPerson2,
            ThirdPerson3
        }

        private static readonly string PLAYER_PREFAB_NAME = "ValheimVRPlayer";
        private static readonly string START_SCENE = "start";
        public static readonly string RIGHT_HAND = "RightHand";
        public static readonly string LEFT_HAND = "LeftHand";
        private const float MAX_ROOMSCALE_MOVEMENT_SPEED = 4f; // Slightly faster than vanilla slow-run speed
        // This layer must be set in the hand model prefab in the
        // Unity AssetBundle project too. If they don't match,
        // the hands won't be rendered by the handsCam.
        private static Vector3 firstPersonOffset = Vector3.zero;
        private static float CROUCH_HEIGHT_ADJUST = -0.4f;
        private static float RIDE_HEIGHT_ADJUST = -0.85f;
        private static float SIT_ATTACH_HEIGHT_ADJUST = -0.6f;
        private static float SIT_HEIGHT_ADJUST = -0.7f;
        // Relative to the first person eye point. Each keeps the distance it has always had, but at 25 to 30 degrees
        // above the eye instead of 35 to 60, so the view looks past the character rather than down onto it.
        // From the character's eyes, each about 20 degrees above them.
        private static Vector3 THIRD_PERSON_0_OFFSET = new Vector3(0f, 0.4f, -1.1f);
        private static Vector3 THIRD_PERSON_1_OFFSET = new Vector3(0f, 0.7f, -1.95f);
        private static Vector3 THIRD_PERSON_2_OFFSET = new Vector3(0f, 1.1f, -3.05f);
        private static Vector3 THIRD_PERSON_3_OFFSET = new Vector3(0f, 1.85f, -5.1f);
        private static Vector3 THIRD_PERSON_CONFIG_OFFSET = Vector3.zero;
        private const float NECK_OFFSET = 0.25f;
        // Below this raw eye height the HMD is assumed not to be tracking, so height caliberation is deferred.
        private const float MIN_TRACKED_EYE_HEIGHT = 0.3f;
        // Height of a raised foot, as a fraction of the player eye height, above which the player is
        // considered to be stepping rather than standing still (roughly knee height).
        private const float RAISED_FOOT_HEIGHT_RATIO = 0.765f;
        // Bounds on how far the camera may be moved from the game character's natural eye point when
        // matching the character's eye height to the player's, to avoid grotesquely squashed or
        // stretched IK poses if referencePlayerHeight is configured to an extreme.
        private const float MIN_EYE_HEIGHT_ADJUST = -0.75f;
        private const float MAX_EYE_HEIGHT_ADJUST = 0.25f;
        public const float ROOMSCALE_STEP_ANIMATION_SMOOTHING = 0.3f;
        public const float ROOMSCALE_ANIMATION_WEIGHT = 2f;

        public static float MainCameraFarClipPlane { get; private set; }
        public static VRIK vrikRef { get; private set; }
        // Transform following the waist tracker as resolved at the last caliberation. Cheap
        // per-frame accessor; null when no waist tracker is in use. See ResolveHipTransform.
        private static Transform hipTrackerTransform { get { return resolvedHipTransform; } }
        // Whether a waist tracker is actually driving trackedPelvis instead of it being inferred from the head.
        public static bool isPelvisTracked { get { return VHVRConfig.IsHipTrackingEnabled() && resolvedHipTransform != null; } }
        private static MeshRenderer hipTrackerRenderer;
        public static Transform trackedPelvis { get; private set; }
        public static Transform pelvis { get; private set; }

        private Vector3 roomscaleLocomotive {
            get {
                var hip = hipTrackerTransform;
                return VHVRConfig.IsHipTrackingEnabled() && hip != null ?
                    hip.localPosition : _vrCam.transform.localPosition;
            }
        }
        private Vector3 initialRoomscaleLocomotiveOffsetFromHead;

        public static Camera vrCam { get { return vrPlayerInstance != null ? vrPlayerInstance._vrCam : null; } }
        public static Camera handsCam { get { return vrPlayerInstance != null ? vrPlayerInstance._handsCam : null; } }
        // The flat screen camera (FollowCamera) while there is one.
        public static Camera thirdPersonCam { get { return vrPlayerInstance != null ? vrPlayerInstance._thirdPersonCamera : null; } }
        // [Graphics] MergeUiCameras: the hands camera while it also draws the GUI panel and the world space UI, else null.
        public static Camera mergedUiCamera { get { return vrPlayerInstance != null ? vrPlayerInstance._mergedUiCamera : null; } }
        // Raw SteamVR eye height (HMD height above the tracking origin) sampled the last time the
        // player height was caliberated. This is only trustworthy if the SteamVR floor level is set
        // up correctly, hence it is never used directly, only via referencePlayerHeight below.
        private static float rawCaliberatedEyeHeight = 0;

        /// <summary>
        /// The player's standing eye height above the floor, i.e. the measured height clamped into the
        /// user-configured [PlayerMinEyeHeight, PlayerMaxEyeHeight] range. This is both the in-game eye
        /// height of the character and the reference used for crouch/sneak/jump gesture detection.
        /// Setting the two config values equal pins the height, making it immune to a mis-set SteamVR
        /// floor level.
        /// </summary>
        public static float referencePlayerHeight =>
            Mathf.Clamp(rawCaliberatedEyeHeight, VHVRConfig.PlayerMinEyeHeight(), VHVRConfig.PlayerMaxEyeHeight());

        /// <summary>
        /// Correction added to the raw SteamVR eye height so that the player's standing pose reads as
        /// referencePlayerHeight. It is zero whenever the measured height already falls inside the
        /// configured range, and absorbs the SteamVR floor level error otherwise.
        /// </summary>
        private static float eyeHeightCaliberationOffset => referencePlayerHeight - rawCaliberatedEyeHeight;

        /// <summary>
        /// The current eye height of the player above the floor, corrected for SteamVR floor level error.
        /// Always use this instead of VRBackend.Active.Rig.Player.eyeHeight: the raw
        /// value is measured against the SteamVR tracking origin, so a mis-calibrated floor shifts it by a
        /// constant, which in turn wrecks every height ratio computed against referencePlayerHeight
        /// (most visibly making roomscale sneak trigger on the slightest crouch).
        /// </summary>
        public static float playerEyeHeight =>
            VRBackend.Active.Rig.Player.eyeHeight + eyeHeightCaliberationOffset;
        public static bool startingSit { get; private set; }
        public static bool isRoomscaleSneaking { get { return _isRoomscaleSneaking; } }
        private static bool _isRoomscaleSneaking = false;
        public static bool offHandWield; // Whether the player is temporarily wielding weapon using off-hand

        private static GameObject _prefab;
        private static GameObject _instance;
        private static VRPlayer _vrPlayerInstance;
        private static HeadZoomLevel _headZoomLevel = HeadZoomLevel.FirstPerson;
        // Third person aim view: camera is always close to aim line
        public static bool inAimView
        {
            get
            {
                return attachedToPlayer &&
                    _headZoomLevel != HeadZoomLevel.FirstPerson &&
                    MouseAim.IsActive &&
                    (Player.m_localPlayer.IsDrawingBow() || MouseAim.IsAimingAttack);
            }
        }

        // How far behind the first person view point the view is while aiming, as a share of the distance of the
        // zoom level the view is brought in from. Zero puts it at the first person view point. See placeAimView().
        private const float AIM_VIEW_DISTANCE_SCALE = 0.75f;
        // How far above that the view is, in world space and perpendicular to the aim, so that it looks over the
        // character rather than at the back of its head.
        private const float AIM_VIEW_HEIGHT_OFFSET = 0.125f;

        // How long the view takes to glide from one zoom level to another, see smoothViewTransition().
        private const float VIEW_TRANSITION_TIME = 0.25f;
        private static HeadZoomLevel lastTransitionHeadZoomLevel;
        private static bool lastTransitionInAimView;
        private static int lastViewTransitionFrame = -1;
        private static float viewTransitionElapsedTime = VIEW_TRANSITION_TIME;
        // From the character to the camera rig, in world space so that the character turning does not swing it.
        private static Vector3 lastViewOffsetFromCharacter;
        private static Vector3 viewTransitionStartOffset;
        // How far the view still is from where it is gliding to.
        private static float viewTransitionRemainingDistance;
        private const float HEAD_HIDING_DISTANCE = 0.3f;

        private Camera _vrCam;
        private Camera _handsCam;
        private Camera _mergedUiCamera;
        private bool _uiCamerasMergedOff;
        private Camera _skyboxCam;
        private Camera _thirdPersonCamera;
        // Set once _vrCam has rendered a frame to the headset, see enableThirdPersonCamera().
        private bool _vrCamHasRenderedStereo;

        //Roomscale movement variables
        private Transform _vrCameraRig;
        private Vector3 lastRoomscaleLocomotivePosition = Vector3.zero;
        private Vector3 _lastPlayerPosition = Vector3.zero;
        private Vector3 _lastPlayerAttachmentPosition = Vector3.zero;
        private FadingManager _fadeManager;
        private float _forwardSmoothVel = 0.0f, _sideSmoothVel = 0.0f;
        private static float _roomscaleAnimationForwardSpeed = 0.0f;
        private static float _roomscaleAnimationSideSpeed = 0.0f;
        public static float roomscaleAnimationForwardSpeed { get { return _roomscaleAnimationForwardSpeed; } }
        public static float roomscaleAnimationSideSpeed { get { return _roomscaleAnimationSideSpeed; } }
        public static Vector3 roomscaleMovement { get; private set; }
        public bool wasDodging { get; private set; } = false;
        public static GesturedLocomotionManager gesturedLocomotionManager { get; private set; } = null;

        private static VRLaserPointer _leftPointer;
        private static VRLaserPointer _rightPointer;

        private Vector3 roomLocalPositionBeforeDodge;
        private Transform _dodgingRoom;
        private Transform dodgingRoom { get { return _dodgingRoom == null ? (_dodgingRoom = new GameObject().transform) : _dodgingRoom; } }
        private bool pausedMovement = false;
        private bool isRoomScaleMovementActive;
        private float roomScaleMovementTimeout = 0;

        private float timerLeft;
        private float timerRight;
        public static VRHand leftHand { get; private set; }
        public static VRHand rightHand { get; private set; }

        // Objects that are parented to the VR controllers but rotated and positioned like the character's hand bones.
        // They have the advantage of being in sync with the VR controller transform all the time without being
        // affect by vanilla game character animation while having a more intuitive orientation like the that of the
        // character's hand bones as opposed to that of the VR controllers.
        public static Transform leftHandBone { get; private set; }
        public static Transform rightHandBone { get; private set; }

        public static bool isLeftHandMainWeaponHand { get { return VHVRConfig.LeftHanded() ^ offHandWield; } }
        public static bool isRightHandMainWeaponHand { get { return VHVRConfig.LeftHanded() ^ !offHandWield; } }
        public static ItemDrop.ItemData leftHandItem {
            get { return isRightHandMainWeaponHand ? Player.m_localPlayer.GetLeftItem() :  Player.m_localPlayer.GetRightItem(); }
        }
        public static ItemDrop.ItemData rightHandItem
        {
            get { return isRightHandMainWeaponHand ? Player.m_localPlayer.GetRightItem() : Player.m_localPlayer.GetLeftItem(); }
        }

        public static VRHand mainWeaponHand { get { return isRightHandMainWeaponHand ? rightHand : leftHand; } }

        public static VRHand arrowHand { get { return VHVRConfig.LeftHanded() ^ offHandWield ? leftHand : rightHand; } }
        public static VRHand bowHand { get { return VHVRConfig.LeftHanded() ^ offHandWield ? rightHand : leftHand; } }
        public static bool ShouldPauseMovement { get { return BarberMirror.IsUsingStation() || (Menu.IsVisible() && !VHVRConfig.AllowMovementWhenInMenu()); } }
        // While the hands are frozen in place (movement paused or the game paused by the menu), the hand-driven quick
        // menus are off too: they would still follow the real hands, away from the frozen ones, and get in the way of
        // pointing at the menu. HandGesture leaves the fingers alone in the same case.
        public static bool AreQuickMenusPaused { get { return ShouldPauseMovement || Game.IsPaused(); } }
        public static bool IsClickableGuiOpen
        {
            get
            {
                return
                    Hud.IsPieceSelectionVisible() ||
                    StoreGui.IsVisible() ||
                    InventoryGui.IsVisible() ||
                    Menu.IsVisible() ||
                    (TextViewer.instance && TextViewer.instance.IsVisible()) ||
                    Minimap.IsOpen();
            }
        }

        public static PhysicsEstimator leftHandPhysicsEstimator
        {
            get
            {
                PhysicsEstimator value = leftHand.gameObject.GetComponent<PhysicsEstimator>();
                if (value == null && attachedToPlayer)
                {
                    value = leftHand.gameObject.AddComponent<PhysicsEstimator>();
                    value.UseVrHandControllerPhysics(leftHand);
                    value.refTransform = CameraUtils.getCamera(CameraUtils.VR_CAMERA)?.transform.parent;
                }
                return value;
            }
        }

        public static PhysicsEstimator rightHandPhysicsEstimator
        {
            get
            {
                PhysicsEstimator value = rightHand.gameObject.GetComponent<PhysicsEstimator>();
                if (value == null && attachedToPlayer)
                {
                    value = rightHand.gameObject.AddComponent<PhysicsEstimator>();
                    value.UseVrHandControllerPhysics(rightHand);
                    value.refTransform = CameraUtils.getCamera(CameraUtils.VR_CAMERA)?.transform.parent;
                }
                return value;
            }
        }

        public static PhysicsEstimator headPhysicsEstimator
        {
            get
            {
                var camera = CameraUtils.getCamera(CameraUtils.VR_CAMERA);
                if (camera == null) return null;
                PhysicsEstimator value = camera.GetComponent<PhysicsEstimator>();
                if (value == null && attachedToPlayer)
                {
                    value = camera.gameObject.AddComponent<PhysicsEstimator>();
                    value.refTransform = camera.transform.parent;
                }
                return value;
            }
        }

        public static PhysicsEstimator leftFootPhysicsEstimator { get; private set; }
        public static PhysicsEstimator rightFootPhysicsEstimator { get; private set; }

        public static float leftFootElevation
        {
            get { return leftFoot.parent == null || vrPlayerInstance == null ? 0 : vrPlayerInstance._vrCameraRig.InverseTransformPoint(leftFoot.position).y - baseFootHeight; }
        }
        public static float rightFootElevation
        {
            get { return rightFoot.parent == null || vrPlayerInstance == null ? 0 : vrPlayerInstance._vrCameraRig.InverseTransformPoint(rightFoot.position).y - baseFootHeight; }
        }

        private static float baseFootHeight;


        public static VRInputSource dominantHandInputSource { get { return VHVRConfig.LeftHanded() ? VRInputSource.LeftHand : VRInputSource.RightHand; } }
        public static VRInputSource mainWeaponHandInputSource { get { return VHVRConfig.LeftHanded() ^ offHandWield ? VRInputSource.LeftHand : VRInputSource.RightHand; } }
        public static VRInputSource secondaryWeaponHandInputSource { get { return VHVRConfig.LeftHanded() ^ offHandWield ? VRInputSource.RightHand : VRInputSource.LeftHand; } }
        public static VRInputSource arrowHandInputSource { get { return VHVRConfig.LeftHanded() ^ offHandWield ? VRInputSource.LeftHand : VRInputSource.RightHand; } }
        public static VRInputSource bowHandInputSource { get { return VHVRConfig.LeftHanded() ^ offHandWield ? VRInputSource.RightHand : VRInputSource.LeftHand; } }

        public static bool handsActive
        {
            get
            {
                return handIsActive(leftHand, _leftPointer) && handIsActive(rightHand, _rightPointer);
            }
        }

        public static VRLaserPointer leftPointer { get { return _leftPointer; } }
        public static VRLaserPointer rightPointer { get { return _rightPointer; } }

        // The pointers selected purely by the dominant hand setting, deliberately not by which hand is
        // currently wielding (mainWeaponHand and the like are offhand wield sensitive): a tool that is aimed
        // with a ray, e. g. the build hammer, is aimed with the dominant hand whichever hand holds it.
        public static VRLaserPointer dominantPointer
        {
            get { return VHVRConfig.LeftHanded() ? leftPointer : rightPointer; }
        }

        public static VRLaserPointer nonDominantPointer
        {
            get { return VHVRConfig.LeftHanded() ? rightPointer : leftPointer; }
        }

        // Unlike mainWeaponHand, these follow the dominant hand setting only and not offhand wielding.
        public static VRHand dominantHand { get { return VHVRConfig.LeftHanded() ? leftHand : rightHand; } }
        public static VRHand nonDominantHand { get { return VHVRConfig.LeftHanded() ? rightHand : leftHand; } }
        public static VRInputSource nonDominantHandInputSource { get { return VHVRConfig.LeftHanded() ? VRInputSource.RightHand : VRInputSource.LeftHand; } }

        public static Vector3 dominantHandRayDirection { get
            {
                return (dominantPointer.rayDirection * Vector3.forward).normalized;
            }
        }

        public static VRLaserPointer activePointer
        {
            get
            {
                if (leftPointer != null && leftPointer.pointerIsActive())
                {
                    return leftPointer;
                }
                else if (rightPointer != null && rightPointer.pointerIsActive())
                {
                    return rightPointer;
                }
                else
                {
                    return null;
                }
            }
        }

        public static bool inFirstPerson
        {
            get
            {
                return (_headZoomLevel == HeadZoomLevel.FirstPerson) && attachedToPlayer;
            }
        }

        public static bool isMoving
        {
            get
            {
                if (Player.m_localPlayer != null && attachedToPlayer)
                {
                    Vector3 relativeVelocity = Player.m_localPlayer.GetVelocity();
                    if (Player.m_localPlayer.m_lastGroundBody)
                        relativeVelocity -= Player.m_localPlayer.m_lastGroundBody.velocity;
                    return relativeVelocity.magnitude > 0.5f;
                }
                return false;
            }
        }

        public static bool inImmersiveDodge
        {
            get
            {
                if (!VHVRConfig.ImmersiveDodgeRoll() || Player.m_localPlayer == null || VRPlayer.vrPlayerInstance == null)
                {
                    return false;
                }
                return Player.m_localPlayer.InDodge() || VRPlayer.vrPlayerInstance.wasDodging;
            }
        }

        public static GameObject instance { get { return _instance; } }
        public static VRPlayer vrPlayerInstance => _vrPlayerInstance;
        public static bool attachedToPlayer = false;

        private static float? firstPersonHeightOffset = null;
        public static bool headPositionInitialized { get; private set; }
        private static bool bodyTrackingCaliberationPending;
        private static bool heightCaliberationPending = true;
        private static bool logHeightDiagnosticsPending;
        // While caliberating, set true if a forced (index > 0) tracker exists but has not yet
        // reported a valid pose, so caliberation retries until it comes online (or the
        // deadline passes). Handles the one-frame latency of a freshly created tracker.
        private static bool awaitingForcedTracker;
        private static float bodyTrackingCaliberationDeadline;
        // Role-based body tracking (default, no device-count limit).
        private static VRTrackingProvider bodyTrackingProvider;
        // TEMPORARY: set false to bypass SteamVR role resolution so the auto (0) case goes
        // straight to coordinate-based detection (for testing the heuristic in isolation).
        private const bool USE_ROLE_BASED_TRACKING = true;
        // Highest device index considered by coordinate-based auto-detection. Detection is
        // only a fallback for the auto (0) case when no SteamVR role is assigned, so the
        // legacy enumeration limit is fine; role-based tracking has no such limit.
        private const int MAX_AUTO_DETECT_INDEX = 32;
        // Legacy device-index trackers, used both for forced index overrides (index > 0)
        // and as the enumeration source for coordinate-based auto-detection. Indices 1..
        // MAX_AUTO_DETECT_INDEX are created eagerly so their poses are valid by caliberation;
        // higher forced indices are created on demand.
        private static readonly Dictionary<int, VRTrackedObject> legacyTrackers =
            new Dictionary<int, VRTrackedObject>();
        // Waist tracker transform resolved at caliberation time (role -> coordinate -> forced
        // index), cached so the per-frame accessors stay cheap. Null when no waist tracker.
        private static Transform resolvedHipTransform;

        public static Transform leftFoot { get; private set; }
        public static Transform rightFoot { get; private set; }

        // Foot tracking is configured (forced index or auto) AND both feet were resolved at caliberation. With auto
        // and no foot trackers found, caliberateFeet() leaves leftFoot/rightFoot unparented, stuck at a stale world
        // position; VHVRConfig.TrackFeet() alone would still pin the legs there. Caliberation itself keeps using
        // TrackFeet() so that a recenter retries detection.
        public static bool areFeetTracked =>
            VHVRConfig.TrackFeet() &&
            leftFoot != null && rightFoot != null &&
            leftFoot.parent != null && rightFoot.parent != null;

        /// <summary>
        /// Recenters the head position on the character body. Head position is re-initialized on all
        /// sorts of events (loading, respawning, attaching to a chair/ship/mount), most of which are
        /// poor moments to sample the player's standing height, so the height is only re-caliberated
        /// when recaliberateHeight is explicitly set - i.e. on a user-requested recentering.
        /// </summary>
        public static void RequestRecentering(bool recaliberateHeight = false)
        {
            headPositionInitialized = false;
            // The arrow key adjustment outlasts the automatic recenterings, e. g. on attaching to a chair or a mount.
            if (recaliberateHeight)
            {
                firstPersonOffset = Vector3.zero;
            }
            firstPersonHeightOffset = null;
            heightCaliberationPending |= recaliberateHeight;
            thirdPersonRecenteringRequestFrame = Time.frameCount;
        }

        // The frame in which a recentering was asked for that a third person view has yet to follow, if any.
        private static int? thirdPersonRecenteringRequestFrame;

        public static void RequestPelvisCaliberation()
        {
            bodyTrackingCaliberationPending = true;
            // Give forced trackers a few seconds to come online before giving up (covers the
            // latency between creating a tracker and it receiving its first valid pose).
            bodyTrackingCaliberationDeadline = Time.unscaledTime + 5f;
        }

        public static void DestroyVrik()
        {
            if (vrikRef == null)
            {
                return;
            }

            VrikCreator.DestroyTargets(vrikRef);
            Destroy(vrikRef);
            vrikRef = null;

            LogUtils.LogDebug("Destroyed local player stale VRIK");
        }

        void Awake()
        {
            Application.onBeforeRender -= onBeforeRender;
            Application.onBeforeRender += onBeforeRender;
            _vrPlayerInstance = this;
            _prefab = VRAssetManager.GetAsset<GameObject>(PLAYER_PREFAB_NAME);
            headPositionInitialized = false;
            firstPersonOffset = Vector3.zero;
            THIRD_PERSON_CONFIG_OFFSET = VHVRConfig.GetThirdPersonHeadOffset();
            ensurePlayerInstance();
            gameObject.AddComponent<VRControls>();
        }

        void Update()
        {
            // Here rather than in FixedUpdate, which doesn't run while the game is paused (e.g. in the menu in single
            // player, where the mirror mode is changed). The old flat screen camera would otherwise live on and keep
            // drawing a frozen image over the newly chosen eye mirror until the game is unpaused.
            UpdateThirdPersonCamera();
            if (!ensurePlayerInstance())
            {
                return;
            }
            if (ensureBodyTrackers())
            {
                var hip = hipTrackerTransform;
                hipTrackerRenderer.enabled =
                    hip != null &&
                    VHVRConfig.IsHipTrackingEnabled() &&
                    (Menu.IsVisible() || (FejdStartup.m_instance != null && FejdStartup.m_instance.isActiveAndEnabled));
                if (hip != null && hipTrackerRenderer.transform.parent != hip)
                {
                    hipTrackerRenderer.transform.SetParent(hip, worldPositionStays: false);
                    hipTrackerRenderer.transform.localPosition = Vector3.zero;
                    hipTrackerRenderer.transform.localRotation = Quaternion.identity;
                    hipTrackerRenderer.transform.localScale = Vector3.one * 0.125f;
                }
            }
            maybeUpdateHeadPosition();
            attachVrPlayerToWorldObject();
            enableCameras();
            checkAndSetHandsAndPointers();
            updateBodyTracking();
            updateVrik();
            // When dodge starts, we need to make sure that updateVrik() has been called first so that the head is no longer controlled by Vrik before doing any dodge-related camera rotation.
            maybeMoveVRPlayerDuringDodge();
            UpdateAmplifyOcclusionStatus();
            CheckSitRoomscale();
            CheckSneakRoomscale();

            // Vanilla game does not support attack when riding, so force initiate ranged attack here.
            MountedAttackUtils.CheckMountedMagicAndCrossbowAttack();

            if (timerLeft > 0)
            {
                timerLeft -= Time.deltaTime;
                leftHand.hapticAction.Execute(0f, 0.1f, 20f, 0.1f, VRInputSource.LeftHand);
            }
            if (timerRight > 0)
            {
                timerRight -= Time.deltaTime;
                rightHand.hapticAction.Execute(0f, 0.1f, 20f, 0.1f, VRInputSource.RightHand);
            }
        }

        // After every LateUpdate, so that the look input of this frame is in already, whichever order they ran in.
        private static void onBeforeRender()
        {
            MouseAim.UpdateView(_instance != null ? _instance.transform : null);
            CrosshairManager.instance.UpdateMouseAimCrosshair();
            ComfortVignette.OnBeforeRender();
        }

        void OnDestroy()
        {
            Application.onBeforeRender -= onBeforeRender;
            Camera.onPostRender -= OnCameraPostRender;
            if (_dodgingRoom != null)
            {
                Destroy(_dodgingRoom.gameObject);
            }
        }

        private void FixedUpdate()
        {
            if (BarberMirror.IsActive)
            {
                // The VRIK targets belong to the mirror until Update leaves it, which may come after the barber GUI
                // closes: unpausing in between would fail and lose track of the pause.
                return;
            }
            if (ShouldPauseMovement)
            {
                if (vrikEnabled() && !pausedMovement)
                {
                    VrikCreator.PauseLocalPlayerVrik();
                    pausedMovement = true;
                }
            }
            else
            {
                if (vrikEnabled() && pausedMovement)
                {
                    // Before unpausing, move the camera back to the position before the pause to prevent teleporting the player to the cuurent camera position.
                    _vrCameraRig.localPosition -= Vector3.ProjectOnPlane(roomscaleLocomotive - lastRoomscaleLocomotivePosition, Vector3.up);
                    lastRoomscaleLocomotivePosition = roomscaleLocomotive;
                    VrikCreator.UnpauseLocalPlayerVrik();
                    pausedMovement = false;
                }
                if (inFirstPerson)
                {
                    if (VHVRConfig.CharaterMovesWithHeadset())
                    {
                        DoRoomScaleMovement(Time.fixedDeltaTime);
                    }
                    gesturedLocomotionManager?.UpdateMovementFromGestures(Time.fixedDeltaTime);
                }
                else
                {
                    roomscaleMovement = Vector3.zero;
                }
            }
        }

        public static void StartSit()
        {
            startingSit = true;
            _isRoomscaleSneaking = false;
        }

        private void UpdateThirdPersonCamera()
        {
            if (!VHVRConfig.UseSeparateFlatscreenCamera())
            {
                if (_thirdPersonCamera != null)
                {
                    // Destroy the camera instead of merely deactivating it so that it is built anew
                    // whenever the user switches back to a third person mode. A deactivated one would
                    // resume from its stale position and smoothing velocity and keep the culling mask
                    // and clip planes that were copied from the VR camera when it was created.
                    // Destroying the whole object is necessary since enableThirdPersonCamera() creates
                    // a new one under the same name and the updater and its camera dot live on it.
                    Destroy(_thirdPersonCamera.gameObject);
                    _thirdPersonCamera = null;
                }
                return;
            }

            if (_thirdPersonCamera != null &&
                (VHVRConfig.UseStabilizedCameraOnFlatscreen() !=
                     (_thirdPersonCamera.GetComponent<StabilizedCameraUpdater>() != null) ||
                 (!VHVRConfig.UseFlatscreenPostEffects() &&
                     _thirdPersonCamera.GetComponent<PostProcessingBehaviour>() != null)))
            {
                // Either the mode switched between the stabilized camera and a third person one, which differ in
                // their updater and culling mask, or the post effects were just turned off. Rebuild the camera
                // rather than patching it up, so this doesn't have to track everything creating it set up.
                Destroy(_thirdPersonCamera.gameObject);
                _thirdPersonCamera = null;
            }

            if (_thirdPersonCamera == null)
            {
                enableThirdPersonCamera();
            }

            if (VHVRConfig.UseFlatscreenPostEffects())
            {
                // Retried every frame rather than done once when the camera is created: the VR camera's own post
                // processing is set up when it is attached to the player, which can happen after this camera
                // exists. The call returns immediately once the effects are in place.
                maybeCopyPostProcessingToFlatscreenCamera(_thirdPersonCamera);
            }
        }

        // Fixes an issue on Pimax HMDs that causes rotation to be incorrect:
        // See: https://www.reddit.com/r/Pimax/comments/qhkrfp/pimax_unity_xr_plugin_issue/
        private static void UpdateTrackedPoseDriverPoseSource()
        {
            var hmd = VRBackend.Active.Rig.Player?.hmdTransform;
            if (hmd == null)
            {
                // Throwing here would cut VRPlayer.Awake() short and leave the game without a VR camera.
                LogWarning("No HMD transform on the rig.");
                return;
            }
            var trackedPoseDriver = hmd.gameObject.GetComponent<TrackedPoseDriver>();
            if (trackedPoseDriver == null)
            {
                LogWarning("Null TrackedPoseDriver on HMD transform.");
            }
            else
            {
                LogInfo("Setting TrackedPoseDriver.poseSource to Head.");
                trackedPoseDriver.SetPoseSource(trackedPoseDriver.deviceType, TrackedPoseDriver.TrackedPose.Head);
            }
        }

        void maybeUpdateHeadPosition()
        {
            if (VHVRConfig.AllowHeadRepositioning())
            {
                if (Input.GetKeyDown(VHVRConfig.GetHeadForwardKey()))
                {
                    updateHeadOffset(new Vector3(0f, 0f, 0.1f));
                }
                if (Input.GetKeyDown(VHVRConfig.GetHeadBackwardKey()))
                {
                    updateHeadOffset(new Vector3(0f, 0f, -0.1f));
                }
                if (Input.GetKeyDown(VHVRConfig.GetHeadLeftKey()))
                {
                    updateHeadOffset(new Vector3(-0.1f, 0f, 0f));
                }
                if (Input.GetKeyDown(VHVRConfig.GetHeadRightKey()))
                {
                    updateHeadOffset(new Vector3(0.1f, 0f, 0f));
                }
                if (Input.GetKeyDown(VHVRConfig.GetHeadUpKey()))
                {
                    updateHeadOffset(new Vector3(0f, 0.1f, 0f));
                }
                if (Input.GetKeyDown(VHVRConfig.GetHeadDownKey()))
                {
                    updateHeadOffset(new Vector3(0f, -0.1f, 0f));
                }
            }
        }

        private void updateHeadOffset(Vector3 offset)
        {
            if (!attachedToPlayer)
            {
                return;
            }
            if (inFirstPerson)
            {
                firstPersonOffset += offset;
            }
            else
            {
                THIRD_PERSON_CONFIG_OFFSET += offset;
                VHVRConfig.UpdateThirdPersonHeadOffset(THIRD_PERSON_CONFIG_OFFSET);
            }
        }

        void UpdateAmplifyOcclusionStatus()
        {
            if (_vrCam == null || _vrCam.gameObject.GetComponent<AmplifyOcclusionEffect>() == null)
            {
                return;
            }
            var effect = _vrCam.gameObject.GetComponent<AmplifyOcclusionEffect>();
            effect.SampleCount = SampleCountLevel.Medium;
            effect.enabled = VHVRConfig.UseAmplifyOcclusion();
        }

        private void checkAndSetHandsAndPointers()
        {
            tryInitializeHands();
            if (leftHand != null)
            {
                leftHand.enabled = VHVRConfig.UseVrControls();
                leftHand.SetVisibility(leftHand.enabled && !vrikEnabled());
            }
            if (rightHand != null)
            {
                rightHand.enabled = VHVRConfig.UseVrControls();
                rightHand.SetVisibility(rightHand.enabled && !vrikEnabled());
            }
            // Next check whether the hands are active, and enable the appropriate pointer based
            // on what is available and what the options set as preferred. Disable the inactive pointer(s).
            if (handIsActive(leftHand, _leftPointer) && handIsActive(rightHand, _rightPointer))
            {
                // Both hands active, so choose preferred hand
                if (VHVRConfig.GetPreferredHand() == LEFT_HAND)
                {
                    setPointerActive(_leftPointer, true);
                    setPointerActive(_rightPointer, false);
                }
                else
                {
                    setPointerActive(_rightPointer, true);
                    setPointerActive(_leftPointer, false);
                }
            }
            else if (handIsActive(rightHand, _rightPointer))
            {
                setPointerActive(_rightPointer, true);
                setPointerActive(_leftPointer, false);
            }
            else if (handIsActive(leftHand, _leftPointer))
            {
                setPointerActive(_leftPointer, true);
                setPointerActive(_rightPointer, false);
            }
            else
            {
                setPointerActive(_leftPointer, false);
                setPointerActive(_rightPointer, false);
            }
        }

        private void tryInitializeHands()
        {
            // First try and initialize both hands and pointer scripts
            if (leftHand == null || _leftPointer == null)
            {
                leftHand = getHand(LEFT_HAND, _instance);
                if (leftHand != null)
                {
                    // Once per hand: a rig without laser pointers comes through here every frame.
                    if (leftHandBone == null || leftHandBone.parent != leftHand.transform)
                    {
                        (leftHandBone = new GameObject().transform).parent = leftHand.transform;
                        leftHandBone.localPosition = VrikCreator.leftUnequippedPosition;
                        leftHandBone.localRotation = VrikCreator.leftUnequippedRotation;
                    }
                    _leftPointer = VRBackend.Active.Rig.GetPointer(leftHand.gameObject);
                    if (_leftPointer != null)
                    {
                        _leftPointer.raycastLayerMask = LayerUtils.UI_PANEL_LAYER_MASK;
                    }
                }
            }
            if (rightHand == null || _rightPointer == null)
            {
                rightHand = getHand(RIGHT_HAND, _instance);
                if (rightHand != null)
                {
                    // Once per hand: a rig without laser pointers comes through here every frame.
                    if (rightHandBone == null || rightHandBone.parent != rightHand.transform)
                    {
                        (rightHandBone = new GameObject().transform).parent = rightHand.transform;
                        rightHandBone.localPosition = VrikCreator.rightUnequippedPosition;
                        rightHandBone.localRotation = VrikCreator.rightUnequippedRotation;
                    }
                    _rightPointer = VRBackend.Active.Rig.GetPointer(rightHand.gameObject);
                    if (_rightPointer != null)
                    {
                        _rightPointer.raycastLayerMask = LayerUtils.UI_PANEL_LAYER_MASK;
                    }
                }
            }
        }

        // Sets the given pointer active if "active" parameter is true
        // and laser pointers should currently be active.
        private void setPointerActive(VRLaserPointer p, bool active)
        {
            if (p == null)
            {
                return;
            }
            p.setUsePointer(active && shouldLaserPointersBeActive());
            p.setVisible(p.pointerIsActive() && Cursor.visible);
        }

        private bool shouldLaserPointersBeActive()
        {
            bool isInPlaceMode = (getPlayerCharacter() != null) && getPlayerCharacter().InPlaceMode();
            return VHVRConfig.UseVrControls() && (Cursor.visible || isInPlaceMode);
        }

        // Returns true if both the hand and pointer are not null
        // and the hand is active
        private static bool handIsActive(VRHand h, VRLaserPointer p)
        {
            if (h == null || p == null)
            {
                return false;
            }
            return h.enabled && h.isActive && h.isPoseValid;
        }

        private VRHand getHand(string hand, GameObject playerInstance)
        {
            foreach (VRHand h in VRBackend.Active.Rig.GetHands(playerInstance))
            {
                if (h.gameObject.name == hand)
                {
                    return h;
                }
            }
            return null;
        }

        private bool ensurePlayerInstance()
        {
            if (_instance == null)
            {
                // Need to create an instance of the Player prefab
                if (_prefab == null)
                {
                    LogError("SteamVR Player Prefab is not loaded!");
                    return false;
                }
                _instance = VRBackend.Active.Rig.CreateRig(_prefab);
                // Rigid bodies built into the SteamVR Player prefab will
                // cause problems and we don't actually need them for anything,
                // so disable all of them.
                if (_instance != null)
                {
                    DisableRigidBodies(_instance);
                    UpdateTrackedPoseDriverPoseSource();
                    gameObject.GetOrAddComponent<Pose>();
                    gameObject.GetOrAddComponent<InterhandItemTransfer>();
                    gameObject.GetOrAddComponent<HeldConsumable>();
                }
            }
            return _instance != null;
        }

        private bool ensureBodyTrackers()
        {
            if (bodyTrackingProvider != null)
            {
                return true;
            }

            if (_vrCam == null || _vrCam.transform.parent == null)
            {
                return false;
            }

            bodyTrackingProvider = VRBackend.Active.Rig.AddBodyTracking(_vrCameraRig.gameObject);
            bodyTrackingProvider.Initialize(_vrCameraRig);

            // Pre-create the legacy trackers used for coordinate-based auto-detection so their
            // poses are valid by the time caliberation reads them.
            for (int i = 1; i <= MAX_AUTO_DETECT_INDEX; i++)
            {
                GetOrCreateLegacyTracker(i);
            }

            // Parenting to the actual waist tracker happens during caliberation (and the
            // renderer is reparented each frame in Update), once a tracker is available.
            trackedPelvis = new GameObject().transform;
            pelvis = new GameObject().transform;
            pelvis.parent = trackedPelvis;

            hipTrackerRenderer = GameObject.CreatePrimitive(PrimitiveType.Cube).GetComponent<MeshRenderer>();
            // Only there to be seen. Under the hip tracker it is inside the camera rig and with it part of the player
            // character, whose rigidbody a collider would become a solid part of.
            Destroy(hipTrackerRenderer.GetComponent<Collider>());
            hipTrackerRenderer.gameObject.layer = LayerUtils.getWorldspaceUiLayer();
            hipTrackerRenderer.transform.localScale = new Vector3(0.125f, 0.125f, 0.125f);
            hipTrackerRenderer.material = Instantiate(VRAssetManager.GetAsset<Material>("Unlit"));
            hipTrackerRenderer.material.color = new Vector4(0.5f, 0.5f, 0, 0.5f);
            hipTrackerRenderer.receiveShadows = false;

            RequestPelvisCaliberation();

            return true;
        }

        // Resolves the configured device index for a joint into a tracker-following transform:
        //   index  < 0 : joint not in use (null)
        //   index == 0 : auto -- prefer the SteamVR role, fall back to coordinate detection
        //   index  > 0 : force the tracker at that specific device index (auto where the runtime has no such indices)
        // For feet, hip is the resolved waist transform and exclude is the other foot's
        // transform, both used only by coordinate detection. Pass null for the hip case.
        private static Transform ResolveJointTransform(BodyJoint joint, int index, Transform hip, Transform exclude)
        {
            if (index > 0 && VRBackend.Active.SupportsTrackerIndices)
            {
                var forced = GetOrCreateLegacyTracker(index);
                if (forced == null || !forced.isValid)
                {
                    // Tracker may have just been created this frame, or the device may not be
                    // online yet; signal caliberation to retry rather than fall back.
                    awaitingForcedTracker = true;
                    return null;
                }
                return forced.transform;
            }
            var role = USE_ROLE_BASED_TRACKING && bodyTrackingProvider != null ? bodyTrackingProvider.GetJointTransform(joint) : null;
            if (role != null)
            {
                LogUtils.LogInfo("Detected tracker for role " + joint);
                return role;
            }
            LogUtils.LogInfo("Detecting tracker for role " + joint + " using coordinates...");
            return joint == BodyJoint.Waist ? DetectHipTransform() : DetectFootTransform(hip, exclude);
        }

        // Coordinate-based waist detection (fallback for auto when no role is assigned):
        // the lowest valid tracker that is near and not far below the head.
        private static Transform DetectHipTransform()
        {
            var cam = vrPlayerInstance?._vrCam;
            if (cam == null)
            {
                return null;
            }
            VRTrackedObject best = null;
            foreach (var entry in legacyTrackers)
            {
                if (entry.Key > MAX_AUTO_DETECT_INDEX)
                {
                    continue;
                }
                var t = entry.Value;
                if (t == null || !t.isValid ||
                    t.transform.localPosition.y - cam.transform.localPosition.y < -0.8f ||
                    Vector3.Distance(t.transform.position, cam.transform.position) > 1.5f)
                {
                    continue;
                }
                if (best == null || t.transform.localPosition.y < best.transform.localPosition.y)
                {
                    best = t;
                }
            }
            return best == null ? null : best.transform;
        }

        // Coordinate-based foot detection (fallback for auto when no role is assigned):
        // the lowest valid tracker below the hip, excluding the hip and the other foot.
        private static Transform DetectFootTransform(Transform hip, Transform exclude)
        {
            if (hip == null)
            {
                return null;
            }
            VRTrackedObject best = null;
            foreach (var entry in legacyTrackers)
            {
                if (entry.Key > MAX_AUTO_DETECT_INDEX)
                {
                    continue;
                }
                var t = entry.Value;
                if (t == null || !t.isValid ||
                    t.transform == hip || t.transform == exclude ||
                    t.transform.localPosition.y > hip.localPosition.y)
                {
                    continue;
                }
                if (best == null ||
                    (Vector3.Distance(t.transform.localPosition, hip.localPosition) < 2 &&
                     t.transform.localPosition.y < best.transform.localPosition.y))
                {
                    best = t;
                }
            }
            return best == null ? null : best.transform;
        }

        // Returns (creating if needed) the legacy index-based tracker for a device index.
        // The device index is assigned directly rather than via VRTrackedObject.
        // SetDeviceIndex, which would silently reject indices above 16 (its EIndex cap), so
        // a forced index override works for high-index trackers too.
        private static VRTrackedObject GetOrCreateLegacyTracker(int deviceIndex)
        {
            var rig = vrPlayerInstance?._vrCameraRig;
            if (deviceIndex <= 0 || rig == null)
            {
                return null;
            }
            if (!legacyTrackers.TryGetValue(deviceIndex, out var tracker) || tracker == null)
            {
                tracker = VRBackend.Active.Rig.AddTrackedObject(new GameObject("VHVR_LegacyTracker_" + deviceIndex));
                tracker.transform.parent = rig;
                tracker.index = deviceIndex;
                legacyTrackers[deviceIndex] = tracker;
            }
            return tracker;
        }

        private void enableCameras()
        {
            if (_vrCam == null || !_vrCam.enabled)
            {
                if (_thirdPersonCamera != null)
                {
                    // Since enableThirdPersonCamera() creates a new object under the same name,
                    // It is necessary to destroy the entire object to prevent accumulating objects
                    // named FollowCamera.
                    Destroy(_thirdPersonCamera.gameObject);
                    _thirdPersonCamera = null;
                }
                enableVrCamera();
            }
            else
            {
                _vrCam.nearClipPlane = VHVRConfig.GetNearClipPlane();
            }
            if (_handsCam == null || !_handsCam.enabled)
            {
                enableHandsCamera();
            }
            bool mergeUi = _handsCam != null && _vrCam != null;
            if (mergeUi)
            {
                // The merged GUI panel is drawn by a command buffer at a forward rendering event.
                if (_handsCam.renderingPath != RenderingPath.Forward)
                {
                    _handsCam.renderingPath = RenderingPath.Forward;
                }
            }
            applyUiCameraMerge(mergeUi);
            LeanUiCameras.Apply(VRGUI.uiPanelCamera);
            LeanUiCameras.Apply(CameraUtils.existingWorldspaceUiCamera);
            if (_skyboxCam == null || !_skyboxCam.enabled)
            {
                enableSkyboxCamera();
            }
        }

        // Merged UI cameras: the hands camera also draws the world space UI layer and, through VRGUI's command
        // buffer, the GUI panel, while VRUICamera and WorldSpaceUiCamera are switched off. Each of those culled the
        // whole scene and its lights once per eye to draw a few quads. Their objects stay, switched off, since their
        // transforms (children of the VR camera) are what the HUD, crosshair and enemy bars face and parent to.
        // Runs in Update, between frames: never while the cameras render (see VRGUI.updateUiPanelCameraAnchoring()).
        private void applyUiCameraMerge(bool merge)
        {
            Camera mergedCamera = merge ? _handsCam : null;
            if (mergedCamera != _mergedUiCamera)
            {
                LogInfo(merge ?
                    "Merged UI cameras: the GUI panel and the world space UI are drawn by " + CameraUtils.HANDS_CAMERA + "; " +
                    CameraUtils.VR_UI_CAMERA + " and " + CameraUtils.WORLD_SPACE_UI_CAMERA + " are off." :
                    "Merged UI cameras: back to " + CameraUtils.VR_UI_CAMERA + " and " + CameraUtils.WORLD_SPACE_UI_CAMERA + ".");
            }
            _mergedUiCamera = mergedCamera;
            VRGUI.SetPanelDrawingCamera(mergedCamera);
            // Every frame while merged, since any of these cameras may be made (again) later; put back only by this.
            if (merge || _uiCamerasMergedOff)
            {
                if (_handsCam != null)
                {
                    int handsMask = merge ?
                        LayerUtils.HANDS_LAYER_MASK | LayerUtils.WORLDSPACE_UI_LAYER_MASK : LayerUtils.HANDS_LAYER_MASK;
                    if (_handsCam.cullingMask != handsMask)
                    {
                        _handsCam.cullingMask = handsMask;
                    }
                }
                setCameraEnabled(VRGUI.uiPanelCamera, !merge);
                setCameraEnabled(CameraUtils.existingWorldspaceUiCamera, !merge);
                _uiCamerasMergedOff = merge;
            }
        }

        private static void setCameraEnabled(Camera camera, bool enabled)
        {
            if (camera != null && camera.enabled != enabled)
            {
                camera.enabled = enabled;
            }
        }

        private void enableVrCamera()
        {
            if (_instance == null)
            {
                LogError("Cannot enable VR Camera with null SteamVR Player instance.");
                return;
            }
            Camera mainCamera = CameraUtils.getCamera(CameraUtils.MAIN_CAMERA);
            if (mainCamera == null)
            {
                LogError("Main Camera is null.");
                return;
            }
            Camera vrCam = CameraUtils.getCamera(CameraUtils.VR_CAMERA);
            CameraUtils.copyCamera(mainCamera, vrCam);
            maybeCopyPostProcessingEffects(vrCam, mainCamera);
            maybeAddAmplifyOcclusion(vrCam);
            // Prevent visibility of the head
            vrCam.nearClipPlane = VHVRConfig.GetNearClipPlane();
            MainCameraFarClipPlane = mainCamera.farClipPlane;
            // Turn off rendering the UI panel layer. We need to capture
            // it in a camera of higher depth so that it
            // is rendered on top of everything else. (except hands)
            vrCam.cullingMask &= ~(1 << LayerUtils.getUiPanelLayer());
            vrCam.cullingMask &= ~(1 << LayerMask.NameToLayer("UI"));
            vrCam.cullingMask &= ~(1 << LayerUtils.getHandsLayer());
            vrCam.cullingMask &= ~(1 << LayerUtils.getWorldspaceUiLayer());
            vrCam.cullingMask &= ~(1 << LayerUtils.CHARARCTER_TRIGGER);
            mainCamera.enabled = false;
            AudioListener mainCamListener = mainCamera.GetComponent<AudioListener>();
            if (mainCamListener != null)
            {
                LogDebug("Destroying MainCamera AudioListener");
                DestroyImmediate(mainCamListener);
            }
            //Add fade component to camera for transition handling
            _fadeManager = vrCam.gameObject.AddComponent<FadingManager>();
            if (vrCam.GetComponent<ComfortVignette>() == null)
            {
                vrCam.gameObject.AddComponent<ComfortVignette>();
            }
            _instance.SetActive(true);
            vrCam.enabled = true;
            _vrCam = vrCam;
            // A rebuilt VR camera has to render to the headset again before the flat screen camera may copy it.
            _vrCamHasRenderedStereo = false;
            Camera.onPostRender -= OnCameraPostRender;
            Camera.onPostRender += OnCameraPostRender;
            _vrCameraRig = vrCam.transform.parent;
            gesturedLocomotionManager = new GesturedLocomotionManager();

            _fadeManager.OnFadeToWorld += () => {
                //Recenter
                VRPlayer.headPositionInitialized = false;
                VRPlayer.vrPlayerInstance?.ResetRoomscaleCamera();
            };
        }

        // Create a camera and assign its culling mask
        // to the unused layer. Assign depth to be higher
        // than the UI panel depth to ensure they are drawn
        // on top of the GUI.
        private void enableHandsCamera()
        {
            Camera vrCam = CameraUtils.getCamera(CameraUtils.VR_CAMERA);
            if (vrCam == null || vrCam.gameObject == null)
            {
                return;
            }
            LogDebug("Enabling Hands Camera");
            GameObject handsCameraObject = new GameObject(CameraUtils.HANDS_CAMERA);
            Camera handsCamera = handsCameraObject.AddComponent<Camera>();
            handsCamera.CopyFrom(CameraUtils.getCamera(CameraUtils.VR_CAMERA));
            // CopyFrom carries over the eye views that EyeSeparationScaler may have set on the VR camera, and they
            // would stay frozen here since nothing updates them on this camera.
            handsCamera.ResetStereoViewMatrices();
            handsCamera.depth = 4;
            handsCamera.clearFlags = CameraClearFlags.Depth;
            handsCamera.cullingMask = LayerUtils.HANDS_LAYER_MASK;
            handsCamera.transform.SetParent(vrCam.transform);
            handsCamera.enabled = true;
            _handsCam = handsCamera;
        }

        private void OnCameraPostRender(Camera camera)
        {
            if (camera == null || camera != _vrCam || !camera.stereoEnabled)
            {
                return;
            }
            _vrCamHasRenderedStereo = true;
            Camera.onPostRender -= OnCameraPostRender;
        }

        private void enableThirdPersonCamera()
        {
            // Use the VR camera only once enableVrCamera() has set it up and XR has rendered it to the headset.
            // Looking it up by name instead would find the SteamVR prefab's camera as soon as the prefab is
            // instantiated, and Update() runs this before enableCameras(), so the flat screen camera could be copied
            // from a half built VR camera.
            Camera vrCam = _vrCam;
            if (vrCam == null || !vrCam.enabled || !vrCam.stereoEnabled || !_vrCamHasRenderedStereo)
            {
                return;
            }

            string sceneName = SceneManager.GetActiveScene().name;
            if (sceneName != START_SCENE && !attachedToPlayer)
            {
                // Do not create the flat screen camera in the world until the VR camera is attached to the player,
                // as a precaution against the projection matrix of the VR camera becoming wrong. This window opens both while spawning after death and at game start: the flat screen
                // camera is a scene object, so loading the world destroys the one created in the main menu, and
                // Update() would otherwise rebuild it right away while the player is still spawning. An existing
                // camera is left alone when the VR camera detaches (e.g. in bed or in a cutscene), only creating
                // one waits. The main menu still gets one, looking at the UI panel (see ThirdPersonCameraUpdater).
                return;
            }

            LogDebug("Enabling third person camera (scene: " + sceneName + ")");
            // Built on an inactive object so the camera is never an enabled stereo camera, which is what
            // AddComponent<Camera>() and CopyFrom(vrCam) would otherwise leave it as until stereoTargetEye is set
            // below. It is activated once fully set up.
            var thirdPersonCameraObject = new GameObject(CameraUtils.FOLLOW_CAMERA);
            thirdPersonCameraObject.SetActive(false);
            _thirdPersonCamera = thirdPersonCameraObject.AddComponent<Camera>();
            _thirdPersonCamera.CopyFrom(vrCam);
            // CopyFrom also copies vrCam's projection matrix as an explicitly set one, i. e. the off-axis XR eye
            // projection, carrying the eye texture's vertical convention. Unlike the hands and world space UI
            // cameras, which stay stereo and let XR drive their projection, this one renders the flat screen
            // monoscopically (see stereoTargetEye below), where that matrix shows up vertically flipped. Resetting
            // it lets the camera derive its own projection from the field of view and aspect set further down,
            // both of which an explicitly set projection matrix would otherwise override.
            _thirdPersonCamera.ResetProjectionMatrix();
            // The same goes for the other matrices CopyFrom can carry over from the XR camera.
            _thirdPersonCamera.ResetWorldToCameraMatrix();
            _thirdPersonCamera.ResetCullingMatrix();
            _thirdPersonCamera.ResetStereoProjectionMatrices();
            _thirdPersonCamera.ResetStereoViewMatrices();
            _thirdPersonCamera.targetTexture = null;
            _thirdPersonCamera.depth = 5;
            // Unlike the VR camera, this camera draws the world space UI in its own (deferred) pass. Deferred lighting
            // leaves the stencil buffer non-zero over geometry, and the vanilla bar fill material ("lithud") only draws
            // where the stencil is 0, so health and stamina bars looked empty unless sky was behind them.
            _thirdPersonCamera.clearStencilAfterLightingPass = true;
            bool isStabilizedCamera = VHVRConfig.UseStabilizedCameraOnFlatscreen();
            if (!isStabilizedCamera)
            {
                // Borrow the character trigger layer to render headgears which should be hidden for the VR camera.
                // The stabilized camera sits between the eyes like the VR camera does, so it has to hide the same
                // things the VR camera hides, or the player's own head and helmet fill the view.
                _thirdPersonCamera.cullingMask |= (1 << LayerUtils.CHARARCTER_TRIGGER);
            }
            _thirdPersonCamera.cullingMask |= (1 << LayerUtils.getUiPanelLayer());
            _thirdPersonCamera.cullingMask |= (1 << LayerUtils.getWorldspaceUiLayer());
            _thirdPersonCamera.transform.position = vrCam.transform.position;
            _thirdPersonCamera.stereoTargetEye = StereoTargetEyeMask.None;
            _thirdPersonCamera.enabled = true;
            if (isStabilizedCamera)
            {
                _thirdPersonCamera.gameObject.AddComponent<StabilizedCameraUpdater>();
            }
            else
            {
                _thirdPersonCamera.gameObject.AddComponent<ThirdPersonCameraUpdater>();
            }
            // The updaters keep applying this as well, so that changing the setting takes effect immediately.
            _thirdPersonCamera.fieldOfView = VHVRConfig.FlatscreenFieldOfView();
            _thirdPersonCamera.ResetAspect();
            thirdPersonCameraObject.SetActive(true);
        }

        // Search for the original skybox cam, if found, copy it, disable it,
        // and make new camera child of VR camera
        private void enableSkyboxCamera()
        {
            Camera originalSkyboxCamera = CameraUtils.getCamera(CameraUtils.SKYBOX_CAMERA);
            if (originalSkyboxCamera == null || originalSkyboxCamera.gameObject == null)
            {
                return;
            }
            Camera vrCam = CameraUtils.getCamera(CameraUtils.VR_CAMERA);
            if (vrCam == null || vrCam.gameObject == null)
            {
                return;
            }
            GameObject vrSkyboxCamObj = new GameObject(CameraUtils.VRSKYBOX_CAMERA);
            Camera vrSkyboxCam = vrSkyboxCamObj.AddComponent<Camera>();
            vrSkyboxCam.CopyFrom(originalSkyboxCamera);
            vrSkyboxCam.depth = -2;
            vrSkyboxCam.transform.SetParent(vrCam.transform);
            originalSkyboxCamera.enabled = false;
            vrSkyboxCam.enabled = true;
            _skyboxCam = vrSkyboxCam;
        }

        private void attachVrPlayerToWorldObject()
        {
            if (shouldAttachToPlayerCharacter())
            {
                BarberMirror.Exit();
                updateZoomLevel();
                attachVrPlayerToPlayerCharacter();
            }
            else if (BarberMirror.ShouldBeActive(vrikRef) && ensurePlayerInstance())
            {
                attachVrPlayerToBarberMirror();
            }
            else
            {
                BarberMirror.Exit();
                attachVrPlayerToMainCamera();
            }
        }

        // The rig keeps the place BarberMirror gives it, the mirror is not entered anew on every update.
        private void attachVrPlayerToBarberMirror()
        {
            if (BarberMirror.IsActive)
            {
                return;
            }
            setHeadVisibility(true);
            _instance.transform.SetParent(getPlayerCharacter().transform, false);
            attachedToPlayer = false;
            headPositionInitialized = false;
            BarberMirror.Enter(vrikRef, getPlayerCharacter(), _instance.transform, _vrCam.transform);
            // BarberMirror leaves the VRIK paused, for the usual unpausing to restore it once the mirror is left.
            pausedMovement = true;
        }

        private void updateZoomLevel()
        {
            if (!canAdjustCameraDistance())
            {
                return;
            }
            float mouseScroll = Input.GetAxis("Mouse ScrollWheel");
            if (mouseScroll == 0f)
            {
                return;
            }
            if (VHVRConfig.UseVrControls())
            {
                // With motion controls the mouse is free for whoever watches the flat screen, so the wheel zooms that
                // view and leaves the VR one alone.
                zoomFlatscreenCamera(mouseScroll > 0f);
            }
            else
            {
                zoomCamera(mouseScroll > 0f);
            }
        }

        // Treats the stabilized camera as the closest step of the follow camera's zoom, so that scrolling in past the
        // shortest follow distance moves the view into the player's eyes, and scrolling out of it comes back out.
        private static void zoomFlatscreenCamera(bool zoomIn)
        {
            const float DISTANCE_STEP = 0.1f;
            float minDistance = VHVRConfig.MinFollowCameraDistance();
            if (VHVRConfig.UseFollowCameraOnFlatscreen())
            {
                float distance = VHVRConfig.FollowCameraDistance();
                if (!zoomIn)
                {
                    VHVRConfig.SetFollowCameraDistance(distance + DISTANCE_STEP);
                }
                else if (distance > minDistance)
                {
                    // Stops at the shortest distance rather than going straight on into the stabilized camera, so
                    // that a quick scroll in doesn't overshoot the whole follow range.
                    VHVRConfig.SetFollowCameraDistance(Mathf.Max(distance - DISTANCE_STEP, minDistance));
                }
                else
                {
                    VHVRConfig.SetFollowOrStabilizedMirrorMode(stabilized: true);
                }
            }
            else if (VHVRConfig.UseStabilizedCameraOnFlatscreen() && !zoomIn)
            {
                VHVRConfig.SetFollowCameraDistance(minDistance);
                VHVRConfig.SetFollowOrStabilizedMirrorMode(stabilized: false);
            }
        }

        private void zoomCamera(bool zoomIn)
        {
            switch (_headZoomLevel)
            {
                case HeadZoomLevel.FirstPerson:
                    _headZoomLevel = zoomIn ? HeadZoomLevel.FirstPerson : HeadZoomLevel.ThirdPerson0;
                    break;
                case HeadZoomLevel.ThirdPerson0:
                    _headZoomLevel = zoomIn ? HeadZoomLevel.FirstPerson : HeadZoomLevel.ThirdPerson1;
                    break;
                case HeadZoomLevel.ThirdPerson1:
                    _headZoomLevel = zoomIn ? HeadZoomLevel.ThirdPerson0 : HeadZoomLevel.ThirdPerson2;
                    break;
                case HeadZoomLevel.ThirdPerson2:
                    _headZoomLevel = zoomIn ? HeadZoomLevel.ThirdPerson1 : HeadZoomLevel.ThirdPerson3;
                    break;
                case HeadZoomLevel.ThirdPerson3:
                    _headZoomLevel = zoomIn ? HeadZoomLevel.ThirdPerson2 : HeadZoomLevel.ThirdPerson3;
                    break;
            }
        }

        private static Vector3 getHeadOffset(HeadZoomLevel headZoomLevel)
        {
            switch (headZoomLevel)
            {
                case HeadZoomLevel.FirstPerson:
                    return firstPersonOffset;
                case HeadZoomLevel.ThirdPerson0:
                    return THIRD_PERSON_0_OFFSET + THIRD_PERSON_CONFIG_OFFSET;
                case HeadZoomLevel.ThirdPerson1:
                    return THIRD_PERSON_1_OFFSET + THIRD_PERSON_CONFIG_OFFSET;
                case HeadZoomLevel.ThirdPerson2:
                    return THIRD_PERSON_2_OFFSET + THIRD_PERSON_CONFIG_OFFSET;
                case HeadZoomLevel.ThirdPerson3:
                    return THIRD_PERSON_3_OFFSET + THIRD_PERSON_CONFIG_OFFSET;
                default:
                    return firstPersonOffset;
            }
        }

        // Some logic from GameCamera class
        private bool canAdjustCameraDistance()
        {
            return !IsClickableGuiOpen &&
                (!Chat.instance || !Chat.instance.HasFocus()) &&
                !Console.IsVisible() &&
                attachedToPlayer &&
                !getPlayerCharacter().InCutscene() &&
                !getPlayerCharacter().InPlaceMode();
        }

        private bool shouldAttachToPlayerCharacter()
        {
            return getPlayerCharacter() != null &&
                SceneManager.GetActiveScene().name != START_SCENE &&
                ensurePlayerInstance() &&
                !getPlayerCharacter().InCutscene() &&
                !getPlayerCharacter().IsDead() &&
                !getPlayerCharacter().InBed() &&
                !BarberMirror.IsUsingStation();
        }

        private void attachVrPlayerToPlayerCharacter()
        {
            Player playerCharacter = getPlayerCharacter();
            if (playerCharacter == null)
            {
                LogError("Player character is null. Cannot attach!");
                return;
            }
            if (!ensurePlayerInstance())
            {
                LogError("SteamVR Player instance is null. Cannot attach!");
                return;
            }
            _instance.transform.SetParent(playerCharacter.transform, false);
            _instance.transform.localScale = Vector3.one / VrikCreator.ROOT_SCALE;
            attachedToPlayer = true;

            maybeExitDodge();

            maybeCaliberatePlayerHeight();
            maybeInitHeadPosition(playerCharacter);
            if (bodyTrackingCaliberationPending)
            {
                caliberateBodyTracking();
                if (!bodyTrackingCaliberationPending)
                {
                    initialRoomscaleLocomotiveOffsetFromHead = roomscaleLocomotive - vrCam.transform.localPosition;
                }
            }
            else
            {
                initialRoomscaleLocomotiveOffsetFromHead = Vector3.zero;
            }
            float firstPersonAdjust = inFirstPerson ? (float) firstPersonHeightOffset : getThirdPersonHeightOffset(playerCharacter);
            // Update the position with the first person adjustment calculated in init phase
            _instance.transform.localPosition = getDesiredLocalPosition(playerCharacter) // Base Positioning
                + (firstPersonAdjust // Offset from calibration on tracking recenter
                + getHeadHeightAdjust(playerCharacter)) * Vector3.up;
            maybeLogHeightDiagnostics(playerCharacter);

            // The offsets below are relative to where the view faces, which is where the character faces unless
            // MouseAim holds the view while the mouse turns the character.
            Quaternion viewRotation = MouseAim.ViewRotationFromCharacter;
            float aimViewDistance = 0;
            if (inAimView)
            {
                setPlayerVisualsOffset(playerCharacter.transform, Vector3.zero);
                aimViewDistance = placeAimView(playerCharacter);
            }
            else if (_headZoomLevel != HeadZoomLevel.FirstPerson)
            {
                _instance.transform.localPosition += viewRotation * (getHeadOffset(_headZoomLevel) // Player controlled offset (zeroed on tracking reset)
                            + Vector3.forward * NECK_OFFSET); // Move slightly forward to position on neck
                setPlayerVisualsOffset(playerCharacter.transform, Vector3.zero);
                pullThirdPersonViewInFrontOfObstruction(playerCharacter);
            }
            else
            {
                var offset = -getHeadOffset(_headZoomLevel); // Player controlled offset (zeroed on recentering by the player)
                if (playerCharacter.IsSitting())
                {
                    if (playerCharacter.IsAttached())
                    {
                        _instance.transform.localPosition += viewRotation * Vector3.forward * 0.33f;
                    }
                    offset += Vector3.forward * 0.0625f; // Move slightly backward to position on neck;
                }
                else if (!areFeetTracked)
                {
                    offset -= Vector3.forward * NECK_OFFSET; // Move slightly forward to position on neck
                }
                setPlayerVisualsOffset(playerCharacter.transform, viewRotation * offset);
            }
            smoothViewTransition(playerCharacter);
            // The head is hidden while the view is inside it or close to it. Gliding there, it stays until the view
            // gets to it rather than vanish in plain sight.
            bool isViewAtHead = inFirstPerson || (inAimView && aimViewDistance <= HEAD_HIDING_DISTANCE);
            setHeadVisibility(!isViewAtHead || viewTransitionRemainingDistance > HEAD_HIDING_DISTANCE);
        }

        // Puts the rig, which is where a first person view would have it, where the aim view has it (see inAimView):
        // behind the first person view point along the aim, by a share of how far out the view is zoomed, and a
        // little above that. Being close to the line of the aim, it keeps the shot near the crosshair, and it moves
        // with the aim for as long as that changes.
        //
        // Returns how far the view is from the first person view point, in world space.
        private float placeAimView(Player playerCharacter)
        {
            if (AIM_VIEW_DISTANCE_SCALE <= 0)
            {
                return 0;
            }
            Vector3 firstPersonPosition = _instance.transform.position;
            // In the character's local space, like the zoom offsets are.
            _instance.transform.localPosition -=
                playerCharacter.transform.InverseTransformDirection(MouseAim.Forward) *
                (getHeadOffset(_headZoomLevel).magnitude * AIM_VIEW_DISTANCE_SCALE);
            _instance.transform.position += MouseAim.Rotation * Vector3.up * AIM_VIEW_HEIGHT_OFFSET;
            pullThirdPersonViewInFrontOfObstruction(playerCharacter);
            return Vector3.Distance(_instance.transform.position, firstPersonPosition);
        }

        // Has the view glide to where a change of zoom level puts it, e. g. into first person and back out when a
        // bow is drawn, rather than jump there. To be called every frame once the camera rig is placed.
        private void smoothViewTransition(Player playerCharacter)
        {
            HeadZoomLevel zoomLevel = _headZoomLevel;
            bool isInAimView = inAimView;
            Vector3 offsetFromCharacter = _instance.transform.position - playerCharacter.transform.position;
            // Not after a break, e. g. when the view comes back from a cutscene to wherever it belongs now.
            if (lastViewTransitionFrame == Time.frameCount - 1 &&
                (zoomLevel != lastTransitionHeadZoomLevel || isInAimView != lastTransitionInAimView))
            {
                viewTransitionStartOffset = lastViewOffsetFromCharacter - offsetFromCharacter;
                viewTransitionElapsedTime = 0;
            }
            lastTransitionHeadZoomLevel = zoomLevel;
            lastTransitionInAimView = isInAimView;
            lastViewTransitionFrame = Time.frameCount;

            viewTransitionRemainingDistance = 0;
            if (viewTransitionElapsedTime < VIEW_TRANSITION_TIME)
            {
                viewTransitionElapsedTime += Time.unscaledDeltaTime;
                float remaining = 1 - Mathf.SmoothStep(0, 1, viewTransitionElapsedTime / VIEW_TRANSITION_TIME);
                viewTransitionRemainingDistance = viewTransitionStartOffset.magnitude * remaining;
                offsetFromCharacter += viewTransitionStartOffset * remaining;
                _instance.transform.position = playerCharacter.transform.position + offsetFromCharacter;
            }
            lastViewOffsetFromCharacter = offsetFromCharacter;
        }

        // Like vanilla's third person camera, moves the view towards the character when something comes between the
        // two, instead of leaving the player looking at the back of a wall. The rig's position is rebuilt from the
        // zoom offset every frame, so the shift doesn't accumulate and the view goes back out once the way is clear.
        //
        // What is kept in front of the obstruction is where the view is centered, i. e. where the headset was when
        // the view was last recentered, and not the headset itself: holding that to the line from the character
        // would take away its freedom to move for as long as something is in the way.
        private void pullThirdPersonViewInFrontOfObstruction(Player playerCharacter)
        {
            // The point above the character where the first person view would be, taken from the character's own
            // transform so that nothing the view does can move where the test starts.
            Vector3 subject = playerCharacter.transform.TransformPoint(getDesiredLocalPosition(playerCharacter));
            Vector3 viewCenter =
                _instance.transform.position +
                _instance.transform.up * (rawCaliberatedEyeHeight * _instance.transform.lossyScale.y);
            Vector3 clampedViewCenter = CameraObstructionUtils.ClampToAvoidObstruction(subject, viewCenter);
            _instance.transform.position += clampedViewCenter - viewCenter;
        }

        //Moves all the effects and the meshes that compose the player, doesn't move the Rigidbody
        private void setPlayerVisualsOffset(Transform playerTransform, Vector3 offset)
        {
            for (int i = 0; i < playerTransform.childCount; i++)
            {
                Transform child = playerTransform.GetChild(i);
                if (child == _instance.transform || child.name == "EyePos") continue;
                playerTransform.GetChild(i).localPosition = offset;
            }
        }

        // The headset is above the rig's origin by the player's own eye height, which in third person must not
        // come on top of the height the view is meant to have above the character's eyes.
        private static float getThirdPersonHeightOffset(Player player)
        {
            float characterScale = player.transform.lossyScale.y;
            return characterScale <= 0 ? 0 : -rawCaliberatedEyeHeight / characterScale;
        }

        private float getHeadHeightAdjust(Player player)
        {
            if (player.IsRiding() || MountedAttackUtils.IsRidingMount())
            {
                // Attack animation may cause vanilla game to think that the player is standing
                // briefly while riding but we should consider the player as sitting so that the
                // view point does not shift suddenly when attacking.
                return RIDE_HEIGHT_ADJUST;
            }

            if (MountedAttackUtils.IsSteering())
            {
                // Attack animation may cause vanilla game to think that the player is standing
                // briefly while riding but we should consider the player as sitting so that the
                // view point does not shift suddenly when attacking.
                return SIT_ATTACH_HEIGHT_ADJUST;
            }

            if (player.IsSitting())
            {
                if (player.IsAttached())
                {
                    var chair = player.m_attachPoint?.GetComponentInParent<Chair>();
                    var isRidingAsksvinSkeleton = chair != null && chair.m_name == "$piece_asksvinskeleton";
                    return isRidingAsksvinSkeleton ? -1.1f : SIT_ATTACH_HEIGHT_ADJUST;
                }
                if (!VHVRConfig.CharaterMovesWithHeadset())
                {
                    return SIT_HEIGHT_ADJUST;
                }
            }

            if (player.IsCrouching() && Player_SetControls_SneakPatch.isJoystickSneaking)
            {
                return CROUCH_HEIGHT_ADJUST;
            }

            return getEyeHeightMatchingAdjust(player);
        }

        /// <summary>
        /// Offset, in the character's local space, that moves the view point from the game character's
        /// natural eye point to the player's own eye height. Valheim characters are noticeably taller
        /// than most players, so rather than applying a fixed guess at the difference we make the
        /// character's eye height equal referencePlayerHeight; VRIK bends the body to follow the head
        /// target, so the whole character adapts rather than just the camera.
        /// </summary>
        private float getEyeHeightMatchingAdjust(Player player)
        {
            // The character is scaled down (see VrikCreator.ROOT_SCALE), so local space distances have
            // to be scaled up to compare them against the player's real world eye height.
            float characterScale = player.transform.lossyScale.y;
            if (characterScale <= 0)
            {
                return 0;
            }
            if (!VHVRConfig.UseVrControls())
            {
                // Without motion controls there is no VRIK to bend the character down to the player's height, who
                // is likely seated at that: the view would end up at the chest or the waist of a character that
                // keeps standing upright.
                return 0;
            }

            return Mathf.Clamp(
                referencePlayerHeight / characterScale - getDesiredLocalPosition(player).y,
                MIN_EYE_HEIGHT_ADJUST,
                MAX_EYE_HEIGHT_ADJUST);
        }

        private void updateBodyTracking()
        {
            var player = Player.m_localPlayer;
            if (!ensureBodyTrackers())
            {
                return;
            }

            var pelvisTarget = vrikRef?.solver?.spine?.pelvisTarget;
            if (player == null || vrikRef == null || pelvisTarget == null || !headPositionInitialized || _vrCam == null || !VHVRConfig.UseVrControls() || pausedMovement)
            {
                return;
            }

            vrikRef.solver.spine.maintainPelvisPosition = attachedToPlayer ? 0 : 1;
            vrikRef.solver.spine.pelvisRotationWeight = attachedToPlayer ? 1 : 0;

            if (!VHVRConfig.IsHipTrackingEnabled())
            {
                VrikCreator.DisableFootTracking(vrikRef);
                StaticObjects.leftFootCollision().gameObject.SetActive(false);
                StaticObjects.rightFootCollision().gameObject.SetActive(false);

                if (player.IsAttached() || player.IsSitting() || playerEyeHeight > referencePlayerHeight * 0.125f)
                {
                    vrikRef.solver.spine.pelvisPositionWeight = 0;
                    vrikRef.solver.spine.pelvisRotationWeight = 1;
                    Vector3 pelvisFacing = inferPelvisFacingFromPlayerHeadingAndHands(player.transform, player.IsAttached());
                    pelvis.rotation = Quaternion.LookRotation(pelvisFacing, player.transform.up);
                    vrikRef.solver.spine.rootHeadingOffset = Vector3.SignedAngle(player.transform.forward, pelvisFacing, player.transform.up);
                }
                else
                {
                    vrikRef.solver.spine.pelvisPositionWeight = 1;
                    vrikRef.solver.spine.pelvisRotationWeight = 0;
                    pelvis.position = inferPelvisPositionFromHead(_vrCam.transform.up);
                    vrikRef.solver.spine.rootHeadingOffset = 0;
                }

                return;
            }

            bool isFreeStanding =
                !player.IsAttached() &&
                !player.IsSitting() &&
                Vector3.Angle(trackedPelvis.up, player.transform.up) < 30 &&
                playerEyeHeight > referencePlayerHeight * 0.75f;

            // While attached (sitting, riding, steering) or swimming the hips are left to the vanilla animation, unless
            // the lower body override makes the tracked pelvis drive them anyway.
            bool useAnimatedPelvis = (player.IsAttached() || player.IsSwimming()) && !shouldOverrideLowerBodyWithIK();

            if (useAnimatedPelvis ||
                (!areFeetTracked && (player.IsSneaking() || player.IsSitting() || !isFreeStanding)))
            {
                vrikRef.solver.spine.pelvisPositionWeight = 0;
                pelvis.position = vrikRef.references.pelvis.position;
            }
            else
            {
                vrikRef.solver.spine.pelvisPositionWeight = attachedToPlayer ? 1 : 0;
                pelvis.localPosition = Vector3.zero;
            }

            if (useAnimatedPelvis)
            {
                pelvis.rotation =
                    Quaternion.Lerp(player.transform.rotation, trackedPelvis.rotation, 0.25f);
                vrikRef.solver.spine.rootHeadingOffset = 0;
            }
            else
            {
                Vector3 pelvisFacing = Vector3.ProjectOnPlane(trackedPelvis.forward, player.transform.up);
                if (isFreeStanding && !areFeetTracked)
                {
                    pelvis.rotation = Quaternion.LookRotation(pelvisFacing, player.transform.up);
                }
                else
                {
                    pelvis.localRotation = Quaternion.identity;
                }
                //TODO: find out why this is not working
                vrikRef.solver.spine.rootHeadingOffset = Vector3.SignedAngle(Vector3.ProjectOnPlane(_vrCam.transform.forward, player.transform.up), pelvisFacing, player.transform.up);
            }

            if (shouldTrackFeet())
            {
                VrikCreator.EnableFootTracking(vrikRef);
                StaticObjects.leftFootCollision().gameObject.SetActive(true);
                StaticObjects.rightFootCollision().gameObject.SetActive(true);
            }
            else
            {
                VrikCreator.DisableFootTracking(vrikRef);
                StaticObjects.leftFootCollision().gameObject.SetActive(false);
                StaticObjects.rightFootCollision().gameObject.SetActive(false);
            }
        }

        private bool shouldOverrideLowerBodyWithIK()
        {
            var player = Player.m_localPlayer;
            return VHVRConfig.IKOverrideLowerBody() &&
                areFeetTracked &&
                attachedToPlayer &&
                player != null &&
                !player.InDodge() &&
                !wasDodging;
        }

        public bool shouldTrackFeet()
        {
            if (shouldOverrideLowerBodyWithIK())
            {
                return true;
            }

            if (!areFeetTracked || !attachedToPlayer || Player.m_localPlayer == null ||
                Player.m_localPlayer.IsAttached() || Player.m_localPlayer.IsSwimming())
            {
                return false;
            }

            if (GesturedLocomotionManager.isUsingFootTracking)
            {
                return true;
            }

            float standingHeadHeight = _vrCam.transform.localPosition.y - playerEyeHeight + referencePlayerHeight;
            // A foot raised above roughly knee height means the player is stepping rather than standing still.
            float raisedFootHeight = standingHeadHeight - referencePlayerHeight * RAISED_FOOT_HEIGHT_RATIO;
            if (_vrCameraRig.InverseTransformPoint(leftFoot.position).y > raisedFootHeight ||
                _vrCameraRig.InverseTransformPoint(rightFoot.position).y > raisedFootHeight ||
                Vector3.ProjectOnPlane(leftFoot.position - rightFoot.position, _vrCameraRig.up).magnitude > 0.5f)
            {
                return true;
            }

            if (VRControls.smoothWalkX > 0.1f || VRControls.smoothWalkY > 0.1f ||
                VRControls.smoothWalkX < -0.1f || VRControls.smoothWalkY < -0.1f ||
                gesturedLocomotionManager.stickOutputX > 0.1f || gesturedLocomotionManager.stickOutputY > 0.1f ||
                gesturedLocomotionManager.stickOutputX < -0.1f || gesturedLocomotionManager.stickOutputY < -0.1f)
            {
                return false;
            }

            return Player.m_localPlayer.IsOnGround();
        }

        private Vector3 inferPelvisPositionFromHead(Vector3? upDirection = null)
        {
            if (upDirection == null)
            {
                upDirection = _vrCameraRig.up;
            }
            return _vrCam.transform.position - _vrCam.transform.forward * 0.1f - upDirection.Value * 0.89f * VrikCreator.ROOT_SCALE;
        }

        private Vector3 inferPelvisFacingFromPlayerHeadingAndHands(Transform playerTransform, bool isPlayerAttached)
        {
            Vector3 forward = isPlayerAttached ? Player.m_localPlayer.transform.forward : Vector3.ProjectOnPlane(_vrCam.transform.forward, _vrCameraRig.up);
            if (GesturedLocomotionManager.isInUse && Mathf.Abs(gesturedLocomotionManager.stickOutputY) > 0.25f)
            {
                return forward;
            }
            Vector3 up = isPlayerAttached ? playerTransform.up : _vrCameraRig.up;
           
            Vector3 elbowSpan = rightHandBone.TransformPoint(-Vector3.up * 0.25f) - leftHandBone.TransformPoint(-Vector3.up * 0.25f);
            Vector3 adjustment = Vector3.Cross(Vector3.ProjectOnPlane(elbowSpan, up), up);

            // Rotate pelvis slightly according to forearm positions
            return isPlayerAttached ? forward + adjustment * 0.5f : forward + adjustment;
        }


        private void updateVrik()
        {
            var player = getPlayerCharacter();
            if (player == null)
            {
                return;
            }
            maybeAddVrik(player);
            if (vrikRef == null)
            {
                return;
            }

            vrikRef.enabled =
                VHVRConfig.UseVrControls() &&
                (inFirstPerson || BarberMirror.IsActive) &&
                !player.InDodge() &&
                !player.IsStaggering() &&
                !player.IsSleeping() &&
                validVrikAnimatorState(player.GetComponentInChildren<Animator>());

            LeftHandQuickMenu.instance.UpdateWristBar();
            RightHandQuickMenu.instance.UpdateWristBar();
        }

        private void maybeExitDodge()
        {
            var player = getPlayerCharacter();
            if (player == null || player.InDodge() || !wasDodging)
            {
                return;
            }

            if (attachedToPlayer && VHVRConfig.ImmersiveDodgeRoll())
            {
                var cameraLocalHeading = _vrCam.transform.localRotation.eulerAngles.y;
                var desiredFacing =
                    _instance.transform.rotation * Quaternion.Euler(0, cameraLocalHeading, 0) * Vector3.forward;
                _vrCameraRig.localPosition = roomLocalPositionBeforeDodge;
                _vrCameraRig.localRotation = Quaternion.identity;
                player.m_lookDir = desiredFacing;
                player.FaceLookDirection();
                _instance.transform.localRotation = Quaternion.Euler(0, -cameraLocalHeading, 0);
                MouseAim.OnRecentered();
                _vrCam.nearClipPlane = VHVRConfig.GetNearClipPlane();
                _vrCameraRig.position += 
                    Vector3.ProjectOnPlane(
                        player.transform.position - _vrCameraRig.TransformPoint(roomscaleLocomotive - initialRoomscaleLocomotiveOffsetFromHead),
                        _vrCameraRig.up);
                lastRoomscaleLocomotivePosition = roomscaleLocomotive;
                roomscaleMovement = Vector3.zero;
            }
            wasDodging = false;
        }

        private void maybeMoveVRPlayerDuringDodge()
        {
            if (getPlayerCharacter() == null || !getPlayerCharacter().InDodge())
            {
                return;
            }

            if (!wasDodging)
            {
                roomLocalPositionBeforeDodge = _vrCameraRig.localPosition;
                dodgingRoom.parent = getHeadBone();
                dodgingRoom.SetPositionAndRotation(_vrCameraRig.position, _vrCameraRig.rotation);
                _vrCam.nearClipPlane = 0.3f;
                wasDodging = true;
            }
            else if (attachedToPlayer && VHVRConfig.ImmersiveDodgeRoll())
            {
                float smoothener = GetDodgeExitSmoothener();

                // Head bone and Player#m_head has different scales than the player, therefore directly parenting the camera to them should be avoided lest it changes the appeared scale of the world.
                _vrCameraRig.transform.position =
                    Vector3.Lerp(dodgingRoom.position, _instance.transform.TransformPoint(roomLocalPositionBeforeDodge), smoothener);
                _vrCameraRig.transform.rotation =
                    Quaternion.Slerp(dodgingRoom.rotation, _instance.transform.rotation, smoothener);
            }
        }

        // The camera transform at the end of a dodge roll animation may not be the same as its non-dodging equivalent so we need to use a lerp to ensure an smooth exit.
        private float GetDodgeExitSmoothener()
        {
            float threshold = 0.3f;
            return UpdateDodgeVr.currdodgetimer > threshold ? 0 : (threshold - UpdateDodgeVr.currdodgetimer) / threshold;
        }

        private bool validVrikAnimatorState(Animator animator)
        {
            if (animator == null)
            {
                return false;
            }
            return !animator.GetBool("wakeup");
        }

        private void maybeAddVrik(Player player)
        {
            if (!VHVRConfig.UseVrControls() || vrikRef != null || !attachedToPlayer)
            {
                return;
            }
            var cam = CameraUtils.getCamera(CameraUtils.VR_CAMERA);
            leftFootPhysicsEstimator =
                (leftFoot != null ? leftFoot : (leftFoot = new GameObject().transform)).gameObject.GetOrAddComponent<PhysicsEstimator>();
            rightFootPhysicsEstimator =
                (rightFoot != null ? rightFoot : (rightFoot = new GameObject().transform)).gameObject.GetOrAddComponent<PhysicsEstimator>();
            leftFootPhysicsEstimator.refTransform = rightFootPhysicsEstimator.refTransform = _vrCameraRig;
            vrikRef = VrikCreator.initialize(
                player.gameObject, leftHand.transform, rightHand.transform, cam.transform, pelvis, leftFoot, rightFoot);
            if (vrikRef == null)
            {
                return;
            }
            var vrPlayerSync = player.gameObject.GetComponent<VRPlayerSync>();
            vrPlayerSync.camera = cam.gameObject;
            vrPlayerSync.leftHand = vrikRef.solver.leftArm.target.parent.gameObject;
            vrPlayerSync.rightHand = vrikRef.solver.rightArm.target.parent.gameObject;
            VrikCreator.resetVrikHandTransform(player);
            var leftHandGesture = vrikRef.references.leftHand.gameObject.GetOrAddComponent<HandGesture>();
            var rightHandGesture = vrikRef.references.rightHand.gameObject.GetOrAddComponent<HandGesture>();
            leftHandGesture.sourceHand = leftHand;
            rightHandGesture.sourceHand = rightHand;
            StaticObjects.leftFist().setColliderParent(leftHandBone, leftHandGesture, false);
            StaticObjects.rightFist().setColliderParent(rightHandBone, rightHandGesture, true);
            StaticObjects.leftFootCollision().setColliderParent(leftFoot);
            StaticObjects.rightFootCollision().setColliderParent(rightFoot);
            player.gameObject.GetOrAddComponent<FistBlock>();
            player.gameObject.GetOrAddComponent<ShipSteering>().Initialize(leftHandGesture, rightHandGesture);
            player.gameObject.GetOrAddComponent<DrawbridgeCounterweightGrab>().Initialize(leftHandGesture, rightHandGesture);
            var reining = player.gameObject.GetOrAddComponent<Reining>();
            reining.leftHandGesture = leftHandGesture;
            reining.rightHandGesture = rightHandGesture;
            StaticObjects.mouthCollider(cam.transform);
            StaticObjects.addQuickMenus();
            LeftHandQuickMenu.instance.refreshItems();
            RightHandQuickMenu.instance.refreshItems();
        }

        private bool vrikEnabled()
        {
            var player = getPlayerCharacter();
            if (player == null)
            {
                return false;
            }
            var vrik = player.gameObject.GetComponent<VRIK>();
            if (vrik != null && vrik != null)
            {
                return vrik.enabled && !Game.IsPaused();
            }
            return false;
        }

        private void maybeInitHeadPosition(Player playerCharacter)
        {
            if (!headPositionInitialized && !playerCharacter.InDodge() && _vrCam != null)
            {
                foreach (var c in GameObject.FindObjectsOfType<Camera>())
                {
                    if (c.name == CameraUtils.VR_CAMERA && c != _vrCam)
                    {
                        LogWarning("VR Camera is stale!");
                        _vrCam = null;
                        return;
                    }
                }
            }

            if (!inFirstPerson)
            {
                maybeRecenterThirdPersonView();
            }

            if (headPositionInitialized || !inFirstPerson || playerCharacter.InDodge())
            {
                return;
            }

            // The first person view is lined up with the character below.
            thirdPersonRecenteringRequestFrame = null;

            // First set the position without any adjustment
            _instance.transform.localPosition = getDesiredLocalPosition(playerCharacter);
            var hmd = VRBackend.Active.Rig.Player.hmdTransform;
            if (firstPersonHeightOffset == null)
            {
                // Measure the offset between the HMD and the desired view point and save it. It is applied
                // to _instance.localPosition, so it has to be measured in the character's local space too:
                // the character is scaled down (VrikCreator.ROOT_SCALE), so a world space distance used as
                // a local offset comes out short by that factor, which used to leave the view point - and
                // with it the apparent floor - too high by eyeHeight * (1 - scale).
                firstPersonHeightOffset =
                    Vector3.Dot(
                        _instance.transform.localPosition - playerCharacter.transform.InverseTransformPoint(hmd.position),
                        Vector3.up);
            }

            if (_headZoomLevel != HeadZoomLevel.FirstPerson)
            {
                _instance.transform.localPosition += getHeadOffset(_headZoomLevel);
            }
            else
            {
                setPlayerVisualsOffset(playerCharacter.transform, -getHeadOffset(_headZoomLevel));
            }

            // Without motion controls the view is lined up with the character too, since that is where the mouse
            // aims, see MouseAim.
            if (VHVRConfig.UseLookLocomotion() || !VHVRConfig.UseVrControls())
            {
                _instance.transform.localRotation = Quaternion.Euler(0f, -hmd.localRotation.eulerAngles.y, 0f);
                MouseAim.OnRecentered();
            }

            if (PlayerCustomizaton.IsBarberGuiVisible())
            {
                _instance.transform.localRotation *= Quaternion.Euler(0, 180, 0);
            }

            headPositionInitialized = true;
        }

        // The head position is only initialized in first person, which also lines the view up with the character.
        // Without motion controls a third person view needs lining up as well, or the character ends up off to
        // the side by however far the head was turned or moved since the view last was in first person.
        private void maybeRecenterThirdPersonView()
        {
            // Not in the frame of the request itself: recentering the tracking origin only shows in the head pose
            // from the next frame on.
            if (thirdPersonRecenteringRequestFrame == null || Time.frameCount <= thirdPersonRecenteringRequestFrame ||
                VHVRConfig.UseVrControls() || _vrCam == null)
            {
                return;
            }
            thirdPersonRecenteringRequestFrame = null;
            var hmd = VRBackend.Active.Rig.Player.hmdTransform;
            _instance.transform.localRotation = Quaternion.Euler(0f, -hmd.localRotation.eulerAngles.y, 0f);
            MouseAim.OnRecentered();
            ResetRoomscaleCamera();
        }

        private static void maybeCaliberatePlayerHeight()
        {
            if (!heightCaliberationPending)
            {
                return;
            }

            float rawEyeHeight = VRBackend.Active.Rig.Player.eyeHeight;
            if (rawEyeHeight < MIN_TRACKED_EYE_HEIGHT)
            {
                // The HMD is most likely not tracking yet (or is sitting on a desk). Retry later
                // instead of recording a nonsensical height.
                return;
            }

            heightCaliberationPending = false;
            rawCaliberatedEyeHeight = rawEyeHeight;
            logHeightDiagnosticsPending = true;
        }

        /// <summary>
        /// One-shot dump of every quantity that feeds the view height, logged on the frame after
        /// caliberation once the camera has actually been placed. Use it when the in-game floor does not
        /// line up with the real floor: "camera height above character origin" is what referencePlayerHeight
        /// is supposed to equal, and the gap between the two is the error.
        /// </summary>
        private static void maybeLogHeightDiagnostics(Player playerCharacter)
        {
            if (!logHeightDiagnosticsPending || !headPositionInitialized ||
                playerCharacter == null || _instance == null || vrCam == null || firstPersonHeightOffset == null)
            {
                return;
            }

            logHeightDiagnosticsPending = false;
            LogUtils.LogDebug(
                "VR player height: raw eye height " + rawCaliberatedEyeHeight +
                ", reference " + referencePlayerHeight +
                ", floor level correction " + eyeHeightCaliberationOffset +
                ", character scale " + playerCharacter.transform.lossyScale.y +
                ", character eye point (character-local) " + getDesiredLocalPosition(playerCharacter).y +
                ", recentering offset " + firstPersonHeightOffset +
                ", camera height above character origin " +
                Vector3.Dot(vrCam.transform.position - playerCharacter.transform.position, playerCharacter.transform.up));
        }

        private static Vector3 getDesiredLocalPosition(Player playerCharacter)
        {
            if (playerCharacter == null)
            {
                return Vector3.zero;
            }
            var desiredLocalPosition = playerCharacter.transform.InverseTransformPoint(playerCharacter.GetEyePoint());
            desiredLocalPosition.x = desiredLocalPosition.z = 0;
            return desiredLocalPosition;
        }

        private void caliberateBodyTracking()
        {
            if (vrCam == null || vrCam.transform.parent == null || !headPositionInitialized || vrikRef?.solver?.spine?.pelvisTarget == null)
            {
                return;
            }
 
            if (!VHVRConfig.IsHipTrackingEnabled())
            {
                return;
            }

            awaitingForcedTracker = false;
            Vector3 roomUpDirection = vrCam.transform.parent.up;
            // Resolve the waist tracker (role -> coordinate -> forced index) and cache it for
            // the per-frame accessors. Parent the pelvis to it when available; otherwise drive
            // it from the head (matching the previous HMD-fallback behavior). This keeps
            // pelvis.parent non-null for downstream updateBodyTracking, and lets feet-only
            // setups still calibrate their feet below.
            resolvedHipTransform =
                VHVRConfig.IsHipTrackingEnabled() ?
                ResolveJointTransform(BodyJoint.Waist, VHVRConfig.HipTrackerIndex(), null, null) :
                null;
            trackedPelvis.parent = resolvedHipTransform != null ? resolvedHipTransform : _vrCam.transform;
            trackedPelvis.position = inferPelvisPositionFromHead();
            trackedPelvis.rotation = Quaternion.LookRotation(Vector3.ProjectOnPlane(vrCam.transform.forward, roomUpDirection), roomUpDirection);
            pelvis.localPosition = Vector3.zero;
            pelvis.localRotation = Quaternion.identity;
            caliberateFeet();
            if (vrikRef != null)
            {
                VrikCreator.ResetPelvisAndFootTransform(vrikRef);
            }
            // Keep retrying while a forced tracker is still coming online (bounded by the
            // deadline) so a freshly created >16 tracker is picked up without a manual recenter.
            bodyTrackingCaliberationPending = awaitingForcedTracker && Time.unscaledTime < bodyTrackingCaliberationDeadline;
        }

        private void caliberateFeet()
        {
            // Resolve each foot (role -> coordinate -> forced index). Coordinate detection uses
            // the resolved waist transform and excludes the already-resolved first foot.
            Transform firstFoot =
                VHVRConfig.TrackFeet() ?
                ResolveJointTransform(BodyJoint.LeftFoot, VHVRConfig.LeftFootTrackerIndex(), resolvedHipTransform, null) :
                null;
            Transform secondFoot =
                VHVRConfig.TrackFeet() ?
                ResolveJointTransform(BodyJoint.RightFoot, VHVRConfig.RightFootTrackerIndex(), resolvedHipTransform, firstFoot) :
                null;

            if (firstFoot == null || secondFoot == null)
            {
                leftFoot.parent = null;
                rightFoot.parent = null;
                return;
            }

            // Assign the two foot trackers to left/right by comparing their head-local x
            // position, so the mapping is correct regardless of which role/index is which side.
            if (vrCam.transform.InverseTransformPoint(firstFoot.position).x <
                vrCam.transform.InverseTransformPoint(secondFoot.position).x)
            {
                leftFoot.parent = firstFoot;
                rightFoot.parent = secondFoot;
            }
            else
            {
                leftFoot.parent = secondFoot;
                rightFoot.parent = firstFoot;
            }

            leftFoot.rotation = pelvis.rotation;
            rightFoot.rotation = pelvis.rotation;

            Vector3 roomUpDirection = vrCam.transform.parent.up;
            Vector3 footHeight = _vrCam.transform.position - _vrCam.transform.forward * 0.1f - referencePlayerHeight * roomUpDirection;
            leftFoot.position = footHeight + Vector3.ProjectOnPlane(leftFoot.parent.position - footHeight, roomUpDirection);
            rightFoot.position = footHeight + Vector3.ProjectOnPlane(rightFoot.parent.position - footHeight, roomUpDirection);
            baseFootHeight = _vrCameraRig.InverseTransformPoint(footHeight).y;

            if (vrikRef != null)
            {
                vrikRef.solver.leftLeg.target.SetParent(leftFoot, worldPositionStays: false);
                vrikRef.solver.rightLeg.target.SetParent(rightFoot, worldPositionStays: false);
            }
        }

        private void attachVrPlayerToMainCamera()
        {
            if (_instance == null)
            {
                LogError("SteamVR Player instance is null while attaching to main camera!");
                return;
            }
            Camera mainCamera = CameraUtils.getCamera(CameraUtils.MAIN_CAMERA);
            if (mainCamera == null)
            {
                LogError("Main camera not found.");
                return;
            }
            setHeadVisibility(true);
            // Orient the player with the main camera
            _instance.transform.parent = mainCamera.gameObject.transform;
            var desirePosition = mainCamera.gameObject.transform.position;
            if (BarberMirror.IsUsingStation() && getPlayerCharacter())
            {
                desirePosition.y = getPlayerCharacter().transform.position.y;
            }
            _instance.transform.position = desirePosition;
            _instance.transform.rotation = mainCamera.gameObject.transform.rotation;
            // Whatever MouseAim had the rig turned by is gone, and a third person view has to be lined up with the
            // character again once it is back, like a first person one is by initializing the head position.
            MouseAim.OnRecentered();
            thirdPersonRecenteringRequestFrame = Time.frameCount;
            attachedToPlayer = false;
            headPositionInitialized = false;
        }

        // Used to turn off the head model when player is currently occupying it.
        private void setHeadVisibility(bool isVisible)
        {
            if (VHVRConfig.UseVrControls())
            {
                return;
            }

            var headBone = getHeadBone();
            if (headBone != null)
            {
                headBone.localScale = isVisible ? new Vector3(1f, 1f, 1f) : new Vector3(0.001f, 0.001f, 0.001f);
            }
        }

        private Transform getHeadBone()
        {
            var playerCharacter = getPlayerCharacter();
            if (playerCharacter == null)
            {
                return null;
            }
            var animator = playerCharacter.GetComponentInChildren<Animator>();
            if (animator == null)
            {
                return null;
            }
            return animator.GetBoneTransform(HumanBodyBones.Head);
        }

        private void maybeAddAmplifyOcclusion(Camera vrCamera)
        {
            if (vrCamera == null)
            {
                return;
            }
            AmplifyOcclusionEffect effect = vrCamera.gameObject.GetComponent<AmplifyOcclusionEffect>();
            if (effect != null)
            {
                return;
            }
            vrCamera.gameObject.AddComponent<AmplifyOcclusionEffect>();
        }

        // This will, if it hasn't already done so, try and find the PostProcessingBehaviour
        // script attached to the main camera and copy it over to the VR camera and then
        // add the DepthOfField & CameraEffects components. This enables all the post
        // processing effects to work. Bloom and anti-aliasing have strange artifacts
        // and don't work well. Depth of Field doesn't seem to actually generate depth - others
        // work okay and the world looks much nicer. SSAO is a significant boost in image
        // quality, but it comes at a heavy performance cost.
        private void maybeCopyPostProcessingEffects(Camera vrCamera, Camera mainCamera)
        {
            if (vrCamera == null || mainCamera == null)
            {
                return;
            }
            if (vrCamera.gameObject.GetComponent<PostProcessingBehaviour>() != null)
            {
                return;
            }
            PostProcessingBehaviour postProcessingBehavior = null;
            bool foundMainCameraPostProcesor = false;
            foreach (var ppb in GameObject.FindObjectsOfType<PostProcessingBehaviour>())
            {
                if (ppb.name == CameraUtils.MAIN_CAMERA)
                {
                    foundMainCameraPostProcesor = true;
                    postProcessingBehavior = vrCamera.gameObject.AddComponent<PostProcessingBehaviour>();
                    LogDebug("Copying Main Camera PostProcessingBehaviour");
                    var profileClone = Instantiate(ppb.profile);
                    //Need to copy only the profile and jitterFuncMatrix, everything else will be instanciated when enabled
                    postProcessingBehavior.profile = profileClone;
                    postProcessingBehavior.jitteredMatrixFunc = ppb.jitteredMatrixFunc;
                    if (ppb.enabled) ppb.enabled = false;
                }
            }
            if (!foundMainCameraPostProcesor)
            {
                return;
            }
            var mainCamDepthOfField = mainCamera.gameObject.GetComponent<DepthOfField>();
            var vrCamDepthOfField = vrCamera.gameObject.AddComponent<DepthOfField>();
            if (mainCamDepthOfField != null)
            {
                CopyClassFields(mainCamDepthOfField, ref vrCamDepthOfField);
            }
            var vrCamSunshaft = vrCamera.gameObject.AddComponent<SunShafts>();
            var mainCamSunshaft = mainCamera.gameObject.GetComponent<SunShafts>();
            if (mainCamSunshaft != null)
            {
                CopyClassFields(mainCamSunshaft, ref vrCamSunshaft);
            }
            // CameraEffects.Awake() caches GetComponent<AmplifyOcclusionEffect>() and takes over the
            // static CameraEffects.instance, so the occlusion effect must already be on the VR camera
            // before the component is added. Otherwise CameraEffects.m_amplifyOcclusion stays null and
            // both ApplySettings() and EnvMan's per-frame SetEnvironmentAOParams() call throw.
            maybeAddAmplifyOcclusion(vrCamera);
            var vrCamEffects = vrCamera.gameObject.AddComponent<CameraEffects>();
            var mainCamEffects = mainCamera.gameObject.GetComponent<CameraEffects>();
            if (mainCamEffects != null)
            {
                // Need to copy over only the DOF fields
                vrCamEffects.m_forceDof = mainCamEffects.m_forceDof;
                vrCamEffects.m_dofRayMask = mainCamEffects.m_dofRayMask;
                vrCamEffects.m_dofAutoFocus = mainCamEffects.m_dofAutoFocus;
                vrCamEffects.m_dofMinDistance = mainCamEffects.m_dofMinDistance;
                vrCamEffects.m_dofMaxDistance = mainCamEffects.m_dofMaxDistance;
            }
            vrCamera.gameObject.AddComponent<UnderwaterEffectsUpdater>().Init(
                vrCamera, postProcessingBehavior, postProcessingBehavior.profile);
        }

        // Gives the flat screen camera the same post processing the VR camera renders with, so that what the
        // desktop window shows matches the headset: bloom, colour grading, vignette and the rest of what the
        // profile carries.
        //
        // The profile is deliberately shared rather than cloned, because CameraEffects.ApplySettings() toggles
        // bloom, motion blur, antialiasing and chromatic aberration in place on the profile the VR camera renders
        // with whenever the graphics settings change, and a clone would stop receiving those. Nothing ever assigns
        // a different profile, so sharing cannot go stale.
        //
        // The environment does not come into this: an EnvSetup carries no post processing at all, and the look of
        // a biome or a weather is RenderSettings fog and ambient light, the directional light, the skybox and
        // global shader uniforms, all of which are scene wide and reach every camera on their own.
        //
        // Four things that the VR camera gets are deliberately left off:
        //  - CameraEffects, whose Awake takes over the static CameraEffects.instance. A second one would steal it
        //    from the VR camera and the headset would stop receiving settings and environment updates.
        //  - AmplifyOcclusionEffect, because PatchAmplifyOcclusionStereoMultiPass forces stereo multi pass on for
        //    every camera, and this one renders monoscopically. It would be sent down the stereo path with four
        //    history buffers and stereo matrices. This is the one environment driven effect the flat screen view
        //    therefore misses: EnvMan pushes an EnvSetup's ambient occlusion tint and intensity onto this
        //    component, not onto the profile, and only onto the one CameraEffects.instance holds.
        //  - UnderwaterEffectsUpdater, which keeps a static Underwaterness and spawns a world sized light blocker,
        //    so a second one would fight the first. Its overlay is parented to the VR camera on the worldspace UI
        //    layer, which this camera already renders, so the underwater tint carries over anyway.
        //  - DepthOfField, which CameraEffects is what drives every frame, so without one it throws from
        //    FocalDistance01 on every render. It is also the effect that means least here, being focused on what
        //    the player's own camera is looking at.
        private void maybeCopyPostProcessingToFlatscreenCamera(Camera flatscreenCamera)
        {
            if (flatscreenCamera == null ||
                flatscreenCamera.gameObject.GetComponent<PostProcessingBehaviour>() != null)
            {
                return;
            }

            Camera vrCam = CameraUtils.getCamera(CameraUtils.VR_CAMERA);
            if (vrCam == null)
            {
                return;
            }

            // The VR camera's own post processing is set up when it is attached to the player, which may not have
            // happened yet, so this is retried until it has.
            var vrCamPostProcessing = vrCam.gameObject.GetComponent<PostProcessingBehaviour>();
            if (vrCamPostProcessing == null || vrCamPostProcessing.profile == null)
            {
                return;
            }

            LogDebug("Copying post processing onto the flat screen camera");
            var postProcessing = flatscreenCamera.gameObject.AddComponent<PostProcessingBehaviour>();
            postProcessing.profile = vrCamPostProcessing.profile;
            postProcessing.jitteredMatrixFunc = vrCamPostProcessing.jitteredMatrixFunc;

            var vrCamSunshaft = vrCam.gameObject.GetComponent<SunShafts>();
            if (vrCamSunshaft != null)
            {
                var sunshaft = flatscreenCamera.gameObject.AddComponent<SunShafts>();
                CopyClassFields(vrCamSunshaft, ref sunshaft);
            }
        }

        private void CopyClassFields<T>(T source, ref T dest)
        {
            FieldInfo[] fieldsToCopy = source.GetType().GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            foreach (var field in fieldsToCopy)
            {
                var value = field.GetValue(source);
                field.SetValue(dest, value);
            }
        }

        private Player getPlayerCharacter()
        {
            return Player.m_localPlayer;
        }

        private static void DisableRigidBodies(GameObject root)
        {
            foreach (var rb in root.GetComponentsInChildren<Rigidbody>())
            {
                rb.gameObject.SetActive(false);
            }
            foreach (var sc in root.GetComponentsInChildren<SphereCollider>())
            {
                sc.gameObject.SetActive(false);
            }
        }

        private void CheckSitRoomscale()
        {
            var player = getPlayerCharacter();
            if (!VHVRConfig.UseVrControls() || _vrCam == null || player == null || player.IsAttached() || !player.IsOnGround())
            {
                startingSit = false;
                return;
            }

            if (player.IsSitting())
            {
                startingSit = false;
                return;
            }

            if (startingSit)
            {
                if (!player.InEmote())
                {
                    player.StartEmote("sit", false);
                }
                return;
            }

            if (VRControls.smoothWalkX > 0.1f || VRControls.smoothWalkY > 0.1f ||
                VRControls.smoothWalkX < -0.1f || VRControls.smoothWalkY < -0.1f ||
                gesturedLocomotionManager.stickOutputX > 0.1f || gesturedLocomotionManager.stickOutputY > 0.1f ||
                gesturedLocomotionManager.stickOutputX < -0.1f || gesturedLocomotionManager.stickOutputY < -0.1f)
            {
                return;
            }

            float height = playerEyeHeight;
            float heightThreshold = referencePlayerHeight * VHVRConfig.RoomScaleSneakHeight();
            if (height > heightThreshold - 0.1f)
            {
                // Head too high for sitting
                return;
            }

            if (VRInputActions.valheim_StopGesturedLocomotion.GetState(VRInputSource.Any) || EquipScript.CurrentMainHandEquipType() == EquipType.Fishing)
            {
                return;
            }

            if (VHVRConfig.IsHipTrackingEnabled())
            {
                if (areFeetTracked)
                {
                    Vector3 pelvisFacing = Vector3.ProjectOnPlane(trackedPelvis.forward, _vrCameraRig.up);
                    if (Vector3.Dot(leftFoot.position - trackedPelvis.position, pelvisFacing) > 0.3f &&
                        Vector3.Dot(rightFoot.position - trackedPelvis.position, pelvisFacing) > 0.3f &&
                        Vector3.Dot(_vrCam.transform.position - trackedPelvis.position, pelvisFacing) < 0.1f) // Sitting with feet in front
                    {
                        startingSit = true;
                        return;
                    }
                }
                else
                {
                    Vector3 facing = Vector3.ProjectOnPlane(vrCam.transform.forward, _vrCameraRig.up);
                    if (Vector3.Dot(trackedPelvis.position - vrCam.transform.position, facing) > 0.15f &&
                        Vector3.Dot(trackedPelvis.forward, _vrCameraRig.up) > 0.8f) // Laying back
                    {
                        startingSit = true;
                        return;
                    }
                }
            }

            Vector3 leftHandRelativeToHead = leftHandBone.position - _vrCam.transform.position;
            Vector3 rightHandRelativeToHead = rightHandBone.position - _vrCam.transform.position;

            if (Vector3.Dot(leftHandRelativeToHead, _vrCameraRig.up) > -0.25f || Vector3.Dot(rightHandRelativeToHead, _vrCameraRig.up) > -0.25f)
            {
                // Hands too high for sitting.
                return;
            }

            var heading = Vector3.ProjectOnPlane(_vrCam.transform.forward, _vrCameraRig.up).normalized;
            if (Vector3.Dot(leftHandRelativeToHead, heading) < -0.33f && Vector3.Dot(rightHandRelativeToHead, heading) < -0.33f)
            {
                // Hands are behind back, sit.
                startingSit = true;
                return;
            }

            Vector3 playerRight = Vector3.Cross(_vrCameraRig.up, heading);
            if (Vector3.Dot(leftHandRelativeToHead, playerRight) > 0.0625f && Vector3.Dot(rightHandRelativeToHead, playerRight) < -0.0625f)
            {
                // Hands are crosssing, sit.
                startingSit = true;
            }
    }

        private void CheckSneakRoomscale()
        {
            if (!VHVRConfig.RoomScaleSneakEnabled() || startingSit)
            {
                _isRoomscaleSneaking = false;
                return;
            }

            var player = getPlayerCharacter();
            if (player == null)
            {
                _isRoomscaleSneaking = false;
                return;
            }

            float height = playerEyeHeight;
            float heightThreshold = referencePlayerHeight * VHVRConfig.RoomScaleSneakHeight();
            if (height < heightThreshold && !player.IsSitting())
            {
                _isRoomscaleSneaking = true;
            }
            else if (height > heightThreshold + heightThreshold * 0.05f)
            {
                _isRoomscaleSneaking = false;
            }
        }

        /// <summary>
        /// Moves the physics player to the head position and cancels the movement of the VRCamera by moving the VRRig
        /// </summary>
        void DoRoomScaleMovement(float deltaTime)
        {
            var player = getPlayerCharacter();
            if (_vrCam == null || player == null || player.gameObject == null || player.IsAttached())
            {
                return;
            }

            Vector3 deltaPosition = roomscaleLocomotive - lastRoomscaleLocomotivePosition;
            deltaPosition.y = 0;

            if (!isRoomScaleMovementActive)
            {
                if (deltaPosition.magnitude > GetRoomscaleMovementActivationThreshold())
                {
                    isRoomScaleMovementActive = true;
                    roomScaleMovementTimeout = 0;
                }
            }
            else if (deltaPosition.magnitude > 0.01f)
            {
                roomScaleMovementTimeout = 0;
            }
            else {
                roomScaleMovementTimeout += deltaTime;
                if (roomScaleMovementTimeout > 1) {
                    isRoomScaleMovementActive = false;
                }
            }

            if (isRoomScaleMovementActive)
            {
                float maxMovement = deltaTime * MAX_ROOMSCALE_MOVEMENT_SPEED;
                if (deltaPosition.magnitude > maxMovement)
                {
                    // Clamp fast movement to prevent it from allowing going through walls
                    deltaPosition = deltaPosition.normalized * maxMovement;
                }

                // Check for motion discrepancies
                if (VHVRConfig.RoomscaleFadeToBlack() && !_fadeManager.IsFadingToBlack)
                {
                    var lastDeltaMovement = player.m_body.position - _lastPlayerPosition;
                    if (player.m_lastAttachBody && _lastPlayerAttachmentPosition != Vector3.zero)
                    {
                        // Account for ships, and moving attachments
                        lastDeltaMovement -= (player.m_lastAttachBody.position - _lastPlayerAttachmentPosition);
                    }
                    lastDeltaMovement.y = 0;

                    if (roomscaleMovement.magnitude * 0.6f > lastDeltaMovement.magnitude)
                    {
                        VRBackend.Active.Fade(Color.black, 0);
                        VRBackend.Active.Fade(Color.clear, 1.5f);
                    }

                    _lastPlayerPosition = player.m_body.position;
                    _lastPlayerAttachmentPosition = player.m_lastAttachBody ? player.m_lastAttachBody.position : Vector3.zero;

                }

                // Calculate new postion
                lastRoomscaleLocomotivePosition += deltaPosition;
                var globalDeltaPosition = _instance.transform.TransformVector(deltaPosition);
                globalDeltaPosition.y = 0;

                roomscaleMovement = globalDeltaPosition;
                _vrCameraRig.localPosition -= deltaPosition; // Since we move the VR camera rig with the player character elsewhere, we counteract that here to prevent it from moving.
            }
            else
            {
                roomscaleMovement = Vector3.zero;
            }

            //Set animation parameters
            _roomscaleAnimationForwardSpeed =
                Mathf.SmoothDamp(
                    _roomscaleAnimationForwardSpeed,
                    isRoomScaleMovementActive ? deltaPosition.z / Time.fixedDeltaTime : 0, ref _forwardSmoothVel, ROOMSCALE_STEP_ANIMATION_SMOOTHING, 99f);
            _roomscaleAnimationSideSpeed =
                Mathf.SmoothDamp(
                    _roomscaleAnimationSideSpeed,
                    isRoomScaleMovementActive ? deltaPosition.x / Time.fixedDeltaTime : 0, ref _sideSmoothVel, ROOMSCALE_STEP_ANIMATION_SMOOTHING, 99f);
        }

        private float GetRoomscaleMovementActivationThreshold()
        {
            Player player = Player.m_localPlayer;

            if (player == null || player.IsSitting() || player.m_inCraftingStation)
            {
                return 0.5f;
            }

            if (VHVRConfig.IsHipTrackingEnabled())
            {
                return 0.125f;
            }
            
            switch (EquipScript.CurrentMainHandEquipType())
            {
                case EquipType.Claws:
                case EquipType.DualKnives:
                case EquipType.Hammer:
                case EquipType.Knife:
                case EquipType.None:
                case EquipType.Tankard:
                    if (GesturedLocomotionManager.isInUse || VRInputActions.valheim_Grab.GetState(VRInputSource.Any))
                    {
                        // Allow leaning when holding small weapons or bare-handed.
                        return 1f;
                    }
                    break;
            }

            return 0.125f;
        }

        public void ResetRoomscaleCamera()
        {
            if (_vrCameraRig == null)
            {
                return;
            }

            Vector3 vrCamPosition = _vrCam.transform.localPosition;
            vrCamPosition.y = 0;
            _vrCameraRig.localPosition = -vrCamPosition;
            lastRoomscaleLocomotivePosition = roomscaleLocomotive;
        }

        public void TriggerHandVibration(float time)
        {
            timerLeft = time;
            timerRight = time;
        }
    }
}
