using UnityEngine;

namespace PeakWebcam
{
    // The only OnGUI in the plugin. Plugin keeps `enabled` = drawer.NeedsGui so IMGUI does not
    // run (or allocate) at all while nothing is on screen. GUI-only drawing, so the
    // layout pass is skipped too.
    public sealed class MenuHost : MonoBehaviour
    {
        public SettingsDrawer Drawer;
        void Awake() { useGUILayout = false; }
        void OnGUI() { Drawer?.OnGui(); }
    }
}
