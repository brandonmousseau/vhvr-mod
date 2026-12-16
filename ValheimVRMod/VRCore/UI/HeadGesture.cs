using System.Collections.Generic;
using UnityEngine;

namespace ValheimVRMod.VRCore.UI
{
    // Tells a nod (yes) and a head shake (no) apart from looking around, from how the head turns relative to the VR
    // rig, so that turning the player with the controls does not count.
    public class HeadGesture
    {
        public enum Gesture
        {
            None,
            Nod,
            Shake
        }

        private struct Sample
        {
            public float time;
            public float pitch;
            public float yaw;
        }

        // A nod is a swing down and back up, both by at least this much, in degrees.
        private const float NOD_SWING = 10f;
        private const float NOD_DURATION = 0.8f;
        // A shake is three swings, as in left, right and left, each by at least as much as a nod's. The first one
        // starts from looking ahead rather than from the far side, so it only needs half. Dropping a transcription
        // by mistake costs less than sending one, so a shake may be less strict than a nod.
        private const float SHAKE_SWING = NOD_SWING;
        private const float SHAKE_FIRST_SWING = SHAKE_SWING / 2;
        // Three swings at the pace of a nod's two, plus some slack for a slower, deliberate shake.
        private const float SHAKE_DURATION = 1.4f;
        // How far the head may turn the other way during a gesture: a nod barely turns sideways, and a shake barely
        // tilts. Looking from one thing to another usually does both.
        private const float MAX_CROSS_RANGE = 10f;
        // The head tilts somewhat while shaking. This is only measured over the shake itself, not over what the
        // head did before it.
        private const float SHAKE_MAX_CROSS_RANGE = 15f;

        private readonly List<Sample> samples = new List<Sample>();

        // Forgets the movement so far, so that only movement after this can make a gesture.
        public void Reset()
        {
            samples.Clear();
        }

        // Call once a frame. Returns a gesture once, on the frame it completes.
        public Gesture Update(Transform head)
        {
            Transform rig = head.parent;
            Vector3 forward = rig == null ? head.forward : rig.InverseTransformDirection(head.forward);
            float pitch = Mathf.Asin(Mathf.Clamp(forward.y, -1f, 1f)) * Mathf.Rad2Deg;
            float yaw = Mathf.Atan2(forward.x, forward.z) * Mathf.Rad2Deg;
            float now = Time.unscaledTime;

            samples.Add(new Sample { time = now, pitch = pitch, yaw = yaw });
            float oldest = now - Mathf.Max(NOD_DURATION, SHAKE_DURATION);
            int expired = 0;
            while (expired < samples.Count && samples[expired].time < oldest)
            {
                expired++;
            }
            samples.RemoveRange(0, expired);

            Gesture gesture = Detect(now);
            if (gesture != Gesture.None)
            {
                // A gesture counts once, and its end does not start another.
                samples.Clear();
            }
            return gesture;
        }

        private Gesture Detect(float now)
        {
            int nodStart = FirstSampleSince(now - NOD_DURATION);
            if (Range(nodStart, s => s.yaw, unwrap: true) < MAX_CROSS_RANGE)
            {
                List<int> swings = Swings(nodStart, s => s.pitch, NOD_SWING, unwrap: false);
                for (int i = 0; i + 1 < swings.Count; i++)
                {
                    if (swings[i] < 0 && swings[i + 1] > 0)
                    {
                        return Gesture.Nod;
                    }
                }
            }

            int shakeStart = FirstSampleSince(now - SHAKE_DURATION);
            int gestureStart;
            if (ShakeSwings(shakeStart, out gestureStart) >= 3 &&
                Range(gestureStart, s => s.pitch, unwrap: false) < SHAKE_MAX_CROSS_RANGE)
            {
                return Gesture.Shake;
            }

            return Gesture.None;
        }

        // How many yaw swings of a shake there are since start, and from which sample the first of them starts.
        // Unlike Swings(), the first swing is measured from the far end of where the head was before it, and only
        // needs SHAKE_FIRST_SWING.
        private int ShakeSwings(int start, out int gestureStart)
        {
            gestureStart = start;
            if (samples.Count <= start)
            {
                return 0;
            }

            float min = Angle(start, start, s => s.yaw, unwrap: true);
            float max = min;
            int minIndex = start;
            int maxIndex = start;
            int direction = 0;
            float extreme = 0;
            int i = start + 1;
            for (; i < samples.Count && direction == 0; i++)
            {
                float a = Angle(start, i, s => s.yaw, unwrap: true);
                if (a < min)
                {
                    min = a;
                    minIndex = i;
                }
                if (a > max)
                {
                    max = a;
                    maxIndex = i;
                }
                if (a - min >= SHAKE_FIRST_SWING)
                {
                    direction = 1;
                    gestureStart = minIndex;
                    extreme = a;
                }
                else if (max - a >= SHAKE_FIRST_SWING)
                {
                    direction = -1;
                    gestureStart = maxIndex;
                    extreme = a;
                }
            }
            if (direction == 0)
            {
                return 0;
            }

            int count = 1;
            for (; i < samples.Count; i++)
            {
                float a = Angle(start, i, s => s.yaw, unwrap: true);
                if ((a - extreme) * direction > 0)
                {
                    // Still swinging the same way.
                    extreme = a;
                }
                else if (Mathf.Abs(a - extreme) >= SHAKE_SWING)
                {
                    direction = -direction;
                    count++;
                    extreme = a;
                }
            }
            return count;
        }

        private int FirstSampleSince(float time)
        {
            int i = 0;
            while (i < samples.Count && samples[i].time < time)
            {
                i++;
            }
            return i;
        }

        // The angle of a sample relative to the first one from start, so that yaw does not jump at +-180.
        private float Angle(int start, int i, System.Func<Sample, float> angle, bool unwrap)
        {
            return unwrap ? Mathf.DeltaAngle(angle(samples[start]), angle(samples[i])) : angle(samples[i]);
        }

        private float Range(int start, System.Func<Sample, float> angle, bool unwrap)
        {
            float min = float.MaxValue;
            float max = float.MinValue;
            for (int i = start; i < samples.Count; i++)
            {
                float a = Angle(start, i, angle, unwrap);
                min = Mathf.Min(min, a);
                max = Mathf.Max(max, a);
            }
            return samples.Count > start ? max - min : 0;
        }

        // The directions (+1 or -1) of the successive swings, each of which turns at least minSwing degrees away
        // from where the previous one ended.
        private List<int> Swings(int start, System.Func<Sample, float> angle, float minSwing, bool unwrap)
        {
            var swings = new List<int>();
            if (samples.Count <= start)
            {
                return swings;
            }

            float extreme = Angle(start, start, angle, unwrap);
            int direction = 0;
            for (int i = start + 1; i < samples.Count; i++)
            {
                float a = Angle(start, i, angle, unwrap);
                if (direction != 0 && (a - extreme) * direction > 0)
                {
                    // Still swinging the same way.
                    extreme = a;
                }
                else if (Mathf.Abs(a - extreme) >= minSwing)
                {
                    direction = a > extreme ? 1 : -1;
                    swings.Add(direction);
                    extreme = a;
                }
            }
            return swings;
        }
    }
}
