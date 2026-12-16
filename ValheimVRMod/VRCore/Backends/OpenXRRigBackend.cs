using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SpatialTracking;
using ValheimVRMod.Utilities;
using ValheimVRMod.VRCore.BodyTracking;
using static ValheimVRMod.Utilities.LogUtils;

namespace ValheimVRMod.VRCore.Backends
{
    // The SteamVR player prefab with its SteamVR components taken out, leaving the transforms, the cameras and the
    // TrackedPoseDriver that moves the head with any XR input subsystem. Several of those components start SteamVR as
    // soon as they are enabled (SteamVR_Behaviour, SteamVR_Render, SteamVR_Behaviour_Pose, Hand...), so the prefab is
    // instantiated under an inactive parent and stripped before anything in it is enabled.
    //
    // The prefab's hand objects get an OpenXRHand, which follows its controller as SteamVR's Hand and
    // SteamVR_Behaviour_Pose did, and an OpenXRLaserPointer in place of SteamVR_LaserPointer. No controller or hand
    // model is drawn, and there is nothing to vibrate yet. Body tracking follows the runtime's (see
    // OpenXRBodyTrackingProvider); tracked objects track nothing.
    public sealed class OpenXRRigBackend : IVRRigBackend
    {
        // Components of the SteamVR plugin that never reach the runtime and that the mod relies on: the fade drawn
        // by the camera (see OpenXRBackend.Fade) and the Interaction System's input module, part of the EventSystem
        // that VRGUI installs its own input module on.
        private static readonly HashSet<string> keptSteamVRComponents = new HashSet<string>
        {
            "Valve.VR.SteamVR_Fade",
            "Valve.VR.InteractionSystem.InputModule",
        };

        private OpenXRRigPlayer player;

        public VRRigPlayer Player => player ? player : null;

        public GameObject CreateRig(GameObject template)
        {
            var holder = new GameObject("VHVR_OpenXRRigHolder");
            holder.SetActive(false);
            GameObject rig = UnityEngine.Object.Instantiate(template, holder.transform);
            Transform hmd = findHmd(rig);
            var handObjects = new List<GameObject>();
            foreach (var component in rig.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (component != null && component.GetType().FullName == "Valve.VR.InteractionSystem.Hand")
                {
                    handObjects.Add(component.gameObject);
                }
            }
            stripSteamVR(rig);
            attachAudioListener(rig, hmd);
            foreach (var handObject in handObjects)
            {
                XRHand side = handObject.name == VRPlayer.LEFT_HAND ? XRHand.Left : XRHand.Right;
                var hand = handObject.AddComponent<OpenXRHand>();
                hand.Hand = side;
                var pointer = handObject.AddComponent<OpenXRLaserPointer>();
                pointer.Source = hand.Source;
            }
            var marker = rig.AddComponent<OpenXRRigPlayerMarker>();
            marker.hmdTransform = hmd;
            rig.transform.SetParent(null, false);
            UnityEngine.Object.Destroy(holder);
            player = new OpenXRRigPlayer(marker);
            if (hmd == null)
            {
                LogError("The rig has no VR camera: the head will not be tracked.");
            }
            return rig;
        }

        public VRRigPlayer GetPlayer(GameObject root)
        {
            var marker = root.GetComponent<OpenXRRigPlayerMarker>();
            if (marker == null)
            {
                return null;
            }
            return player != null && player.Marker == marker ? player : new OpenXRRigPlayer(marker);
        }

        public VRHand[] GetHands(GameObject root)
        {
            var native = root.GetComponentsInChildren<OpenXRHand>();
            var result = new VRHand[native.Length];
            for (int i = 0; i < native.Length; i++)
            {
                result[i] = Wrap(native[i]);
            }
            return result;
        }

        private readonly Dictionary<OpenXRHand, HandView> hands = new Dictionary<OpenXRHand, HandView>();
        private readonly Dictionary<OpenXRLaserPointer, PointerView> pointers = new Dictionary<OpenXRLaserPointer, PointerView>();

        private HandView Wrap(OpenXRHand hand)
        {
            if (hand == null)
            {
                return null;
            }
            if (!hands.TryGetValue(hand, out var wrapped))
            {
                hands[hand] = wrapped = new HandView(hand, this);
            }
            return wrapped;
        }

        public VRLaserPointer GetPointer(GameObject hand)
        {
            var pointer = hand.GetComponent<OpenXRLaserPointer>();
            if (pointer == null)
            {
                return null;
            }
            if (!pointers.TryGetValue(pointer, out var wrapped))
            {
                pointers[pointer] = wrapped = new PointerView(pointer);
                pointer.Sender = wrapped;
            }
            return wrapped;
        }
        public VRTrackingProvider AddBodyTracking(GameObject root) => new BodyTrackingView(root.AddComponent<OpenXRBodyTrackingProvider>());
        public VRTrackedObject AddTrackedObject(GameObject root) => new NullTrackedObject(root.AddComponent<OpenXRInertTracking>());

        // The VR camera, the SteamVR Player's first hmdTransform, given a TrackedPoseDriver for the head. The prefab
        // has none: SteamVR moves the camera through Unity's implicit tracking of stereo cameras, which the OpenXR
        // plugin does not do, leaving the view fixed. The hands, GUI panel and world space UI cameras are children
        // of this camera and follow it.
        private static Transform findHmd(GameObject rig)
        {
            Camera camera = null;
            foreach (var candidate in rig.GetComponentsInChildren<Camera>(true))
            {
                if (candidate.name == CameraUtils.VR_CAMERA)
                {
                    camera = candidate;
                    break;
                }
                if (camera == null && candidate.stereoTargetEye != StereoTargetEyeMask.None)
                {
                    camera = candidate;
                }
            }
            if (camera == null)
            {
                return null;
            }
            var driver = camera.GetComponent<TrackedPoseDriver>() ?? camera.gameObject.AddComponent<TrackedPoseDriver>();
            driver.SetPoseSource(TrackedPoseDriver.DeviceType.GenericXRDevice, TrackedPoseDriver.TrackedPose.Head);
            driver.trackingType = TrackedPoseDriver.TrackingType.RotationAndPosition;
            driver.updateType = TrackedPoseDriver.UpdateType.UpdateAndBeforeRender;
            driver.UseRelativeTransform = false;
            LogInfo("Head tracking: TrackedPoseDriver on " + camera.name + ".");
            return camera.transform;
        }

        // SteamVR's Player (stripped with the rest) puts the rig's audio listener (FollowHead, a child of the rig's
        // root in the prefab) on the head when it activates the rig. Without that it stays at the play area's origin,
        // facing the rig's forward, and sounds come from the wrong side as the head turns or moves.
        private static void attachAudioListener(GameObject rig, Transform hmd)
        {
            AudioListener listener = rig.GetComponentInChildren<AudioListener>(true);
            if (listener != null && hmd != null)
            {
                listener.transform.SetParent(hmd, false);
                listener.transform.localPosition = Vector3.zero;
                listener.transform.localRotation = Quaternion.identity;
            }
            LogInfo("Audio listener: " + (listener == null ? "none in the rig" : "on " + listener.transform.parent?.name) + ".");
        }

        private static void stripSteamVR(GameObject rig)
        {
            // Destroying a component that another one requires fails, so this goes round until nothing more goes.
            var removed = new SortedDictionary<string, int>();
            for (int pass = 0; pass < 4; pass++)
            {
                bool progress = false;
                foreach (var component in rig.GetComponentsInChildren<MonoBehaviour>(true))
                {
                    if (component == null)
                    {
                        continue;
                    }
                    Type type = component.GetType();
                    string ns = type.Namespace ?? "";
                    if (!ns.StartsWith("Valve.VR", StringComparison.Ordinal) || keptSteamVRComponents.Contains(type.FullName))
                    {
                        continue;
                    }
                    UnityEngine.Object.DestroyImmediate(component);
                    if (component == null)
                    {
                        removed.TryGetValue(type.Name, out int count);
                        removed[type.Name] = count + 1;
                        progress = true;
                    }
                }
                if (!progress)
                {
                    break;
                }
            }
            var summary = new List<string>();
            foreach (var entry in removed)
            {
                summary.Add(entry.Value > 1 ? entry.Key + " x" + entry.Value : entry.Key);
            }
            LogInfo("Removed SteamVR components from the rig: " + string.Join(", ", summary.ToArray()));
            foreach (var component in rig.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (component != null && (component.GetType().Namespace ?? "").StartsWith("Valve.VR", StringComparison.Ordinal) &&
                    !keptSteamVRComponents.Contains(component.GetType().FullName))
                {
                    LogError("Could not remove " + component.GetType().Name + " from " + component.name + ": it may start SteamVR.");
                }
            }
        }

        sealed class OpenXRRigPlayer : VRRigPlayer
        {
            internal readonly OpenXRRigPlayerMarker Marker;
            public OpenXRRigPlayer(OpenXRRigPlayerMarker marker) : base(marker) { Marker = marker; }
            public override Transform hmdTransform =>
                Marker.hmdTransform != null && Marker.hmdTransform.gameObject.activeInHierarchy ? Marker.hmdTransform : null;
            // As the SteamVR Player computes it, with the rig's root as the tracking origin.
            public override float eyeHeight
            {
                get
                {
                    Transform hmd = hmdTransform;
                    if (hmd == null)
                    {
                        return 0;
                    }
                    Transform origin = Marker.transform;
                    Vector3 eyeOffset = Vector3.Project(hmd.position - origin.position, origin.up);
                    return eyeOffset.magnitude / origin.lossyScale.x;
                }
            }
        }

        sealed class HandView : VRHand
        {
            readonly OpenXRHand hand;
            readonly OpenXRRigBackend rig;
            public HandView(OpenXRHand hand, OpenXRRigBackend rig) : base(hand) { this.hand = hand; this.rig = rig; }
            // As SteamVR's Hand: active while its controller is there, valid while it is tracked.
            public override bool isActive =>
                hand.isActiveAndEnabled && VRBackend.Active.Input is OpenXRInputBackend input && input.IsConnected(hand.Hand);
            public override bool isPoseValid => hand.PoseIsValid;
            public override VRHand otherHand
            {
                get
                {
                    foreach (var other in hand.transform.root.GetComponentsInChildren<OpenXRHand>(true))
                    {
                        if (other != hand)
                        {
                            return rig.Wrap(other);
                        }
                    }
                    return null;
                }
            }
            public override VRHapticAction hapticAction => VRInputActions.valheim_Haptic;
            public override Vector3 GetTrackedObjectVelocity() => isActive ? hand.GetVelocity() : Vector3.zero;
            public override Vector3 GetTrackedObjectAngularVelocity() => isActive ? hand.GetAngularVelocity() : Vector3.zero;
            // There is no controller or hand model to show or hide.
            public override void SetVisibility(bool visible) { }
            public override bool TryGetHandJoints(out Quaternion[] rotations, out bool[] valid) =>
                OpenXRHandJoints.TryGet(hand.Hand, hand.transform.parent, out rotations, out valid);
            public override VRHandJointFrame handJointFrame => VRHandJointFrame.Anatomical;
            public override bool handJointsFromController => OpenXRHandJoints.IsFromController(hand.Hand);
        }

        sealed class PointerView : VRLaserPointer
        {
            readonly OpenXRLaserPointer native;
            public PointerView(OpenXRLaserPointer pointer) : base(pointer) { native = pointer; }
            public override event VRPointerEventHandler PointerTracking
            {
                add { native.PointerTracking += value; }
                remove { native.PointerTracking -= value; }
            }
            public override int raycastLayerMask { get => native.raycastLayerMask; set => native.raycastLayerMask = value; }
            public override Vector3 rayStartingPosition { get => native.rayStartingPosition; set => native.rayStartingPosition = value; }
            public override Quaternion rayDirection { get => native.rayDirection; set => native.rayDirection = value; }
            public override GameObject holder => native.holder;
            public override GameObject pointer => native.pointer;
            public override void setUsePointer(bool active) => native.setUsePointer(active);
            public override void setVisible(bool visible) => native.setVisible(visible);
            public override bool pointerIsActive() => native.pointerIsActive();
        }

        sealed class BodyTrackingView : VRTrackingProvider
        {
            readonly OpenXRBodyTrackingProvider provider;
            public BodyTrackingView(OpenXRBodyTrackingProvider provider) : base(provider) { this.provider = provider; }
            public override void Initialize(Transform trackingOrigin) => provider.Initialize(trackingOrigin);
            public override bool IsAvailable => provider.IsAvailable;
            public override bool IsJointActive(BodyJoint joint) => provider.IsJointActive(joint);
            public override Transform GetJointTransform(BodyJoint joint) => provider.GetJointTransform(joint);
        }

        sealed class NullTrackedObject : VRTrackedObject
        {
            public NullTrackedObject(Component component) : base(component) { }
            public override bool isValid => false;
            public override int index { get; set; }
        }
    }

    // Marks the root of an OpenXR rig and holds its head, standing in for the SteamVR Player.
    public sealed class OpenXRRigPlayerMarker : MonoBehaviour
    {
        public Transform hmdTransform;
    }

    // What the tracked objects of an OpenXR rig hang on: they track nothing.
    public sealed class OpenXRInertTracking : MonoBehaviour { }
}
