using System.IO;
using System.Xml;
using UnityEditor.Android;
using UnityEngine;

namespace MixedReality.Toolkit.Examples.Build
{
    /// <summary>
    /// Declares <c>ACCESS_FINE_LOCATION</c> in the built Android manifest.
    /// <para>
    /// <c>ChairLink</c> asks for it at runtime, but nothing declares it: the Bluetooth permissions come from
    /// <c>simpledroidbridge-release.aar</c>, which only declares the <c>BLUETOOTH*</c> ones. An undeclared
    /// permission is auto-denied with no dialog, and because <c>BLUETOOTH_SCAN</c> is declared without
    /// <c>neverForLocation</c>, Android 12+ then withholds every scan result — so the chair is never found.
    /// See <c>Assets/BleWheelchair/README.md</c>.
    /// </para>
    /// <para>
    /// A post-process step rather than an <c>IAndroidManifestRequirementProvider</c> (as
    /// <see cref="AndroidManifestPatcher"/> uses), because that one is gated to the OpenXR loader and this
    /// project builds with the PICO loader.
    /// </para>
    /// </summary>
    internal class BleManifestPatcher : IPostGenerateGradleAndroidProject
    {
        private const string Permission = "android.permission.ACCESS_FINE_LOCATION";
        private const string AndroidNamespace = "http://schemas.android.com/apk/res/android";

        /// <summary>Runs before the MRTK keyboard patcher, which uses the default order.</summary>
        public int callbackOrder => 0;

        /// <inheritdoc/>
        public void OnPostGenerateGradleAndroidProject(string path)
        {
            string manifestPath = Path.Combine(path, "src", "main", "AndroidManifest.xml");
            if (!File.Exists(manifestPath))
            {
                Debug.LogWarning($"[BleManifestPatcher] No manifest at {manifestPath}; BLE scanning may find nothing.");
                return;
            }

            XmlDocument doc = new XmlDocument();
            doc.Load(manifestPath);

            XmlElement manifest = doc.DocumentElement;
            if (manifest == null)
            {
                Debug.LogWarning("[BleManifestPatcher] Manifest has no root element; left unchanged.");
                return;
            }

            foreach (XmlNode node in manifest.SelectNodes("uses-permission"))
            {
                if (node is XmlElement existing && existing.GetAttribute("name", AndroidNamespace) == Permission)
                {
                    Debug.Log($"[BleManifestPatcher] {Permission} already declared.");
                    return;
                }
            }

            XmlElement added = doc.CreateElement("uses-permission");
            added.SetAttribute("name", AndroidNamespace, Permission);
            manifest.AppendChild(added);
            doc.Save(manifestPath);
            Debug.Log($"[BleManifestPatcher] Added {Permission} to {manifestPath}.");
        }
    }
}
