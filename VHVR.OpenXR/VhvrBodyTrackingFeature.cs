using System;
using System.Reflection;
using System.Runtime.InteropServices;
using UnityEngine.XR.OpenXR;
using UnityEngine.XR.OpenXR.Features;
using GetInstanceProcAddrFn = VHVR.OpenXR.VhvrActionsFeature.GetInstanceProcAddrFn;

namespace VHVR.OpenXR
{
    // The player's torso through XR_FB_body_tracking, which Virtual Desktop's OpenXR runtime (VDXR) passes on from a
    // Quest's body tracking: the hips stand in for a waist tracker.
    //
    // A body tracker with the default (upper body) joint set is created with the session. Where the runtime has
    // XR_META_body_tracking_fidelity, high fidelity is asked for, which on a Quest 3 tracks the torso with the
    // headset's cameras; otherwise, or on a Quest 2/Pro, the runtime infers it from the head and hands.
    //
    // The joints are located in a STAGE space of our own and taken to the app space here, not located in the app space:
    // VDXR (1.1.0) applies the inverse of the base space twice in xrLocateBodyJointsFB, which is only harmless for a space
    // at its origin, as STAGE is. The app space is elsewhere, and turned, as soon as the view has been recentered, and the
    // hips would then be off and move in another direction than the player.
    //
    // The joints are located at the predicted display time read by VhvrHandTrackingFeature. Only plain types cross
    // into the mod: positions and orientations in the app space and OpenXR's own (right-handed) convention.
    public sealed unsafe class VhvrBodyTrackingFeature : OpenXRFeature
    {
        public const string BodyTrackingExtension = "XR_FB_body_tracking";
        public const string FidelityExtension = "XR_META_body_tracking_fidelity";

        // The joint the mod asks for, as XrBodyJointFB numbers it.
        public const int JointHips = 1;

        // ---- OpenXR, as in openxr.h (64 bit) ----
        private const uint XR_TYPE_BODY_TRACKER_CREATE_INFO_FB = 1000076001;
        private const uint XR_TYPE_BODY_JOINTS_LOCATE_INFO_FB = 1000076002;
        private const uint XR_TYPE_BODY_JOINT_LOCATIONS_FB = 1000076005;
        private const uint XR_TYPE_BODY_TRACKING_FIDELITY_STATUS_META = 1000284000;
        private const uint XR_TYPE_REFERENCE_SPACE_CREATE_INFO = 37;
        private const uint XR_TYPE_SPACE_LOCATION = 42;
        private const int XR_REFERENCE_SPACE_TYPE_STAGE = 3;
        private const int XR_BODY_JOINT_SET_DEFAULT_FB = 0;
        private const int XR_BODY_JOINT_COUNT_FB = 70;
        private const int XR_BODY_TRACKING_FIDELITY_HIGH_META = 2;
        private const ulong XR_SPACE_LOCATION_ORIENTATION_VALID_BIT = 0x1;
        private const ulong XR_SPACE_LOCATION_POSITION_VALID_BIT = 0x2;

        [StructLayout(LayoutKind.Sequential)]
        private struct XrBodyTrackerCreateInfoFB
        {
            public uint type;
            public IntPtr next;
            public int bodyJointSet;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct XrBodyJointsLocateInfoFB
        {
            public uint type;
            public IntPtr next;
            public ulong baseSpace;
            public long time;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct XrBodyJointLocationFB
        {
            public ulong locationFlags;
            public float qx, qy, qz, qw;
            public float px, py, pz;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct XrBodyJointLocationsFB
        {
            public uint type;
            public IntPtr next;
            public uint isActive;
            public float confidence;
            public uint jointCount;
            public XrBodyJointLocationFB* jointLocations;
            public uint skeletonChangedCount;
            public long time;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct XrBodyTrackingFidelityStatusMETA
        {
            public uint type;
            public IntPtr next;
            public int fidelity;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct XrReferenceSpaceCreateInfo
        {
            public uint type;
            public IntPtr next;
            public int referenceSpaceType;
            public float qx, qy, qz, qw;
            public float px, py, pz;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct XrSpaceLocation
        {
            public uint type;
            public IntPtr next;
            public ulong locationFlags;
            public float qx, qy, qz, qw;
            public float px, py, pz;
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int CreateReferenceSpaceFn(ulong session, XrReferenceSpaceCreateInfo* createInfo, out ulong space);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int DestroySpaceFn(ulong space);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int LocateSpaceFn(ulong space, ulong baseSpace, long time, XrSpaceLocation* location);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int CreateBodyTrackerFn(ulong session, XrBodyTrackerCreateInfoFB* createInfo, out ulong bodyTracker);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int DestroyBodyTrackerFn(ulong bodyTracker);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int LocateBodyJointsFn(ulong bodyTracker, XrBodyJointsLocateInfoFB* locateInfo, XrBodyJointLocationsFB* locations);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int RequestBodyTrackingFidelityFn(ulong bodyTracker, int fidelity);

        private static GetInstanceProcAddrFn nextGetInstanceProcAddr;
        private static CreateBodyTrackerFn createBodyTracker;
        private static DestroyBodyTrackerFn destroyBodyTracker;
        private static LocateBodyJointsFn locateBodyJoints;
        private static DestroySpaceFn destroySpace;
        private static LocateSpaceFn locateSpace;

        private static ulong instance;
        private static ulong session;
        private static ulong appSpace;
        private static ulong tracker;
        // The space the joints are located in, 0 if there is none: they are then located in the app space.
        private static ulong stageSpace;
        // Where that space is in the app space.
        private static XrSpaceLocation stageInAppSpace;
        private static bool hasFidelity;
        private static readonly XrBodyJointLocationFB[] locations = new XrBodyJointLocationFB[XR_BODY_JOINT_COUNT_FB];
        // The frame the joints were last located in, so that several joints read in one frame cost one call.
        private static long locatedTime;
        private static bool locatedActive;

        // See VhvrHandTrackingFeature.OnEnable.
        protected override void OnEnable()
        {
            base.OnEnable();
            FieldInfo extensions = typeof(OpenXRFeature).GetField("openxrExtensionStrings", BindingFlags.Instance | BindingFlags.NonPublic);
            extensions?.SetValue(this, BodyTrackingExtension + " " + FidelityExtension);
        }

        // Whether a body tracker exists, i.e. the runtime has body tracking. It may still not be tracking the body.
        public static bool IsAvailable => tracker != 0;

        // How sure the runtime was of the body when it was last located, from 0 to 1.
        public static float Confidence { get; private set; }

        // Whether the torso was tracked by the headset's cameras when it was last located, rather than inferred from the
        // head and hands. Null where the runtime does not tell.
        public static bool? IsHighFidelity { get; private set; }

        // The pose of a body joint (an XrBodyJointFB value): position x, y, z and orientation x, y, z, w, in the app
        // space and OpenXR's convention. False, with nothing written, while the runtime does not track the body or
        // does not know where the joint is.
        public static bool LocateJoint(int joint, float[] pose)
        {
            if (joint < 0 || joint >= XR_BODY_JOINT_COUNT_FB || pose == null || pose.Length < 7 || !locate())
            {
                return false;
            }
            XrBodyJointLocationFB location = locations[joint];
            const ulong valid = XR_SPACE_LOCATION_ORIENTATION_VALID_BIT | XR_SPACE_LOCATION_POSITION_VALID_BIT;
            if ((location.locationFlags & valid) != valid)
            {
                return false;
            }
            if (stageSpace == 0)
            {
                pose[0] = location.px;
                pose[1] = location.py;
                pose[2] = location.pz;
                pose[3] = location.qx;
                pose[4] = location.qy;
                pose[5] = location.qz;
                pose[6] = location.qw;
                return true;
            }

            XrSpaceLocation stage = stageInAppSpace;
            // The joint's position turned by the stage's orientation q: v + 2w(q x v) + 2q x (q x v).
            float tx = 2 * (stage.qy * location.pz - stage.qz * location.py);
            float ty = 2 * (stage.qz * location.px - stage.qx * location.pz);
            float tz = 2 * (stage.qx * location.py - stage.qy * location.px);
            pose[0] = stage.px + location.px + stage.qw * tx + stage.qy * tz - stage.qz * ty;
            pose[1] = stage.py + location.py + stage.qw * ty + stage.qz * tx - stage.qx * tz;
            pose[2] = stage.pz + location.pz + stage.qw * tz + stage.qx * ty - stage.qy * tx;
            pose[3] = stage.qw * location.qx + stage.qx * location.qw + stage.qy * location.qz - stage.qz * location.qy;
            pose[4] = stage.qw * location.qy - stage.qx * location.qz + stage.qy * location.qw + stage.qz * location.qx;
            pose[5] = stage.qw * location.qz + stage.qx * location.qy - stage.qy * location.qx + stage.qz * location.qw;
            pose[6] = stage.qw * location.qw - stage.qx * location.qx - stage.qy * location.qy - stage.qz * location.qz;
            return true;
        }

        private static bool locate()
        {
            long time = VhvrHandTrackingFeature.PredictedDisplayTime;
            if (time == locatedTime)
            {
                return locatedActive;
            }
            locatedTime = time;
            locatedActive = false;
            ulong space = appSpace != 0 ? appSpace : GetCurrentAppSpace();
            if (tracker == 0 || locateBodyJoints == null || time == 0 || space == 0)
            {
                return false;
            }
            if (stageSpace != 0)
            {
                var stage = new XrSpaceLocation { type = XR_TYPE_SPACE_LOCATION };
                const ulong valid = XR_SPACE_LOCATION_ORIENTATION_VALID_BIT | XR_SPACE_LOCATION_POSITION_VALID_BIT;
                if (locateSpace(stageSpace, space, time, &stage) < 0 || (stage.locationFlags & valid) != valid)
                {
                    return false;
                }
                stageInAppSpace = stage;
                space = stageSpace;
            }
            var info = new XrBodyJointsLocateInfoFB { type = XR_TYPE_BODY_JOINTS_LOCATE_INFO_FB, baseSpace = space, time = time };
            var fidelity = new XrBodyTrackingFidelityStatusMETA { type = XR_TYPE_BODY_TRACKING_FIDELITY_STATUS_META };
            fixed (XrBodyJointLocationFB* joints = locations)
            {
                var result = new XrBodyJointLocationsFB
                {
                    type = XR_TYPE_BODY_JOINT_LOCATIONS_FB,
                    next = hasFidelity ? (IntPtr)(&fidelity) : IntPtr.Zero,
                    jointCount = XR_BODY_JOINT_COUNT_FB,
                    jointLocations = joints,
                };
                locatedActive = locateBodyJoints(tracker, &info, &result) >= 0 && result.isActive != 0;
                Confidence = locatedActive ? result.confidence : 0;
                IsHighFidelity = hasFidelity && locatedActive ?
                    fidelity.fidelity == XR_BODY_TRACKING_FIDELITY_HIGH_META : (bool?)null;
            }
            return locatedActive;
        }

        // Only kept to resolve the extension's functions: nothing is hooked.
        protected override IntPtr HookGetInstanceProcAddr(IntPtr func)
        {
            nextGetInstanceProcAddr = Marshal.GetDelegateForFunctionPointer<GetInstanceProcAddrFn>(func);
            return func;
        }

        private static T Resolve<T>(string name) where T : Delegate
        {
            IntPtr namePtr = Marshal.StringToHGlobalAnsi(name);
            try
            {
                return nextGetInstanceProcAddr != null &&
                    nextGetInstanceProcAddr(instance, namePtr, out IntPtr function) >= 0 && function != IntPtr.Zero ?
                    Marshal.GetDelegateForFunctionPointer<T>(function) : null;
            }
            finally
            {
                Marshal.FreeHGlobal(namePtr);
            }
        }

        protected override bool OnInstanceCreate(ulong xrInstance)
        {
            instance = xrInstance;
            // The plugin goes on either way: without body tracking the hips are inferred from the head.
            return true;
        }

        protected override void OnAppSpaceChange(ulong xrSpace)
        {
            appSpace = xrSpace;
            locatedTime = 0;
        }

        protected override void OnSessionCreate(ulong xrSession)
        {
            session = xrSession;
            try
            {
                createTracker();
            }
            catch (Exception e)
            {
                VhvrActionsFeature.LogWarning("VHVR OpenXR body tracking could not be set up: " + e);
            }
        }

        private static void createTracker()
        {
            if (!OpenXRRuntime.IsExtensionEnabled(BodyTrackingExtension))
            {
                VhvrActionsFeature.LogInfo("OpenXR body tracking: the runtime does not have " + BodyTrackingExtension +
                    " (with Virtual Desktop, VDXR must be the runtime and body tracking on in the streamer).");
                return;
            }
            createBodyTracker = Resolve<CreateBodyTrackerFn>("xrCreateBodyTrackerFB");
            destroyBodyTracker = Resolve<DestroyBodyTrackerFn>("xrDestroyBodyTrackerFB");
            locateBodyJoints = Resolve<LocateBodyJointsFn>("xrLocateBodyJointsFB");
            if (createBodyTracker == null || destroyBodyTracker == null || locateBodyJoints == null)
            {
                VhvrActionsFeature.LogWarning("OpenXR body tracking: the runtime's body tracking functions are missing.");
                return;
            }
            var info = new XrBodyTrackerCreateInfoFB
            {
                type = XR_TYPE_BODY_TRACKER_CREATE_INFO_FB,
                bodyJointSet = XR_BODY_JOINT_SET_DEFAULT_FB,
            };
            int result = createBodyTracker(session, &info, out ulong created);
            if (result < 0)
            {
                VhvrActionsFeature.LogWarning("OpenXR body tracking: no body tracker (" + result + ").");
                return;
            }
            tracker = created;
            locatedTime = 0;
            createStageSpace();
            string fidelity = "";
            hasFidelity = OpenXRRuntime.IsExtensionEnabled(FidelityExtension);
            if (hasFidelity)
            {
                var requestFidelity = Resolve<RequestBodyTrackingFidelityFn>("xrRequestBodyTrackingFidelityMETA");
                int fidelityResult = requestFidelity == null ? -1 : requestFidelity(tracker, XR_BODY_TRACKING_FIDELITY_HIGH_META);
                fidelity = fidelityResult >= 0 ? ", high fidelity requested" : ", high fidelity refused (" + fidelityResult + ")";
            }
            VhvrActionsFeature.LogInfo("OpenXR body tracking is on" + fidelity + ".");
        }

        private static void createStageSpace()
        {
            var createReferenceSpace = Resolve<CreateReferenceSpaceFn>("xrCreateReferenceSpace");
            destroySpace = Resolve<DestroySpaceFn>("xrDestroySpace");
            locateSpace = Resolve<LocateSpaceFn>("xrLocateSpace");
            var info = new XrReferenceSpaceCreateInfo
            {
                type = XR_TYPE_REFERENCE_SPACE_CREATE_INFO,
                referenceSpaceType = XR_REFERENCE_SPACE_TYPE_STAGE,
                qw = 1,
            };
            ulong created = 0;
            int result = createReferenceSpace == null || destroySpace == null || locateSpace == null ?
                -1 : createReferenceSpace(session, &info, out created);
            stageSpace = result >= 0 ? created : 0;
            if (result < 0)
            {
                VhvrActionsFeature.LogWarning("OpenXR body tracking: no stage space (" + result + "); using the app space.");
            }
        }

        private static void destroyTracker()
        {
            if (stageSpace != 0 && destroySpace != null)
            {
                destroySpace(stageSpace);
            }
            stageSpace = 0;
            Confidence = 0;
            IsHighFidelity = null;
            if (tracker != 0 && destroyBodyTracker != null)
            {
                destroyBodyTracker(tracker);
            }
            tracker = 0;
            locatedTime = 0;
            locatedActive = false;
        }

        protected override void OnSessionDestroy(ulong xrSession)
        {
            if (xrSession == session)
            {
                destroyTracker();
                session = 0;
                appSpace = 0;
            }
        }

        protected override void OnInstanceDestroy(ulong xrInstance)
        {
            if (xrInstance == instance)
            {
                destroyTracker();
                instance = 0;
                session = 0;
                appSpace = 0;
            }
        }
    }
}
