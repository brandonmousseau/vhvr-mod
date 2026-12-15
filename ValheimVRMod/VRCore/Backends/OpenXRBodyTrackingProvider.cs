using UnityEngine;
using ValheimVRMod.Utilities;
using ValheimVRMod.VRCore.BodyTracking;
using static ValheimVRMod.Utilities.LogUtils;

namespace ValheimVRMod.VRCore.Backends
{
    // Body tracking of the OpenXR rig from the runtime's body tracking (see VhvrBodyTrackingFeature), e.g. a Quest's
    // through Virtual Desktop: the hips act as the waist tracker, which "Auto" in the FBT tab picks up as SteamVR's
    // waist role. There are no foot joints in the upper body joint set, so the feet stay untracked.
    //
    // The joint follows the hips under the tracking origin it is given, the parent of the head and hands, whose poses
    // are relative to the same app space.
    public sealed class OpenXRBodyTrackingProvider : MonoBehaviour, IBodyTrackingProvider
    {
        private readonly float[] pose = new float[7];
        private Transform waist;
        private bool waistTracked;
        // What was last logged: null nothing yet.
        private bool? loggedTracked;

        public void Initialize(Transform trackingOrigin)
        {
            if (waist != null)
            {
                return;
            }
            waist = new GameObject("VHVR_BodyJoint_" + BodyJoint.Waist).transform;
            waist.SetParent(trackingOrigin, worldPositionStays: false);
        }

        public bool IsAvailable => IsJointActive(BodyJoint.Waist);

        public bool IsJointActive(BodyJoint joint)
        {
            if (joint != BodyJoint.Waist || waist == null)
            {
                return false;
            }
            // Read here too, not only in LateUpdate: caliberation asks for the joint from Update, possibly in the first
            // frame after the provider was made.
            updateWaist();
            return waistTracked;
        }

        public Transform GetJointTransform(BodyJoint joint) => IsJointActive(joint) ? waist : null;

        private void LateUpdate()
        {
            if (waist != null)
            {
                updateWaist();
                maybeLogPose();
            }
        }

        // To tell from a log whether the runtime's hips turn and move on their own or just follow the head. In tracking
        // space, with the turn of the hips counted from where they were first logged.
        private const float POSE_LOG_INTERVAL = 5;
        private const int MAX_POSE_LOGS = 60;
        private float lastPoseLogTime;
        private int poseLogs;
        private Quaternion? firstRotation;

        private void maybeLogPose()
        {
            if (!waistTracked || poseLogs >= MAX_POSE_LOGS || !VHVRConfig.IsHipTrackingEnabled() || VRPlayer.vrCam == null ||
                Time.unscaledTime - lastPoseLogTime < POSE_LOG_INTERVAL)
            {
                return;
            }
            lastPoseLogTime = Time.unscaledTime;
            poseLogs++;
            firstRotation = firstRotation ?? waist.localRotation;
            Vector3 turned = waist.localRotation * Quaternion.Inverse(firstRotation.Value) * Vector3.forward;
            Transform head = VRPlayer.vrCam.transform;
            LogDebug("OpenXR hips at " + waist.localPosition.ToString("F2") + " turned " +
                (Mathf.Atan2(turned.x, turned.z) * Mathf.Rad2Deg).ToString("0") + " degrees; head at " +
                head.localPosition.ToString("F2") + " facing " + head.localEulerAngles.y.ToString("0") + " degrees; " +
                OpenXRLoaderSetup.DescribeBodyTracking() + ".");
        }

        private int updatedFrame = -1;

        private void updateWaist()
        {
            if (updatedFrame == Time.frameCount)
            {
                return;
            }
            updatedFrame = Time.frameCount;
            // An untracked body leaves the joint where it was last seen, as SteamVR does with a tracker.
            waistTracked = OpenXRLoaderSetup.LocateHips(pose);
            if (waistTracked)
            {
                // OpenXR is right-handed; mirroring Z gives Unity's left-handed space.
                waist.localPosition = new Vector3(pose[0], pose[1], -pose[2]);
                waist.localRotation = new Quaternion(-pose[3], -pose[4], pose[5], pose[6]);
            }
            if (loggedTracked != waistTracked)
            {
                loggedTracked = waistTracked;
                LogInfo("OpenXR body tracking: hips " + (waistTracked ? "tracked" :
                    OpenXRLoaderSetup.BodyTrackerExists() ? "not tracked" : "unavailable (no body tracker)") + ".");
            }
        }
    }
}
