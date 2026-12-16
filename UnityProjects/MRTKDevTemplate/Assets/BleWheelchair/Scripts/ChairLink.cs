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

    /// <summary>Connected, but holding the chair still until the interface asks for a stop once.</summary>
    WaitingForStop,
    Connected,
    Lost,
    Failed,
    Paused,
}

/// <summary>
/// The one Bluetooth connection to the real chair, opened at app launch and kept for the whole session.
/// </summary>
/// <remarks>
/// <para>
/// Interfaces don't talk to this directly: each scene's <see cref="TestBle"/> passes its X/Y on. With no
/// interface open (the menu, a scene change) the chair is held at neutral (128/128).
/// </para>
/// <para>
/// Replaces a connection per scene, which had to scan for 5 s and set the chair up again after every scene
/// change, and which never checked that the setup or drive packets actually arrived: a lost setup packet left
/// the chair ignoring every command while the status still said "Connected".
/// </para>
/// <para>
/// Sending runs on its own thread so a slow write never stalls a frame. Because that thread would otherwise
/// keep repeating the last command while the main thread is stuck, it sends neutral whenever the main thread
/// has not ticked for <see cref="WatchdogMs"/>. After every (re)connect it also holds neutral until the
/// interface has asked for a stop once, so a lock still set from before a dropout can't start the chair moving
/// by surprise.
/// </para>
/// </remarks>
public class ChairLink : MonoBehaviour
{
    /// <summary>Advertised name of the chair's BLE controller; matched as a case-insensitive substring.</summary>
    public const string DeviceName = "R1D78FEFE";

    public const int Neutral = 128;

    private const string ServiceUuid = "69400001-b5a3-f393-e0a9-e50e24dcca99";
    private const string SendUuid = "69400002-b5a3-f393-e0a9-e50e24dcca99";
    //const string RecvUuid = "69400003-b5a3-f393-e0a9-e50e24dcca99";

    private static readonly byte[] PowerOnPacket = { 242, 1, 0, 1, 0, 100 };
    private static readonly byte[] TakeControlPacket = { 242, 8, 6, 1, 0, 4 };
    private static readonly byte[] ReleasePacket = { 242, 8, 7, 1, 0, 4 };

    private const int NeutralCommand = (Neutral << 8) | Neutral;

    /// <summary>Drive packets are sent every this many ms (20 Hz).</summary>
    private const int SendIntervalMs = 50;

    /// <summary>Consecutive failed drive writes (about 0.5 s) before the link counts as lost.</summary>
    private const int MaxFailedWrites = 10;

    private const int SetupTries = 10;
    private const int SetupRetryMs = 100;
    private const int RetryDelayMs = 1000;

    /// <summary>Main thread silent for this long: send neutral instead of the last command.</summary>
    private const long WatchdogMs = 500;

    /// <summary>How often the connected status line refreshes the bytes it shows.</summary>
    private const long ReportIntervalMs = 200;

    /// <summary>Seconds to wait for the permission dialogs, so a missing answer can never hang the app.</summary>
    private const float PermissionTimeout = 30f;

    /// <summary>How long pausing or quitting waits for the chair to be released.</summary>
    private const float StopWaitSeconds = 1.5f;

    private static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();

    /// <summary>The connection, created at launch. Null only before the first scene has loaded.</summary>
    public static ChairLink Instance { get; private set; }

    /// <summary>How far the connection has got.</summary>
    public BleStatus Status { get; private set; } = BleStatus.Starting;

    /// <summary>One line describing <see cref="Status"/>, ready to show to the user.</summary>
    public string StatusMessage { get; private set; } = "Starting...";

    /// <summary>Raised on the main thread whenever <see cref="Status"/> or <see cref="StatusMessage"/> changes.</summary>
    public event Action<BleStatus, string> StatusChanged;

    // Command from the interface, packed as (x << 8) | y so the sending thread never sees half an update.
    private int command = NeutralCommand;
    private long mainTick;

    // Set from the sending thread; applied on the main thread in Update so listeners stay on it.
    private readonly object statusLock = new object();
    private BleStatus pendingStatus = BleStatus.Starting;
    private string pendingMessage = "Starting...";
    private bool statusDirty;
    private BleStatus loggedStatus = BleStatus.Starting;

    private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
    private CancellationTokenSource workerCts;
    private Task worker;
    private bool ready;
    private bool paused;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStatics() => Instance = null;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void CreateAtLaunch()
    {
        if (Instance != null)
        {
            return;
        }
        var go = new GameObject(nameof(ChairLink));
        DontDestroyOnLoad(go);
        Instance = go.AddComponent<ChairLink>();
    }

    /// <summary>Sets the command to send: X turns, Y drives, 128 is neutral. Cheap; call it every frame.</summary>
    public void SetXY(int x, int y)
    {
        x = Mathf.Clamp(x, 0, 255);
        y = Mathf.Clamp(y, 0, 255);
        Volatile.Write(ref command, (x << 8) | y);
    }

    /// <summary>Holds the chair still.</summary>
    public void SetNeutral() => Volatile.Write(ref command, NeutralCommand);

    private void Awake()
    {
        if (Instance != null && Instance != this)
        {
            Destroy(gameObject);
            return;
        }
        Instance = this;
        Interlocked.Exchange(ref mainTick, Clock.ElapsedMilliseconds);
    }

    private async void Start()
    {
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
            bool granted = await WaitForPermissionsAsync(needed, PermissionTimeout, lifetime.Token);
            if (!granted)
            {
                // Carry on anyway: scanning may still work, and this way the message names what is missing.
                SetStatus(BleStatus.PermissionsDenied, $"Permission denied: {MissingPermissions(needed)}");
            }

            using (var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
            using (var activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity"))
            using (var classLoader = activity.Call<AndroidJavaObject>("getClassLoader"))
            {
                SimpleBleNative.SetRegistryClassLoader(classLoader.GetRawObject());
            }
#else
            await Task.Yield();
#endif
        }
        catch (OperationCanceledException)
        {
            return; // destroyed while asking
        }
        catch (Exception e)
        {
            SetStatus(BleStatus.Failed, "Bluetooth error, see the log");
            Debug.LogError($"[ChairLink] {e}");
            return;
        }

        ready = true;
        if (!paused)
        {
            StartWorker();
        }
    }

    private void Update()
    {
        Interlocked.Exchange(ref mainTick, Clock.ElapsedMilliseconds);

        BleStatus status;
        string message;
        lock (statusLock)
        {
            if (!statusDirty)
            {
                return;
            }
            statusDirty = false;
            status = pendingStatus;
            message = pendingMessage;
        }

        if (status == Status && message == StatusMessage)
        {
            return;
        }
        Status = status;
        StatusMessage = message;
        StatusChanged?.Invoke(status, message);
    }

    // Headset taken off: stop and let go of the chair now, while the app can still send; reconnect on return.
    private void OnApplicationPause(bool pause)
    {
        paused = pause;
        if (!ready)
        {
            return;
        }
        if (pause)
        {
            StopWorker();
            SetStatus(BleStatus.Paused, "Paused");
        }
        else
        {
            StartWorker();
        }
    }

    private void OnApplicationQuit() => StopWorker();

    private void OnDestroy()
    {
        lifetime.Cancel();
        StopWorker();
        if (Instance == this)
        {
            Instance = null;
        }
    }

    private void StartWorker()
    {
        if (workerCts != null && !workerCts.IsCancellationRequested)
        {
            return; // already running
        }

        // Chained after the previous worker, which may still be finishing a scan, so two never share the radio.
        var cts = new CancellationTokenSource();
        workerCts = cts;
        Task previous = worker ?? Task.CompletedTask;
        worker = previous.ContinueWith(_ => Run(cts.Token), CancellationToken.None,
            TaskContinuationOptions.LongRunning, TaskScheduler.Default);
    }

    /// <summary>Stops sending, releases the chair and waits (briefly) for it to be done.</summary>
    private void StopWorker()
    {
        SetNeutral();
        if (workerCts == null)
        {
            return;
        }
        workerCts.Cancel();
        try
        {
            worker?.Wait(TimeSpan.FromSeconds(StopWaitSeconds));
        }
        catch (Exception e)
        {
            Debug.LogWarning($"[ChairLink] Stopping: {e.Message}");
        }
    }

    /// <summary>Scan, connect, set up and drive; starts over whenever the link fails, until cancelled.</summary>
    private void Run(CancellationToken token)
    {
        int attempt = 0;
        while (!token.IsCancellationRequested)
        {
            attempt++;
            SimpleBleDevice device = null;
            bool linked = false;
            try
            {
                SetStatus(BleStatus.Scanning, attempt == 1
                    ? "Looking for the chair..."
                    : $"Looking for the chair... (try {attempt})");
                device = new SimpleBleDevice();
                if (!device.ScanAndConnectByName(DeviceName))
                {
                    SetStatus(BleStatus.Scanning, $"Chair not found, retrying... (try {attempt})");
                }
                else
                {
                    linked = true;
                    if (token.IsCancellationRequested)
                    {
                        break; // the finally block still releases it
                    }

                    SetStatus(BleStatus.Connecting, "Found the chair, starting up...");
                    if (WriteWithRetry(device, PowerOnPacket, token) && WriteWithRetry(device, TakeControlPacket, token))
                    {
                        attempt = 0;
                        Drive(device, token); // returns when cancelled or the link is lost
                    }
                    else if (!token.IsCancellationRequested)
                    {
                        SetStatus(BleStatus.Failed, "Chair did not accept the setup, retrying...");
                    }
                }
            }
            catch (Exception e)
            {
                // SimpleBleDevice throws when there is no adapter (Bluetooth off). Keep retrying either way.
                bool noAdapter = e.Message.Contains("No BLE adapters");
                SetStatus(noAdapter ? BleStatus.NoAdapter : BleStatus.Failed,
                    noAdapter ? "Bluetooth unavailable, retrying..." : "Bluetooth error, retrying...");
                Debug.LogWarning($"[ChairLink] {e.Message}");
            }
            finally
            {
                Release(device, linked);
            }

            token.WaitHandle.WaitOne(RetryDelayMs); // returns at once when cancelled
        }
    }

    /// <summary>Sends the interface's command at 20 Hz until cancelled or the chair stops answering.</summary>
    private void Drive(SimpleBleDevice device, CancellationToken token)
    {
        int failures = 0;
        bool armed = false;
        long nextReport = 0;

        while (!token.IsCancellationRequested)
        {
            long now = Clock.ElapsedMilliseconds;
            int wanted = now - Interlocked.Read(ref mainTick) <= WatchdogMs
                ? Volatile.Read(ref command)
                : NeutralCommand;

            // Only drive once the interface has asked for a stop since this connection began.
            armed |= wanted == NeutralCommand;
            int sent = armed ? wanted : NeutralCommand;
            byte x = (byte)(sent >> 8);
            byte y = (byte)sent;

            if (Write(device, new byte[] { 242, 8, 40, 2, 0, x, y }))
            {
                failures = 0;
                if (now >= nextReport)
                {
                    nextReport = now + ReportIntervalMs;
                    if (armed)
                    {
                        SetStatus(BleStatus.Connected, $"Connected - X {x}  Y {y}");
                    }
                    else
                    {
                        SetStatus(BleStatus.WaitingForStop, "Connected - stop once to start driving");
                    }
                }
            }
            else if (++failures >= MaxFailedWrites)
            {
                SetStatus(BleStatus.Lost, "Connection lost, reconnecting...");
                return;
            }

            token.WaitHandle.WaitOne(SendIntervalMs);
        }
    }

    /// <summary>Stops the chair, hands it back and frees the radio. Never throws.</summary>
    private static void Release(SimpleBleDevice device, bool linked)
    {
        if (device == null)
        {
            return;
        }

        if (linked)
        {
            try
            {
                Write(device, new byte[] { 242, 8, 40, 2, 0, Neutral, Neutral });
                Write(device, ReleasePacket);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[ChairLink] Releasing the chair failed: {e.Message}");
            }
        }

        try
        {
            device.Dispose();
        }
        catch (Exception e)
        {
            Debug.LogWarning($"[ChairLink] Disconnecting failed: {e.Message}");
        }
    }

    private static bool WriteWithRetry(SimpleBleDevice device, byte[] packet, CancellationToken token)
    {
        for (int i = 0; i < SetupTries && !token.IsCancellationRequested; i++)
        {
            if (Write(device, packet))
            {
                return true;
            }
            Debug.LogWarning($"[ChairLink] Setup packet {packet[0]},{packet[1]},{packet[2]} not accepted (try {i + 1}).");
            token.WaitHandle.WaitOne(SetupRetryMs);
        }
        return false;
    }

    private static bool Write(SimpleBleDevice device, byte[] packet) =>
        device.WriteCharacteristic(ServiceUuid, SendUuid, Crc16Modbus.AddCrcBytes(packet));

    private void SetStatus(BleStatus status, string message)
    {
        bool log;
        lock (statusLock)
        {
            pendingStatus = status;
            pendingMessage = message;
            statusDirty = true;
            log = status != loggedStatus;
            loggedStatus = status;
        }
        if (log)
        {
            Debug.Log($"[ChairLink] {status}: {message}");
        }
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
    private static async Task<bool> WaitForPermissionsAsync(string[] permissions, float timeoutSeconds, CancellationToken token)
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

        Task finished = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(timeoutSeconds), token));
        if (finished != tcs.Task)
        {
            Debug.LogWarning("[ChairLink] Timed out waiting for the permission dialogs.");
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
}
