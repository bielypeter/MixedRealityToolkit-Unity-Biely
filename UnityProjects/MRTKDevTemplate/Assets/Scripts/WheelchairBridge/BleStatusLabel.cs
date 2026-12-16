// Disable "missing XML comment" warning for samples. While nice to have, this XML documentation is not required for samples.
#pragma warning disable CS1591

using TMPro;
using UnityEngine;

namespace MixedReality.Toolkit.Examples.Demos
{
    /// <summary>
    /// Shows how the connection to the real chair is going, and the bytes being sent, on the panel itself
    /// (interfaces and the main menu). Added at runtime by <c>SimulationLoader</c> so no scene has to carry a label.
    /// </summary>
    /// <remarks>
    /// Builds its text at runtime the same way <see cref="GazeReturnToMenu"/> does, so it inherits the panel's
    /// canvas and its 0.001 scale and needs no font wired up in the Inspector.
    /// </remarks>
    public class BleStatusLabel : MonoBehaviour
    {
        private static readonly Color OkColor = new Color(0.55f, 0.85f, 0.6f, 1f);
        private static readonly Color BusyColor = new Color(0.95f, 0.85f, 0.5f, 1f);
        private static readonly Color BadColor = new Color(0.95f, 0.55f, 0.55f, 1f);

        private ChairLink link;
        private TMP_Text text;

        /// <summary>Builds the label under <paramref name="panel"/> and follows <see cref="ChairLink"/>.</summary>
        public void Attach(RectTransform panel)
        {
            link = ChairLink.Instance;
            if (panel == null || link == null)
            {
                return;
            }

            var go = new GameObject("BleStatus", typeof(RectTransform), typeof(TextMeshProUGUI));
            RectTransform rect = (RectTransform)go.transform;
            rect.SetParent(panel, false);

            // Just under the panel, full width, so it never covers a control.
            rect.anchorMin = new Vector2(0f, 0f);
            rect.anchorMax = new Vector2(1f, 0f);
            rect.pivot = new Vector2(0.5f, 1f);
            rect.offsetMin = new Vector2(0f, -34f);
            rect.offsetMax = new Vector2(0f, 0f);

            text = go.GetComponent<TextMeshProUGUI>();
            text.fontSize = 16f;
            text.alignment = TextAlignmentOptions.Center;
            text.raycastTarget = false;

            Apply(link.Status, link.StatusMessage);
            link.StatusChanged += Apply;
        }

        private void OnDestroy()
        {
            if (link != null)
            {
                link.StatusChanged -= Apply;
            }
        }

        private void Apply(BleStatus status, string message)
        {
            if (text == null)
            {
                return;
            }

            text.text = message;
            switch (status)
            {
                case BleStatus.Connected:
                    text.color = OkColor;
                    break;
                case BleStatus.PermissionsDenied:
                case BleStatus.NoAdapter:
                case BleStatus.Lost:
                case BleStatus.Failed:
                    text.color = BadColor;
                    break;
                default:
                    text.color = BusyColor;
                    break;
            }
        }
    }
}
#pragma warning restore CS1591
