using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
#if UNITY_ANDROID && !UNITY_EDITOR
using UnityEngine.Android;
#endif

/// <summary>How far the connection to the real chair has got. Shown by <c>BleStatusLabel</c>.</summary>
public enum BleStatus
{
    Starting,
    Permissions,
    PermissionsDenied,
    NoAdapter,
    Scanning,
    Connecting,
    Connected,
    Failed,
}

public class TestBle : MonoBehaviour, IWheelchairDriver
{
    const string charServ = "69400001-b5a3-f393-e0a9-e50e24dcca99";
    const string charSend = "69400002-b5a3-f393-e0a9-e50e24dcca99";
    //const string charRecv = "69400003-b5a3-f393-e0a9-e50e24dcca99";

    [Tooltip("Advertised name of the chair's BLE controller; matched as a case-insensitive substring.")]
    [SerializeField]
    private string deviceName = "R1D78FEFE";

    [Tooltip("Seconds to wait for the permission dialogs before giving up, so a missing answer can never hang the app.")]
    [SerializeField, Min(1f)]
    private float permissionTimeout = 30f;

    private SimpleBleDevice device = null;

    private CancellationTokenSource cts = new CancellationTokenSource();

    private byte x = 128;
    private byte y = 128;

    private int attempts;

    /// <summary>How far the connection has got.</summary>
    public BleStatus Status { get; private set; } = BleStatus.Starting;

    /// <summary>One line describing <see cref="Status"/>, ready to show to the user.</summary>
    public string StatusMessage { get; private set; } = "Starting...";

    /// <summary>Raised on the main thread whenever <see cref="Status"/> changes.</summary>
    public event Action<BleStatus, string> StatusChanged;

    // Set from the scan thread; applied on the main thread in Update so listeners stay on it.
    private BleStatus pendingStatus = BleStatus.Starting;
    private string pendingMessage = "Starting...";
    private bool statusDirty;

    private void SetStatus(BleStatus status, string message)
    {
        lock (this)
        {
            pendingStatus = status;
            pendingMessage = message;
            statusDirty = true;
        }
        Debug.Log($"[TestBle] {status}: {message}");
    }

    private void Update()
    {
        BleStatus status;
        string message;
        lock (this)
        {
            if (!statusDirty)
            {
                return;
            }
            statusDirty = false;
            status = pendingStatus;
            message = pendingMessage;
        }

        Status = status;
        StatusMessage = message;
        StatusChanged?.Invoke(status, message);
    }

#if UNITY_ANDROID && !UNITY_EDITOR
    /// <summary>
    /// Asks for the permissions that are not granted yet. Returns false if any is denied.
    /// </summary>
    /// <remarks>
    /// Counts answers only for what it actually requested, and gives up after <paramref name="timeoutSeconds"/>:
    /// Android does not call back for permissions that were already granted, so waiting for one answer per
    /// permission would never finish on the second launch.
    /// </remarks>
    public static async Task<bool> WaitForPermissionsAsync(string[] permissions, float timeoutSeconds, CancellationToken token)
    {
        List<string> missing = new List<string>();
        foreach (string permission in permissions)
        {
            if (!Permission.HasUserAuthorizedPermission(permission))
            {
                missing.Add(permission);
            }
        }

        if (missing.Count == 0)
        {
            return true;
        }

        var tcs = new TaskCompletionSource<bool>();
        int remaining = missing.Count;
        bool allGranted = true;

        var callbacks = new PermissionCallbacks();

        void HandleResponse(string perm, bool granted)
        {
            if (!granted)
            {
                allGranted = false;
            }
            if (Interlocked.Decrement(ref remaining) == 0)
            {
                tcs.TrySetResult(allGranted);
            }
        }

        callbacks.PermissionGranted += perm => HandleResponse(perm, true);
        callbacks.PermissionDenied += perm => HandleResponse(perm, false);
        callbacks.PermissionDeniedAndDontAskAgain += perm => HandleResponse(perm, false);

        token.Register(() => tcs.TrySetCanceled());
        Permission.RequestUserPermissions(missing.ToArray(), callbacks);

        // A dialog that is never answered must not strand the connection for the whole session.
        Task finished = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(timeoutSeconds), token));
        if (finished != tcs.Task)
        {
            Debug.LogWarning("[TestBle] Timed out waiting for the permission dialogs.");
            return false;
        }

        return await tcs.Task;
    }

    private static string MissingPermissions(string[] permissions)
    {
        List<string> missing = new List<string>();
        foreach (string permission in permissions)
        {
            if (!Permission.HasUserAuthorizedPermission(permission))
            {
                missing.Add(permission.Replace("android.permission.", string.Empty));
            }
        }
        return string.Join(", ", missing);
    }
#endif

    // Start is called before the first frame update
    async void Start()
    {
        CancellationToken token = cts.Token;
        try
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            string[] needed =
            {
                Permission.FineLocation,
                "android.permission.BLUETOOTH_SCAN",
                "android.permission.BLUETOOTH_CONNECT",
            };

            SetStatus(BleStatus.Permissions, "Waiting for Bluetooth permission...");
            bool granted = await WaitForPermissionsAsync(needed, permissionTimeout, token);
            if (!granted)
            {
                // Carry on anyway: scanning may still work, and this way the message names what is missing.
                SetStatus(BleStatus.PermissionsDenied, $"Permission denied: {MissingPermissions(needed)}");
            }

            using (var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
            using (var activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity"))
            {
                using (var classLoader = activity.Call<AndroidJavaObject>("getClassLoader"))
                {
                    SimpleBleNative.SetRegistryClassLoader(classLoader.GetRawObject());
                }
            }
#endif

            device = new SimpleBleDevice();
            bool connected = false;
            await Task.Run(() =>
            {
                while (token.IsCancellationRequested == false)
                {
                    attempts++;
                    try
                    {
                        SetStatus(BleStatus.Scanning, attempts == 1
                            ? "Looking for the chair..."
                            : $"Looking for the chair... (try {attempts})");
                        if (device.ScanAndConnectByName(deviceName) == true)
                        {
                            connected = true;
                            break;
                        }
                        SetStatus(BleStatus.Scanning, $"Chair not found, retrying... (try {attempts})");
                    }
                    catch (Exception e)
                    {
                        // SimpleBleDevice throws when there is no adapter (Bluetooth off). Keep retrying:
                        // letting this escape used to kill the loop for the rest of the session.
                        SetStatus(BleStatus.NoAdapter, "Bluetooth unavailable, retrying...");
                        Debug.LogWarning($"[TestBle] Scan failed: {e.Message}");
                    }
                    Thread.Sleep(1000);
                }
            }, token);

            if (token.IsCancellationRequested == false && connected)
            {
                SetStatus(BleStatus.Connecting, "Connected, starting up...");
                // let's do this after sync so we are sure isConnected reflects the real state
                device.WriteCharacteristic(charServ, charSend, Crc16Modbus.AddCrcBytes(new byte[] { 242, 1, 0, 1, 0, 100 })); //TODO ensure send until success
                device.WriteCharacteristic(charServ, charSend, Crc16Modbus.AddCrcBytes(new byte[] { 242, 8, 6, 1, 0, 4 }));
                SetStatus(BleStatus.Connected, $"Connected to {deviceName}");

                while (token.IsCancellationRequested == false)
                {
                    await Task.Run(() => WriteXY(x, y), token);
                    await Task.Delay(50, token);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Leaving the scene; fall through to the shutdown below.
        }
        catch (Exception e)
        {
            SetStatus(BleStatus.Failed, "Bluetooth error, see the log");
            Debug.LogError($"[TestBle] {e}");
        }

        Shutdown();
    }

    /// <summary>
    /// Stops the chair and releases the radio. Runs on its own, uncancelled, because the cancelled token
    /// used to make the awaits above throw straight past this and leave the chair driving.
    /// </summary>
    private void Shutdown()
    {
        if (device == null)
        {
            return;
        }

        try
        {
            device.WriteCharacteristic(charServ, charSend, Crc16Modbus.AddCrcBytes(new byte[] { 242, 8, 7, 1, 0, 4 }));
            device.Dispose();
        }
        catch (Exception e)
        {
            Debug.LogWarning($"[TestBle] Shutdown failed: {e.Message}");
        }
        device = null;
    }

    private void WriteXY(byte x, byte y)
    {
        device.WriteCharacteristic(charServ, charSend, Crc16Modbus.AddCrcBytes(new byte[] { 242, 8, 40, 2, 0, x, y }));
    }

    public void SetXY(int x, int y)
    {
        this.x = (byte)x;
        this.y = (byte)y;
    }

    private void OnEnable()
    {
        WheelchairDrivers.Register(this);
    }

    private void OnDisable()
    {
        WheelchairDrivers.Unregister(this);
    }

    private void OnDestroy()
    {
        cts?.Cancel();
    }
}
