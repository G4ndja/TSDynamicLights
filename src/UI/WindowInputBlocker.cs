using System;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace TSDynamicLights
{
    /// <summary>
    /// Transparent top-most uGUI Canvas + GraphicRaycaster synced to the IMGUI window rectangle.
    /// Prevents clicks, drags, and scroll-wheel zooming from passing through the TSDynamicLights
    /// window into TaleSpire's HUD or 3D camera (via EventSystem / MouseManager.IsHoveringOverUI).
    /// Disabled completely when the window is closed (zero overhead).
    /// </summary>
    internal sealed class WindowInputBlocker : IDisposable
    {
        private const int BlockerSortingOrder = 32700;

        private GameObject _canvasGo;
        private RectTransform _panelRect;
        private Rect _lastRect;
        private bool _visible;
        private bool _disposed;

        private void EnsureCreated()
        {
            if (_disposed || _canvasGo != null) return;

            _canvasGo = new GameObject("TSDynamicLights_InputBlocker")
            {
                hideFlags = HideFlags.HideAndDontSave
            };
            Object.DontDestroyOnLoad(_canvasGo);

            var canvas = _canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.overrideSorting = true;
            canvas.sortingOrder = BlockerSortingOrder;

            _canvasGo.AddComponent<GraphicRaycaster>();

            var panelGo = new GameObject("BlockerRect")
            {
                hideFlags = HideFlags.HideAndDontSave
            };
            panelGo.transform.SetParent(_canvasGo.transform, false);

            _panelRect = panelGo.AddComponent<RectTransform>();
            _panelRect.anchorMin = new Vector2(0f, 1f);
            _panelRect.anchorMax = new Vector2(0f, 1f);
            _panelRect.pivot = new Vector2(0f, 1f);

            var cr = panelGo.AddComponent<CanvasRenderer>();
            cr.cullTransparentMesh = false;

            var img = panelGo.AddComponent<Image>();
            img.color = Color.clear;
            img.raycastTarget = true;

            _canvasGo.SetActive(false);
            _visible = false;
        }

        public void Sync(bool visible, Rect imguiRect)
        {
            if (_disposed) return;

            if (!visible)
            {
                if (_canvasGo != null && _visible)
                {
                    _canvasGo.SetActive(false);
                    _visible = false;
                }
                return;
            }

            EnsureCreated();
            if (_canvasGo == null || _panelRect == null) return;

            if (!_visible)
            {
                _canvasGo.SetActive(true);
                _visible = true;
            }

            if (_lastRect != imguiRect)
            {
                _lastRect = imguiRect;
                _panelRect.anchoredPosition = new Vector2(imguiRect.x, -imguiRect.y);
                _panelRect.sizeDelta = new Vector2(imguiRect.width, imguiRect.height);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_canvasGo != null)
            {
                Object.Destroy(_canvasGo);
                _canvasGo = null;
            }
            _panelRect = null;
            _visible = false;
        }
    }
}
