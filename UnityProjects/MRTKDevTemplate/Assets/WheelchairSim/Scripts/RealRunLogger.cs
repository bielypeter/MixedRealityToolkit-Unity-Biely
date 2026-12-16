using System.Globalization;
using System.IO;
using System.Text;
using MixedReality.Toolkit.Examples.Demos;
using UnityEngine;

namespace WheelchairSim
{
    /// <summary>
    /// Writes a real-chair run to <c>&lt;run&gt;.csv</c> at a fixed rate: the commands the interface produced and
    /// how the Bluetooth link was doing.
    /// </summary>
    /// <remarks>
    /// <see cref="WheelchairSessionLogger"/> cannot be used for this: it reads pose, speed, collisions and path
    /// length off <see cref="SimulatedWheelchair"/>, none of which exist for a real chair, and it writes nothing
    /// at all when that reference is missing. Files are still named through <see cref="SimSession"/>, so a run
    /// lands next to the simulated ones as <c>Interface&lt;N&gt;_&lt;timestamp&gt;.csv</c>.
    /// </remarks>
    public class RealRunLogger : MonoBehaviour
    {
        private const string Header = "t,cmdX,cmdY,interface,ble";

        [Tooltip("Seconds between rows (0.05 = 20 Hz, the same rate TestBle sends to the chair).")]
        [SerializeField, Min(0.005f)]
        private float sampleInterval = 0.05f;

        private WheelchairBridge bridge;
        private TestBle ble;
        private StreamWriter writer;
        private float startTime;
        private float sampleTimer;
        private float flushTimer;

        public string CurrentPath { get; private set; }

        private void OnEnable()
        {
            bridge = GetComponent<WheelchairBridge>();
            ble = GetComponent<TestBle>();
            Open();
        }

        private void OnDisable() => Close();

        private void OnApplicationPause(bool paused)
        {
            if (paused)
            {
                writer?.Flush();
            }
        }

        private void Open()
        {
            if (!SimSession.Recording || bridge == null)
            {
                return;
            }

            SimSession.New();
            CurrentPath = SimSession.PathFor(string.Empty);
            writer = new StreamWriter(CurrentPath, false, new UTF8Encoding(false));
            writer.WriteLine(Header);
            startTime = Time.time;
            sampleTimer = flushTimer = 0f;
            Debug.Log($"[RealRunLogger] Logging to {CurrentPath}");
        }

        private void Close()
        {
            if (writer != null)
            {
                writer.Flush();
                writer.Dispose();
                writer = null;
            }
        }

        private void Update()
        {
            if (writer == null)
            {
                return;
            }

            sampleTimer += Time.deltaTime;
            if (sampleTimer >= sampleInterval)
            {
                sampleTimer %= sampleInterval;
                writer.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0:F3},{1},{2},{3},{4}",
                    Time.time - startTime, bridge.LastX, bridge.LastY, SimSession.InterfaceName,
                    ble != null ? ble.Status.ToString() : string.Empty));
            }

            flushTimer += Time.deltaTime;
            if (flushTimer >= 1f)
            {
                flushTimer = 0f;
                writer.Flush();
            }
        }
    }
}
