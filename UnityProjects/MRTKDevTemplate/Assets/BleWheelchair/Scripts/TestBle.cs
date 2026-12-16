using System;
using UnityEngine;

/// <summary>
/// Puts the real chair under this scene's interface: whatever the bridges broadcast goes to <see cref="ChairLink"/>.
/// </summary>
/// <remarks>
/// The connection itself lives in <see cref="ChairLink"/> for the whole session, so changing scenes no longer
/// drops it and scans again. While this component is disabled or gone, the chair is held at neutral.
/// </remarks>
public class TestBle : MonoBehaviour, IWheelchairDriver
{
    /// <summary>How far the connection has got (see <see cref="ChairLink.Status"/>).</summary>
    public BleStatus Status => ChairLink.Instance != null ? ChairLink.Instance.Status : BleStatus.Starting;

    /// <summary>One line describing <see cref="Status"/>, ready to show to the user.</summary>
    public string StatusMessage => ChairLink.Instance != null ? ChairLink.Instance.StatusMessage : "Starting...";

    /// <summary>Raised on the main thread whenever <see cref="Status"/> changes.</summary>
    public event Action<BleStatus, string> StatusChanged
    {
        add
        {
            if (ChairLink.Instance != null)
            {
                ChairLink.Instance.StatusChanged += value;
            }
        }
        remove
        {
            if (ChairLink.Instance != null)
            {
                ChairLink.Instance.StatusChanged -= value;
            }
        }
    }

    public void SetXY(int x, int y)
    {
        if (ChairLink.Instance != null)
        {
            ChairLink.Instance.SetXY(x, y);
        }
    }

    private void OnEnable()
    {
        WheelchairDrivers.Register(this);
    }

    // Leaving the interface (or switching to the simulator) must never leave the chair driving.
    private void OnDisable()
    {
        WheelchairDrivers.Unregister(this);
        if (ChairLink.Instance != null)
        {
            ChairLink.Instance.SetNeutral();
        }
    }
}
