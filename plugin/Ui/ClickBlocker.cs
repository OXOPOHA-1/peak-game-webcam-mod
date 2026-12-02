using System;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace PeakWebcam
{
    // IMGUI does not consume UGUI pointer events, so clicks on the drawer could also press
    // PEAK's menu buttons underneath. A transparent raycast target on a top-most overlay
    // canvas, sized to the drawer every frame, swallows them. Main thread only.
    public sealed class ClickBlocker : IDisposable
    {
        GameObject root;
        RectTransform area;
        Rect last;
        int lastScreenHeight;
        bool shown, failed;

        // rect: screen pixels, top-left origin (IMGUI convention).
        public void Show(Rect rect)
        {
            if (failed) return;
            try
            {
                if (root == null) Create();
                if (!shown) { root.SetActive(true); shown = true; }
                if (rect == last && Screen.height == lastScreenHeight) return;
                last = rect; lastScreenHeight = Screen.height;
                area.anchoredPosition = new Vector2(rect.x, Screen.height - rect.yMax);
                area.sizeDelta = new Vector2(rect.width, rect.height);
            }
            catch (Exception) { failed = true; }
        }

        public void Hide()
        {
            if (!shown || root == null) return;
            shown = false;
            try { root.SetActive(false); } catch (Exception) { failed = true; }
        }

        void Create()
        {
            root = new GameObject("PEAK Webcam click blocker") { hideFlags = HideFlags.HideAndDontSave };
            Object.DontDestroyOnLoad(root);
            var canvas = root.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 32767;
            root.AddComponent<GraphicRaycaster>();
            var child = new GameObject("area", typeof(RectTransform)) { hideFlags = HideFlags.HideAndDontSave };
            child.transform.SetParent(root.transform, false);
            var image = child.AddComponent<Image>();
            image.color = new Color(0, 0, 0, 0);
            image.raycastTarget = true;
            area = child.GetComponent<RectTransform>();
            area.anchorMin = area.anchorMax = Vector2.zero;
            area.pivot = Vector2.zero;
            last = default;
            root.SetActive(false);
            shown = false;
        }

        public void Dispose()
        {
            if (root != null) Object.Destroy(root);
            root = null; area = null; shown = false;
        }
    }
}
