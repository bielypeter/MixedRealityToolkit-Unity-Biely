// Disable "missing XML comment" warning for samples. While nice to have, this XML documentation is not required for samples.
#pragma warning disable CS1591

using UnityEngine;
using UnityEngine.XR;

namespace MixedReality.Toolkit.Examples.Demos
{
    /// <summary>
    /// Holds a world-space panel at a fixed height in front of the wearer, upright.
    /// Added at runtime by <c>SimulationLoader</c>.
    /// </summary>
    /// <remarks>
    /// Following keeps the controls with the driver, which a world-anchored panel cannot do once the real
    /// chair moves off. Height is absolute rather than relative to the eyes, so it does not shift with the
    /// wearer's posture, and the panel never pitches or rolls with the head.
    /// </remarks>
    public class PanelAnchor : MonoBehaviour
    {
        /// <summary>
        /// Seconds a static panel keeps re-centring before it locks. The headset pose is not valid for the
        /// first frames after a scene load, so placing immediately drops the panel wherever the untracked
        /// camera happened to point - which is how the menu ended up behind the user.
        /// </summary>
        private const float SettleSeconds = 1f;

        private float dropBelowEye = 0.1f;
        private float distance = 0.55f;
        private float height;
        private bool follow;
        private bool heightLocked;
        private float settleUntil;

        /// <summary>
        /// Places the panel <paramref name="dropBelowEye"/> metres under the wearer's eyes, sampled while
        /// tracking settles and then held, so the panel does not bob as they move. With
        /// <paramref name="follow"/> off it also stops re-centring once settled, so re-entering a scene
        /// always puts it back in front of the wearer and it then stays put.
        /// </summary>
        public void Place(float dropBelowEye, float distance, bool follow)
        {
            this.dropBelowEye = dropBelowEye;
            this.distance = distance;
            this.follow = follow;
            heightLocked = false;
            settleUntil = Time.time + SettleSeconds;
            Apply();
        }

        // After the camera's pose is final for the frame.
        private void LateUpdate()
        {
            Apply();

            if (Time.time >= settleUntil && HeadIsTracked())
            {
                heightLocked = true; // stop following the eyes up and down
                if (!follow)
                {
                    enabled = false; // static: locked in place, nothing more to do
                }
            }
        }

        /// <summary>True once the headset reports a real pose, or when there is no device to ask.</summary>
        private static bool HeadIsTracked()
        {
            InputDevice head = InputDevices.GetDeviceAtXRNode(XRNode.CenterEye);
            return !head.isValid
                || (head.TryGetFeatureValue(CommonUsages.isTracked, out bool tracked) && tracked);
        }

        private void Apply()
        {
            Camera cam = Camera.main;
            if (cam == null)
            {
                return;
            }

            // Flattened, so the panel never pitches or rolls with the head.
            Vector3 forward = Vector3.ProjectOnPlane(cam.transform.forward, Vector3.up);
            if (forward.sqrMagnitude < 1e-6f)
            {
                // Looking straight up or down: the head's up axis still says which way the wearer faces.
                forward = Vector3.ProjectOnPlane(cam.transform.up, Vector3.up);
            }
            if (forward.sqrMagnitude < 1e-6f)
            {
                return;
            }
            forward.Normalize();

            Vector3 head = cam.transform.position;
            if (!heightLocked)
            {
                // Relative to the eyes, so it reads the same seated or standing.
                height = head.y - dropBelowEye;
            }
            transform.position = new Vector3(head.x, 0f, head.z) + forward * distance + Vector3.up * height;
            transform.rotation = Quaternion.LookRotation(forward, Vector3.up);
        }
    }
}
#pragma warning restore CS1591
