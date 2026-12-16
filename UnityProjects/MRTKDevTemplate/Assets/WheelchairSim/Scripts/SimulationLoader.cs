using System.Collections;
using MixedReality.Toolkit;
using MixedReality.Toolkit.Examples.Demos;
using PupilLabs.PICO;
using Unity.XR.CoreUtils;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace WheelchairSim
{
    /// <summary>
    /// Put in an interface scene (Interface1 / Interface2 / Interface3). With <see cref="Simulate"/> on, it loads the shared
    /// simulation scene additively and seats the user in the virtual wheelchair: the XR rig and the interface panel are
    /// parented to the chair, so both move with it. With it off, the scene is untouched (real chair over BLE only).
    /// </summary>
    [DefaultExecutionOrder(-100)]
    public class SimulationLoader : MonoBehaviour
    {
        [Tooltip("Load the virtual apartment and drive the simulated chair. Turn off to use only the real chair.")]
        [SerializeField]
        private bool simulate = true;

        [SerializeField]
        private string simSceneName = "WheelchairSim";

        [Tooltip("Don't connect to the real chair while simulating.")]
        [SerializeField]
        private bool disableBleWhileSimulating = true;

        [Tooltip("Log the run to CSV. Off where the apartment is only a backdrop (main menu).")]
        [SerializeField]
        private bool recordSession = true;

        [Header("Seating")]
        [Tooltip("Sets the rig's camera height to a seated eye height. Applies when the device has no floor tracking " +
                 "(Editor simulator, device-origin tracking); with floor tracking the user's real head height is used.")]
        [SerializeField]
        private bool overrideEyeHeight = true;

        [SerializeField, Range(0.8f, 1.8f)]
        private float seatedEyeHeight = 1.6f;

        [Tooltip("Move AND turn the rig at start so the headset ends up exactly on the chair's SeatMount. Without it " +
                 "the headset's real offset and facing relative to the room origin are added on top of the seat, " +
                 "which puts the user beside the chair and pointing some arbitrary way.")]
        [SerializeField]
        private bool seatUserOnStart = true;

        [Tooltip("Put the eyes exactly Seated Eye Height above the seat, instead of wherever the headset reports. " +
                 "Floor tracking measures from the real floor, so a standing or differently-seated tester ends up " +
                 "floating above the chair.")]
        [SerializeField]
        private bool pinEyeHeight = true;

        [Tooltip("Lower the interface panel to the user's measured eye height instead of the authored 1.2 m, so it " +
                 "sits in front of the face whatever height the headset reports.")]
        [SerializeField]
        private bool panelAtEyeHeight = true;

        [Tooltip("How far below eye level the panel centre sits, so it doesn't cover the view ahead.")]
        [SerializeField, Range(0f, 0.6f)]
        private float panelDropBelowEye = 0.1f;

        [Tooltip("Real chair: the panel turns and travels with the wearer. Off = placed once at start, then static (the menu).")]
        [SerializeField]
        private bool panelFollowsHead = true;

        [Tooltip("Interface panel to mount on the chair. Empty = the canvas of the JoystickController / GazeArrowPad / GazeSpeedPad in this scene.")]
        [SerializeField]
        private Transform panel;

        [Tooltip("Keep the panel where it is placed in this scene, relative to the XR rig, and carry it with the chair. " +
                 "Off = snap it to the chair's PanelMount.")]
        [SerializeField]
        private bool keepPanelScenePose = true;

        [Header("Display")]
        [Tooltip("Opaque background so a headset shows the virtual apartment (VR) instead of passthrough.")]
        [SerializeField]
        private bool forceOpaqueCamera = true;

        [SerializeField]
        private Color backgroundColor = new Color(0.62f, 0.72f, 0.82f, 1f);

        /// <summary>
        /// Set by the main menu; when it has a value it replaces <see cref="Simulate"/> in every interface scene.
        /// Null (scene opened directly) keeps the Inspector value.
        /// </summary>
        public static bool? SimulateOverride;

        // Keeps a stale choice from leaking into the next play session when domain reload is off.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics() => SimulateOverride = null;

        public bool Simulate
        {
            get => simulate;
            set => simulate = value;
        }

        public SimulatedWheelchair Chair { get; private set; }

        private void Awake()
        {
            // The app drives the real chair only; the simulation below is kept for reference but never runs.
            simulate = false;

            if (simulate && disableBleWhileSimulating)
            {
                // Disabled so the interface never reaches the real chair (ChairLink then holds it at neutral).
                foreach (TestBle ble in FindObjectsOfType<TestBle>())
                {
                    ble.enabled = false;
                }
            }

            // Both loggers decide in OnEnable whether to open a file, so this has to be set before them —
            // and before the mode branch in Start, or a real run would keep the static default (true) and
            // the menu would log its own backdrop.
            SimSession.Recording = recordSession;
        }

        private IEnumerator Start()
        {
            Transform panelTarget = panel != null ? panel : FindInterfacePanel();

            ApplySeeThrough();

            if (!simulate)
            {
                // No virtual chair to mount the panel on, and the real one drives away from the
                // tracking origin, so the headset carries it instead.
                yield return null; // the camera and its tracked pose are ready after the first frame
                PlacePanel(panelTarget);
                AttachRealChairExtras(panelTarget);
                yield break;
            }

            if (!SceneManager.GetSceneByName(simSceneName).isLoaded)
            {
                AsyncOperation load = SceneManager.LoadSceneAsync(simSceneName, LoadSceneMode.Additive);
                if (load == null)
                {
                    Debug.LogError($"[SimulationLoader] Scene '{simSceneName}' is not in Build Settings. Run MRTK > Wheelchair Sim > Build Sim Scene.");
                    yield break;
                }
                yield return load;
            }

            Chair = FindObjectOfType<SimulatedWheelchair>();
            if (Chair == null)
            {
                Debug.LogError($"[SimulationLoader] No SimulatedWheelchair in '{simSceneName}'.");
                yield break;
            }

            XROrigin origin = FindObjectOfType<XROrigin>();

            // The panel's pose relative to the rig as placed in the scene, taken before the rig is moved onto the chair.
            bool keepPose = keepPanelScenePose && origin != null && panelTarget != null;
            Vector3 panelLocalPos = keepPose ? origin.transform.InverseTransformPoint(panelTarget.position) : Vector3.zero;
            Quaternion panelLocalRot = keepPose ? Quaternion.Inverse(origin.transform.rotation) * panelTarget.rotation : Quaternion.identity;

            MountRig(origin);
            MountPanel(panelTarget, keepPose ? Chair.SeatMount : Chair.PanelMount, panelLocalPos, panelLocalRot);
            Chair.IgnoreOwnColliders();

            if (forceOpaqueCamera)
            {
                // MRTK's camera settings would switch back to the (passthrough) clear mode, so take over.
                foreach (CameraSettingsManager settings in FindObjectsOfType<CameraSettingsManager>())
                {
                    settings.enabled = false;
                }
            }

            yield return null; // after the first frame, once the rig has set up tracking and the camera

            if (overrideEyeHeight && origin != null)
            {
                ApplySeatedEyeHeight(origin);
            }

            if (seatUserOnStart)
            {
                SeatUser();
            }

            if (panelAtEyeHeight)
            {
                LowerPanelToEyeHeight(panelTarget);
            }

            if (forceOpaqueCamera)
            {
                Camera cam = Camera.main;
                if (cam != null)
                {
                    cam.clearFlags = CameraClearFlags.SolidColor;
                    cam.backgroundColor = backgroundColor;
                }
            }
        }

        private void MountRig(XROrigin origin)
        {
            if (origin == null)
            {
                Debug.LogWarning("[SimulationLoader] No XR Origin found; the camera won't ride the chair.");
                return;
            }

            origin.transform.SetParent(Chair.SeatMount, false);
            origin.transform.localPosition = Vector3.zero;
            origin.transform.localRotation = Quaternion.identity;
        }

        private void ApplySeatedEyeHeight(XROrigin origin)
        {
            // With floor tracking the headset reports the real (seated) head height; leave it alone.
            if (origin.CurrentTrackingOriginMode == UnityEngine.XR.TrackingOriginModeFlags.Floor)
            {
                return;
            }

            origin.CameraYOffset = seatedEyeHeight;
            // Without an XR device (Editor simulator) XROrigin doesn't apply the offset itself.
            if (origin.CameraFloorOffsetObject != null)
            {
                Transform offset = origin.CameraFloorOffsetObject.transform;
                offset.localPosition = new Vector3(offset.localPosition.x, seatedEyeHeight, offset.localPosition.z);
            }
        }

        /// <summary>
        /// Puts the headset on the chair's <see cref="SimulatedWheelchair.SeatMount"/>: turns the rig so the user's
        /// facing becomes the chair's forward, then slides it so the head is over the seat. Public so a button can
        /// re-seat the user mid-session.
        /// </summary>
        /// <remarks>
        /// <see cref="MountRig"/> only parents the rig; the headset pose is still measured from the room origin the
        /// PICO established, so both the user's distance from that origin and their facing leak through. Height is
        /// left as tracked, so with floor tracking the user keeps their real (seated) eye height.
        /// </remarks>
        public void SeatUser()
        {
            XROrigin origin = FindObjectOfType<XROrigin>();
            if (origin == null || Chair == null || origin.transform.parent != Chair.SeatMount)
            {
                return;
            }

            Camera cam = origin.Camera != null ? origin.Camera : Camera.main;
            if (cam == null)
            {
                Debug.LogWarning("[SimulationLoader] No camera to seat.");
                return;
            }

            Transform seat = Chair.SeatMount;
            Vector3 before = seat.InverseTransformPoint(cam.transform.position);

            // Turn first: rotating about the seat moves the head too, so the slide has to be measured afterwards.
            float yawError = Mathf.DeltaAngle(cam.transform.eulerAngles.y, seat.eulerAngles.y);
            origin.transform.RotateAround(seat.position, Vector3.up, yawError);

            // A shift of the rig moves the camera by the same amount, whatever the rig's own rotation.
            Vector3 camInSeat = seat.InverseTransformPoint(cam.transform.position);
            Vector3 rig = origin.transform.localPosition;

            // The rig only turns about up, so a change in its local Y moves the eyes by the same amount.
            float heightFix = pinEyeHeight ? seatedEyeHeight - camInSeat.y : 0f;
            origin.transform.localPosition =
                new Vector3(rig.x - camInSeat.x, rig.y + heightFix, rig.z - camInSeat.z);

            Debug.Log($"[SimulationLoader] Seated: tracking={origin.CurrentTrackingOriginMode}, " +
                      $"head was {before:F2} from the seat facing {yawError:F0} deg off, " +
                      $"tracked eye height {camInSeat.y:F2} m -> {seatedEyeHeight:F2} m (fix {heightFix:F2}), " +
                      $"now {seat.InverseTransformPoint(cam.transform.position):F2}.");
        }

        /// <summary>
        /// Drops the panel to the height the headset actually reports, so it sits in front of the face rather than at
        /// the authored 1.2 m. Keeps its horizontal place on the chair, so it still rides along.
        /// </summary>
        private void LowerPanelToEyeHeight(Transform panelTarget)
        {
            if (panelTarget == null)
            {
                return;
            }

            Camera cam = Camera.main;
            if (cam == null)
            {
                return;
            }

            Vector3 p = panelTarget.position;
            panelTarget.position = new Vector3(p.x, cam.transform.position.y - panelDropBelowEye, p.z);
            Debug.Log($"[SimulationLoader] Panel height {p.y:F2} -> {panelTarget.position.y:F2} " +
                      $"(eye {cam.transform.position.y:F2}).");
        }

        /// <summary>
        /// Adds the pieces a real run needs, so no scene has to carry them: the connection status on the
        /// panel (the menu's too, so you can see the chair is connected before picking an interface), and in
        /// interfaces the run log. Both sit on this object, next to <c>TestBle</c> and the bridge.
        /// </summary>
        private void AttachRealChairExtras(Transform panelTarget)
        {
            if (ChairLink.Instance != null && panelTarget is RectTransform panelRect)
            {
                gameObject.AddComponent<BleStatusLabel>().Attach(panelRect);
            }

            if (GetComponent<WheelchairBridge>() != null && GetComponent<RealRunLogger>() == null)
            {
                gameObject.AddComponent<RealRunLogger>();
            }
        }

        /// <summary>
        /// Real chair: show the room through the cameras. Simulation: hide it behind the apartment.
        /// </summary>
        private void ApplySeeThrough()
        {
            // Lives on the DontDestroyOnLoad ServiceLocator and is inactive until that activates its
            // children, which can be after this runs (execution order -100), so include inactive.
            PXRSeeThroughManager seeThrough = FindObjectOfType<PXRSeeThroughManager>(true);
            if (seeThrough == null)
            {
                Debug.LogWarning("[SimulationLoader] No PXRSeeThroughManager; passthrough left as it is.");
                return;
            }
            seeThrough.EnableSeeThrough(!simulate);
        }

        /// <summary>
        /// Puts the panel in front of the wearer, for the real chair: there is no virtual seat to mount it
        /// to, and a panel left at the tracking origin is lost as soon as the chair drives off.
        /// </summary>
        private void PlacePanel(Transform target)
        {
            if (target == null)
            {
                Debug.LogWarning("[SimulationLoader] No interface panel found; it will stay where it is.");
                return;
            }

            if (Camera.main == null)
            {
                Debug.LogWarning("[SimulationLoader] No camera to place the panel against.");
                return;
            }

            // The panel is a root object, so its local position is its authored world pose; keep the
            // per-scene distance in front (0.55 in the interfaces, 0.7 in the menu).
            float forward = target.localPosition.z;
            target.gameObject.AddComponent<PanelAnchor>().Place(panelDropBelowEye, forward, panelFollowsHead);
            Debug.Log($"[SimulationLoader] Panel placed {forward:F2} m ahead, {panelDropBelowEye:F2} m below eye level, " +
                      $"{(panelFollowsHead ? "following the wearer" : "static")}.");
        }

        private static void MountPanel(Transform target, Transform mount, Vector3 localPosition, Quaternion localRotation)
        {
            if (target == null)
            {
                Debug.LogWarning("[SimulationLoader] No interface panel found; it will stay where it is.");
                return;
            }

            // Keeps its local scale (0.001 = 1 canvas unit per mm) because the mounts aren't scaled.
            target.SetParent(mount, false);
            target.localPosition = localPosition;
            target.localRotation = localRotation;
        }

        private static Transform FindInterfacePanel()
        {
            Component control = FindObjectOfType<JoystickController>();
            if (control == null)
            {
                control = FindObjectOfType<GazeArrowPad>();
            }
            if (control == null)
            {
                control = FindObjectOfType<GazeSpeedPad>();
            }
            if (control == null)
            {
                return null;
            }

            Canvas canvas = control.GetComponentInParent<Canvas>();
            return canvas != null ? canvas.rootCanvas.transform : control.transform.root;
        }
    }
}
