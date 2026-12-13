using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using BepInEx.Configuration;
using BepInEx.Logging;
using TaleSpire.Ui;
using TSDynamicLights.Rendering;
using UnityEngine;
using Object = UnityEngine.Object;

namespace TSDynamicLights
{
    internal sealed class LightEditor : IDisposable
    {
        private enum ActionMode { None, Point, Spot, Move, Aim }
        private const string NameField = "TSDynamicLights.Name";
        private const string ColorField = "TSDynamicLights.Hex";
        private const int MaxCachedSliders = 12;

        private static readonly string VersionLabel = "v" + Plugin.Version;
        private static readonly GUIContent SliderMeasureContent = new GUIContent("mmmm");
        private static readonly MethodInfo SwitchTool = typeof(BoardToolManager).GetMethod("SwitchToTool",
            BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(BoardTool), typeof(BoardToolManager.Type) }, null);

        // Quick tabletop lighting color presets (1-click swatches in the Color sub-card).
        private static readonly Color[] ColorPresets =
        {
            new Color(1.00f, 0.79f, 0.55f), // Warm Lantern (default)
            new Color(1.00f, 0.56f, 0.24f), // Torch Flame
            new Color(1.00f, 0.96f, 0.90f), // Daylight
            new Color(0.56f, 0.75f, 1.00f), // Moonlight
            new Color(0.66f, 0.48f, 1.00f), // Arcane Purple
            new Color(0.36f, 0.90f, 0.64f), // Emerald Glow
        };

        // Pre-allocated GUILayoutOption arrays (zero per-frame OnGUI array allocations).
        private static readonly GUILayoutOption[] OptEmpty = Array.Empty<GUILayoutOption>();
        private static readonly GUILayoutOption[] OptH20 = { GUILayout.Height(20f) };
        private static readonly GUILayoutOption[] OptH22 = { GUILayout.Height(22f) };
        private static readonly GUILayoutOption[] OptH24 = { GUILayout.Height(24f) };
        private static readonly GUILayoutOption[] OptH26 = { GUILayout.Height(26f) };
        private static readonly GUILayoutOption[] OptDivider = { GUILayout.Height(1f), GUILayout.ExpandWidth(true) };
        private static readonly GUILayoutOption[] OptLangBtn = { GUILayout.Width(36f), GUILayout.Height(22f) };
        private static readonly GUILayoutOption[] OptCloseBtn = { GUILayout.Width(26f), GUILayout.Height(22f) };
        private static readonly GUILayoutOption[] OptCollapseBtn = { GUILayout.Width(24f), GUILayout.Height(20f) };
        private static readonly GUILayoutOption[] OptPowerBtn = { GUILayout.Width(64f), GUILayout.Height(24f) };
        private static readonly GUILayoutOption[] OptApplyHexBtn = { GUILayout.Width(90f), GUILayout.Height(24f) };
        private static readonly GUILayoutOption[] OptSettingLabel = { GUILayout.Width(118f), GUILayout.Height(24f) };
        private static readonly GUILayoutOption[] OptSliderLabel = { GUILayout.Width(114f), GUILayout.Height(20f) };
        private static readonly GUILayoutOption[] OptSliderValue = { GUILayout.Width(44f), GUILayout.Height(20f) };
        private static readonly GUILayoutOption[] OptEqualBtn24 = { GUILayout.Height(24f), GUILayout.MinWidth(60f) };
        private static readonly GUILayoutOption[] OptEqualBtn26 = { GUILayout.Height(26f), GUILayout.MinWidth(100f) };
        private static readonly GUILayoutOption[] OptHzBtn = { GUILayout.Height(24f), GUILayout.MinWidth(52f) };
        private static readonly GUILayoutOption[] OptResBtn = { GUILayout.Height(24f), GUILayout.MinWidth(42f) };
        private static readonly GUILayoutOption[] OptPresetChip = { GUILayout.Width(18f), GUILayout.Height(18f) };
        private static readonly GUILayoutOption[] OptSwatch16 = { GUILayout.Width(16f), GUILayout.Height(24f) };
        private static readonly GUILayoutOption[] OptSwatch22 = { GUILayout.Width(22f), GUILayout.Height(24f) };

        private struct CachedValueString
        {
            public float Value;
            public string Format;
            public string Text;
            public bool Valid;
        }

        private readonly BoardLightStore _store;
        private readonly ConfigEntry<LightingBackend> _lightingBackend;
        private readonly ConfigEntry<int> _shadowRefreshRate;
        private readonly ConfigEntry<int> _shadowResolution;
        private readonly ConfigEntry<string> _uiLanguage;
        private readonly ConfigEntry<float> _windowX;
        private readonly ConfigEntry<float> _windowY;
        private readonly ManualLogSource _log;
        private readonly LightTransformGizmo _gizmo = new LightTransformGizmo();
        private readonly WindowInputBlocker _inputBlocker = new WindowInputBlocker();
        private readonly CachedValueString[] _sliderCache = new CachedValueString[MaxCachedSliders];
        private readonly GUI.WindowFunction _drawWindow;
        private readonly List<(string Name, string Suffix, string Text)> _listLabels =
            new List<(string, string, string)>();
        private readonly GUILayoutOption[][] _listHeights = new GUILayoutOption[5][];
        private bool _nativeActive;
        private readonly int _windowId = "TSDynamicLights.Editor".GetHashCode();

        private Rect _window = new Rect(24f, 90f, 396f, 540f);
        private bool _positionInitialized;
        private bool _positionDirty;
        private Vector2 _mainScroll, _listScroll;
        private bool _open, _ready, _confirmRemove, _gizmoConsumedClick;
        private bool _canEdit;
        private bool _editingText;
        private bool _clearFocusRequested;
        private bool _graphicsExpanded = true;
        private int _escapedFrame = -1;
        private int? _receivedLights;
        private ActionMode _mode;
        private LightEntry _selected;
        private string _hex = string.Empty;
        private string _notice;
        private Camera _camera;
        private LightRenderer _renderer;
        private NativeLightRenderer _nativeRenderer;
        private ShadowCache _shadows;
        private GameObject _toolObject;
        private LightPlacementTool _tool;
        private BoardTool _previousTool;

        // UI textures & styles (created once, destroyed in Dispose — matches TSCustomLut palette).
        private bool _stylesReady;
        private Font _font;
        private Texture2D _texWindow, _texCard, _texSubCard;
        private Texture2D _texBtn, _texBtnHover, _texAccent, _texAccentHover;
        private Texture2D _texDanger, _texDangerHover, _texAdvActive;
        private Texture2D _texField, _texFieldFocus, _texDivider;
        private Texture2D _texSliderTrack, _texSliderFill, _texSliderThumb, _texSliderThumbActive;
        private Texture2D _texSwatchBorder;

        private GUIStyle _winStyle, _cardStyle, _subCardStyle;
        private GUIStyle _headerStyle, _versionStyle, _sectionTitleStyle;
        private GUIStyle _labelStyle, _valueStyle, _mutedStyle, _hintStyle;
        private GUIStyle _statusCountStyle, _statusMutedStyle, _gizmoLabelStyle;
        private GUIStyle _btnStyle, _btnSelectedStyle, _btnDangerStyle;
        private GUIStyle _btnListStyle, _btnListSelectedStyle;
        private GUIStyle _smallBtnStyle, _advBtnStyle, _advBtnOpenStyle;
        private GUIStyle _fieldStyle, _dividerStyle;
        private GUIStyle _sliderStyle, _sliderThumbStyle;

        // Cached status strings to avoid per-OnGUI-event allocations.
        private int _cachedShadowed = -1, _cachedVisible = -1, _cachedReceived = -2, _cachedLightCount = -1;
        private bool _cachedGraphicsRu, _cachedLightsRu, _cachedReceivedRu;
        private string _cachedStatusCompact = string.Empty;
        private string _cachedLightsTitle = string.Empty;
        private string _cachedReceivedText = string.Empty;

        public LightEditor(BoardLightStore store, ConfigEntry<LightingBackend> lightingBackend,
            ConfigEntry<int> shadowRefreshRate, ConfigEntry<int> shadowResolution,
            ConfigEntry<string> uiLanguage, ConfigEntry<float> windowX, ConfigEntry<float> windowY,
            ManualLogSource log)
        {
            _store = store;
            _drawWindow = DrawWindow;
            for (int i = 0; i < _listHeights.Length; i++)
                _listHeights[i] = new[] { GUILayout.Height(Mathf.Min(116f, (i + 1) * 26f + 4f)) };
            _lightingBackend = lightingBackend;
            _shadowRefreshRate = shadowRefreshRate;
            _shadowResolution = shadowResolution;
            _uiLanguage = uiLanguage;
            _windowX = windowX;
            _windowY = windowY;
            _log = log;
        }

        private bool IsRu => string.Equals(_uiLanguage?.Value, "RU", StringComparison.OrdinalIgnoreCase);
        private string T(string en, string ru) => IsRu ? ru : en;

        public bool IsOpen => _open;

        public bool MouseOverWindow
        {
            get
            {
                if (!_open) return false;
                if (GUIUtility.hotControl != 0) return true;
                Vector3 cursor = Input.mousePosition;
                return _window.Contains(new Vector2(cursor.x, Screen.height - cursor.y));
            }
        }

        public bool DraggingGizmo => _gizmo.Dragging;
        public bool EditingText => _open && _canEdit && _selected != null && _editingText;
        public bool SuppressEscape => _open || _escapedFrame == Time.frameCount;
        public bool CanRightClickCancel => _open && !MouseOverWindow && (DraggingGizmo || _mode != ActionMode.None);

        public void SyncBlocker()
        {
            if (_open)
            {
                EnsureWindowPosition();
                if (_positionDirty && !Input.GetMouseButton(0))
                    PersistWindowPosition();
            }
            _inputBlocker.Sync(_open, _window);
        }

        public void SetEditingAccess(bool canEdit, int? receivedLights)
        {
            _receivedLights = receivedLights;
            if (_canEdit == canEdit) return;
            _canEdit = canEdit;
            if (canEdit)
            {
                if (_open && _ready) ClaimTool();
                return;
            }
            FinishGizmo(cancel: true);
            bool wasOpen = _open;
            ReleaseTool();
            _open = wasOpen;
            Select(null);
            _mode = ActionMode.None;
            _editingText = false;
        }

        public void Toggle(bool boardAvailable)
        {
            if (_open) { Close(); return; }
            _open = true;
            EnsureWindowPosition();
            _inputBlocker.Sync(true, _window);
            if (boardAvailable) ClaimTool();
        }

        public void SetBoardAvailable(bool ready)
        {
            if (!ready && _ready) FinishGizmo();
            if (!_ready && ready && _open) ClaimTool();
            _ready = ready;
            if (_open && Input.GetKeyDown(KeyCode.Escape) && !InputFieldManager.IsInputFieldActive())
            {
                Back();
            }
        }

        public void OnBoardChanged()
        {
            FinishGizmo();
            ReleaseTool();
            _listLabels.Clear();
            _listScroll = Vector2.zero;
            Select(null);
            _mode = ActionMode.None;
            _notice = null;
            _editingText = false;
        }

        public void Close()
        {
            bool wasOpen = _open;
            FinishGizmo();
            _open = false;
            _mode = ActionMode.None;
            _editingText = false;
            _clearFocusRequested = false;
            _confirmRemove = false;
            if (wasOpen && GUIUtility.hotControl != 0)
                GUIUtility.hotControl = 0;
            if (_positionDirty)
                PersistWindowPosition();
            _inputBlocker.Sync(false, _window);
            ReleaseTool();
        }

        internal void Back()
        {
            // TaleSpire can dispatch Back before the same Esc reaches LateUpdate.
            if (_escapedFrame == Time.frameCount) return;
            _escapedFrame = Time.frameCount;
            if (_editingText)
            {
                _editingText = false;
                _clearFocusRequested = true;
            }
            else if (DraggingGizmo) FinishGizmo(cancel: true);
            else if (_mode != ActionMode.None) _mode = ActionMode.None;
            else Close();
        }

        internal void OnToolEnded()
        {
            FinishGizmo();
            _previousTool = null;
            _confirmRemove = false;
            _mode = ActionMode.None;
            _open = false;
            _editingText = false;
            if (GUIUtility.hotControl != 0)
                GUIUtility.hotControl = 0;
            if (_positionDirty)
                PersistWindowPosition();
            _inputBlocker.Sync(false, _window);
        }

        internal void OnFocusLost() => FinishGizmo();

        private float ComputeDesiredHeight()
        {
            // Header + divider + outer padding.
            float h = 58f;

            // Card 1: Local Graphics (header + 3 rows in Custom, or 2 rows in Native; 38px when collapsed).
            if (_graphicsExpanded)
                h += _lightingBackend.Value == LightingBackend.Custom ? 118f : 86f;
            else
                h += 38f;

            if (!_ready)
                h += 48f;
            else if (!_canEdit)
                h += 54f;
            else
            {
                // Card 2: Board Lights (+ buttons + scrollable list).
                int count = _store.Lights.Count;
                float listHeight = count == 0 ? 28f : Mathf.Min(122f, count * 26f + 12f);
                h += 72f + listHeight;
                if (_mode != ActionMode.None || _notice != null || _store.Error != null)
                    h += 34f;

                // Card 3: Selected Light Inspector.
                if (_selected != null)
                {
                    h += 228f; // Name/Power, Actions, Gizmo, Height/Radius/Intensity, Delete
                    if (_selected.Kind == LightKind.Point)
                        h += 30f; // Torch toggle button
                    else
                        h += 62f; // Cone angle + Yaw + Pitch

                    h += 130f; // Color sub-card + Presets + RGB + HEX
                    h += 44f;  // Shadows toggle
                    if (_selected.Shadows != ShadowMode.Off)
                    {
                        h += 28f; // Sharp/PCSS or Hard/Soft buttons
                        if (_lightingBackend.Value == LightingBackend.Custom && _selected.Shadows == ShadowMode.Pcss)
                            h += 24f; // Softness slider
                    }
                }
            }

            float maxHeight = Mathf.Max(320f, Screen.height - 60f);
            return Mathf.Clamp(h, 190f, maxHeight);
        }

        private void EnsureWindowPosition()
        {
            _window.height = ComputeDesiredHeight();
            if (!_positionInitialized)
            {
                _positionInitialized = true;
                float savedX = _windowX != null ? _windowX.Value : -1f;
                float savedY = _windowY != null ? _windowY.Value : -1f;
                if (savedX >= 0f && savedY >= 0f)
                {
                    _window.x = savedX;
                    _window.y = savedY;
                }
                else
                {
                    _window.x = 24f;
                    _window.y = Mathf.Max(20f, Mathf.Round((Screen.height - _window.height) * 0.5f));
                }
            }
            _window.x = Mathf.Clamp(_window.x, 0f, Mathf.Max(0f, Screen.width - _window.width));
            _window.y = Mathf.Clamp(_window.y, 0f, Mathf.Max(0f, Screen.height - _window.height));
        }

        private void PersistWindowPosition()
        {
            _positionDirty = false;
            if (_windowX != null && Mathf.Abs(_windowX.Value - _window.x) > 0.5f)
                _windowX.Value = Mathf.Round(_window.x);
            if (_windowY != null && Mathf.Abs(_windowY.Value - _window.y) > 0.5f)
                _windowY.Value = Mathf.Round(_window.y);
        }

        private bool ClaimTool()
        {
            if (!_canEdit) return false;
            if (_tool != null && _tool.IsActiveTool) return true;
            if (!BoardToolManager.HasInstance || SwitchTool == null) return false;
            try
            {
                var manager = BoardToolManager.Instance;
                BoardTool current = BoardToolManager.CurrentTool;
                if (current == null || !current.CanSwitchAwayFromThisTool() || BoardToolManager.IsUIExpanded)
                    return false;
                if (_tool == null)
                {
                    _toolObject = new GameObject("Dynamic Lights placement tool") { hideFlags = HideFlags.HideAndDontSave };
                    _toolObject.transform.SetParent(manager.transform, false);
                    _tool = _toolObject.AddComponent<LightPlacementTool>();
                    _tool.Editor = this;
                }
                _previousTool = current;
                manager.SwitchToTool<LightPlacementTool>();
                return _tool.IsActiveTool;
            }
            catch (Exception ex)
            {
                _log.LogWarning($"Could not open the lighting placement tool: {ex.Message}");
                return false;
            }
        }

        private void ReleaseTool()
        {
            if (_tool != null && BoardToolManager.HasInstance && _tool.IsActiveTool)
            {
                var manager = BoardToolManager.Instance;
                try
                {
                    if (_previousTool != null)
                        SwitchTool.Invoke(manager, new object[] { _previousTool, BoardToolManager.Type.Normal });
                    else
                        manager.SwitchToTool<DefaultBoardTool>();
                }
                catch (Exception ex)
                {
                    _log.LogWarning($"Could not restore the previous board tool: {ex.Message}");
                }
            }
            _previousTool = null;
        }

        private void Begin(ActionMode mode)
        {
            if (!_ready || !_store.CanEdit) return;
            if (!ClaimTool())
            {
                _notice = T("Close the game menu and try again.", "Закрой игровое меню и повтори действие.");
                return;
            }
            _notice = null;
            _mode = _mode == mode ? ActionMode.None : mode;
        }

        public void BoardClick(CameraController.CameraClickEvent click)
        {
            if (!_open || !_ready || !_canEdit || !CameraController.HasInstance) return;
            Vector2 mouse = new Vector2(click.position.x, Screen.height - click.position.y);
            var interaction = click.interactionType;
            if (DraggingGizmo)
            {
                if (interaction == CameraController.ClickEventInteraction.WHILE_DOWN ||
                    interaction == CameraController.ClickEventInteraction.UP)
                    _gizmo.Drag(_camera, mouse);
                if (interaction == CameraController.ClickEventInteraction.UP) FinishGizmo();
                return;
            }
            if (interaction == CameraController.ClickEventInteraction.DOWN)
            {
                _gizmoConsumedClick = _mode == ActionMode.None && !MouseOverWindow && !click.isHoveringOverUI &&
                    _gizmo.Begin(_camera, _selected, mouse);
                return;
            }
            if (!click.isClick || _gizmoConsumedClick || MouseOverWindow || click.isHoveringOverUI) return;

            if (_mode == ActionMode.None)
            {
                LightEntry light = LightGizmos.Pick(_camera, _store.Lights, mouse);
                if (light != null) Select(light);
                return;
            }
            Vector3 point = click.buildPlanePoint;
            try
            {
                if (CameraController.Raycast.GetRayPointOnPlaceables(out var hit, false))
                    point = hit.GetTargetPosition();
            }
            catch (Exception)
            {
                _notice = T("Surface unavailable right now. Pick another point.", "Поверхность сейчас недоступна. Выбери другую точку.");
                return;
            }

            switch (_mode)
            {
                case ActionMode.Point:
                case ActionMode.Spot:
                    var light = _store.Add(_mode == ActionMode.Spot ? LightKind.Spot : LightKind.Point, point);
                    if (light == null) return;
                    if (!IsRu)
                        light.Name = light.Kind == LightKind.Spot ? "Spotlight" : "Point Light";
                    Select(light);
                    _mode = light.Kind == LightKind.Spot ? ActionMode.Aim : ActionMode.None;
                    return;
                case ActionMode.Move:
                    if (_selected == null) break;
                    _selected.Anchor = point;
                    _store.Changed();
                    break;
                case ActionMode.Aim:
                    if (_selected == null) break;
                    Vector3 delta = point - _selected.Position;
                    if (delta.sqrMagnitude <= 0.0001f) return;
                    _selected.Aim(delta.normalized);
                    _store.Changed();
                    break;
            }
            _mode = ActionMode.None;
        }

        private void FinishGizmo(bool cancel = false)
        {
            if (_gizmo.End(cancel)) _store.Changed();
        }

        public void RendererStatus(Camera camera, LightRenderer renderer, ShadowCache shadows, NativeLightRenderer nativeRenderer, bool nativeActive)
        {
            _camera = camera;
            _renderer = renderer;
            _shadows = shadows;
            _nativeRenderer = nativeRenderer;
            _nativeActive = nativeActive;
        }

        public void Draw()
        {
            if (!_open) return;

            EnsureStyles();
            EnsureWindowPosition();

            if (_ready && _canEdit && Event.current.type == EventType.Repaint)
            {
                LightGizmos.Draw(_camera, _store.Lights, _selected, _labelStyle);
                if (_mode == ActionMode.None) _gizmo.Draw(_camera, _selected, _gizmoLabelStyle);
            }

            float prevX = _window.x;
            float prevY = _window.y;

            _window = GUI.Window(_windowId, _window, _drawWindow, string.Empty, _winStyle);
            EnsureWindowPosition();

            if (Mathf.Abs(_window.x - prevX) > 0.1f || Mathf.Abs(_window.y - prevY) > 0.1f)
                _positionDirty = true;

            _inputBlocker.Sync(_open, _window);

            if (_mode != ActionMode.None && !MouseOverWindow)
            {
                Vector3 cursor = Input.mousePosition;
                var target = new Rect(cursor.x + 15f, Screen.height - cursor.y + 10f, 180f, 24f);
                GUI.Label(target, _mode == ActionMode.Aim
                    ? T("⊕  Aim target", "⊕  Цель луча")
                    : T("⊕  Place point", "⊕  Точка установки"), _hintStyle);
            }
        }

        private void DrawWindow(int id)
        {
            if (_clearFocusRequested)
            {
                GUI.FocusControl(null);
                _clearFocusRequested = false;
            }

            // Pinned header bar (matches TSCustomLut header layout & proportions).
            GUILayout.BeginHorizontal(OptEmpty);
            GUILayout.Label("TSDynamicLights", _headerStyle, OptH22);
            GUILayout.Space(5f);
            GUILayout.Label(VersionLabel, _versionStyle, OptH22);
            GUILayout.FlexibleSpace();
            if (GUILayout.Button(IsRu ? "RU" : "EN", _smallBtnStyle, OptLangBtn) && _uiLanguage != null)
            {
                _uiLanguage.Value = IsRu ? "EN" : "RU";
                _cachedVisible = -1;
                _cachedReceived = -2;
                _cachedLightCount = -1;
            }
            GUILayout.Space(3f);
            if (GUILayout.Button("×", _smallBtnStyle, OptCloseBtn))
                Close();
            GUILayout.EndHorizontal();

            GUILayout.Space(5f);
            GUILayout.Box(GUIContent.none, _dividerStyle, OptDivider);
            GUILayout.Space(7f);

            // Unified main scroll view (no horizontal bar, smooth vertical scroll on shorter screens).
            _mainScroll = GUILayout.BeginScrollView(_mainScroll, false, false, GUIStyle.none,
                GUI.skin.verticalScrollbar, GUI.skin.scrollView);

            DrawGraphicsCard();

            if (!_ready)
            {
                GUILayout.Space(7f);
                GUILayout.BeginVertical(_cardStyle);
                GUILayout.Label(_store.Error != null
                    ? T("Waiting to save the previous board. Retrying automatically.",
                        "Не удалось сохранить прошлую доску. Повторяем запись.")
                    : T("Open a board to configure lights.", "Открой доску, чтобы настроить свет."), _mutedStyle);
                GUILayout.EndVertical();
            }
            else if (!_canEdit)
            {
                GUILayout.Space(7f);
                DrawPlayerStatusCard();
            }
            else
            {
                GUILayout.Space(7f);
                DrawLightsListCard();

                if (_selected != null)
                {
                    GUILayout.Space(7f);
                    DrawInspectorCard(_selected);
                }
            }

            GUILayout.EndScrollView();

            GUI.DragWindow(new Rect(0f, 0f, _window.width - 74f, 32f));
        }

        private void DrawGraphicsCard()
        {
            bool native = _lightingBackend.Value == LightingBackend.Native;
            bool ru = IsRu;

            GUILayout.BeginVertical(_cardStyle);
            GUILayout.BeginHorizontal(OptEmpty);
            GUILayout.Label(T("Local Graphics", "Локальная графика"), _sectionTitleStyle, OptH20);
            GUILayout.FlexibleSpace();

            string warning = null;
            if (_camera != null)
            {
                int shadowed = _nativeActive ? _nativeRenderer.Shadowed : _renderer?.Shadowed ?? 0;
                int visible = _nativeActive ? _nativeRenderer.Visible : _renderer?.Visible ?? 0;
                if (shadowed != _cachedShadowed || visible != _cachedVisible || ru != _cachedGraphicsRu)
                {
                    _cachedShadowed = shadowed;
                    _cachedVisible = visible;
                    _cachedGraphicsRu = ru;
                    _cachedStatusCompact = ru
                        ? $"{shadowed} теней · {visible} в кадре"
                        : $"{shadowed} shadowed · {visible} in view";
                }
                GUILayout.Label(_cachedStatusCompact, shadowed > 0 ? _statusCountStyle : _statusMutedStyle, OptH20);
                if (_nativeActive && !native)
                    warning = T("PCSS unavailable. Using Native lighting.", "PCSS недоступен. Работает нативный свет.");
                else if (_nativeActive && (QualitySettings.shadows == ShadowQuality.Disable || QualitySettings.shadowDistance <= 0f))
                    warning = T("Shadows are disabled in TaleSpire graphics settings.", "Тени отключены в настройках графики TaleSpire.");
                else if (!native && _shadows != null && !_shadows.Available)
                    warning = T("Shadow maps unavailable.", "Карты теней недоступны.");
            }

            GUILayout.Space(5f);
            if (GUILayout.Button(_graphicsExpanded ? "▴" : "▾", _graphicsExpanded ? _advBtnOpenStyle : _advBtnStyle, OptCollapseBtn))
                _graphicsExpanded = !_graphicsExpanded;
            GUILayout.EndHorizontal();

            if (warning != null)
            {
                GUILayout.Space(3f);
                GUILayout.Label(warning, _mutedStyle);
            }

            if (_graphicsExpanded)
            {
                GUILayout.Space(5f);
                GUILayout.BeginHorizontal(OptEmpty);
                GUILayout.Label(T("Render mode", "Метод рендера"), _labelStyle, OptSettingLabel);
                BackendButton(LightingBackend.Custom, T("PCSS Map", "Карта / PCSS"));
                GUILayout.Space(3f);
                BackendButton(LightingBackend.Native, T("Native", "Нативный"));
                GUILayout.EndHorizontal();

                if (!native)
                {
                    GUILayout.Space(4f);
                    GUILayout.BeginHorizontal(OptEmpty);
                    GUILayout.Label(T("Shadow refresh", "Обновление теней"), _labelStyle, OptSettingLabel);
                    SettingButton(_shadowRefreshRate, 30, T("30 Hz", "30 Гц"), OptHzBtn);
                    GUILayout.Space(3f);
                    SettingButton(_shadowRefreshRate, 60, T("60 Hz", "60 Гц"), OptHzBtn);
                    GUILayout.EndHorizontal();

                    GUILayout.Space(4f);
                    GUILayout.BeginHorizontal(OptEmpty);
                    GUILayout.Label(T("Shadow map", "Карта теней"), _labelStyle, OptSettingLabel);
                    SettingButton(_shadowResolution, 256, "256", OptResBtn);
                    GUILayout.Space(3f);
                    SettingButton(_shadowResolution, 512, "512", OptResBtn);
                    GUILayout.Space(3f);
                    SettingButton(_shadowResolution, 1024, "1024", OptResBtn);
                    GUILayout.Space(3f);
                    SettingButton(_shadowResolution, 2048, "2048", OptResBtn);
                    GUILayout.EndHorizontal();
                }
                else
                {
                    GUILayout.Space(4f);
                    GUILayout.Label(T("Shadow quality follows TaleSpire graphics settings.", "Качество теней задаётся настройками графики TaleSpire."), _mutedStyle);
                }
            }

            GUILayout.EndVertical();
        }

        private void DrawPlayerStatusCard()
        {
            GUILayout.BeginVertical(_cardStyle);
            if (_store.Error != null)
                GUILayout.Label(T("Cannot read this board’s lights. The file is protected.",
                    "Не удалось прочитать светильники. Файл защищён от перезаписи."), _mutedStyle);
            else
            {
                int recv = _receivedLights ?? -1;
                if (recv != _cachedReceived || IsRu != _cachedReceivedRu)
                {
                    _cachedReceived = recv;
                    _cachedReceivedRu = IsRu;
                    _cachedReceivedText = recv >= 0
                        ? (IsRu ? $"Светильников от мастера: {recv} (управляет ГМ)" : $"Lights synced from GM: {recv} (Controlled by GM)")
                        : T("Waiting for lighting from Game Master.", "Ожидание освещения от мастера.");
                }
                GUILayout.Label(_cachedReceivedText, _labelStyle);
            }
            GUILayout.EndVertical();
        }

        private void DrawLightsListCard()
        {
            int count = _store.Lights.Count;
            if (count != _cachedLightCount || IsRu != _cachedLightsRu)
            {
                _cachedLightCount = count;
                _cachedLightsRu = IsRu;
                _cachedLightsTitle = IsRu ? $"Светильники ({count})" : $"Board Lights ({count})";
            }

            GUILayout.BeginVertical(_cardStyle);
            GUILayout.Label(_cachedLightsTitle, _sectionTitleStyle, OptH20);
            GUILayout.Space(4f);

            GUILayout.BeginHorizontal(OptEmpty);
            if (GUILayout.Button(T("+ Point Light", "+ Точечный"),
                _mode == ActionMode.Point ? _btnSelectedStyle : _btnStyle, OptEqualBtn26))
                Begin(ActionMode.Point);
            GUILayout.Space(4f);
            if (GUILayout.Button(T("+ Spotlight", "+ Прожектор"),
                _mode == ActionMode.Spot ? _btnSelectedStyle : _btnStyle, OptEqualBtn26))
                Begin(ActionMode.Spot);
            GUILayout.EndHorizontal();

            string hint = _mode switch
            {
                ActionMode.Point or ActionMode.Spot => T("LMB on surface to place light. RMB / Esc to cancel.", "ЛКМ по поверхности — поставить свет. ПКМ / Esc — отмена."),
                ActionMode.Move => T("LMB on new anchor point. RMB / Esc to cancel.", "ЛКМ по новой точке. ПКМ / Esc — отмена."),
                ActionMode.Aim => T("LMB on target point. RMB / Esc to exit aiming.", "ЛКМ по цели луча. ПКМ / Esc — выйти."),
                _ => null
            };
            string banner = _store.Error != null
                ? T("Save failed. Retrying automatically.", "Не удалось сохранить. Повторяем запись.")
                : _notice ?? hint;
            if (banner != null)
            {
                GUILayout.Space(5f);
                GUILayout.BeginVertical(_subCardStyle);
                GUILayout.Label(banner, _hintStyle);
                GUILayout.EndVertical();
            }

            GUILayout.Space(6f);
            if (count == 0)
            {
                GUILayout.Label(T("No lights placed on this board yet.", "На доске пока нет светильников."), _mutedStyle);
            }
            else
            {
                while (_listLabels.Count < count) _listLabels.Add(default);
                if (_listLabels.Count > count) _listLabels.RemoveRange(count, _listLabels.Count - count);
                GUILayout.BeginVertical(_subCardStyle);
                _listScroll = GUILayout.BeginScrollView(_listScroll, false, false, GUIStyle.none,
                    GUI.skin.verticalScrollbar, GUI.skin.scrollView, _listHeights[Math.Min(count, _listHeights.Length) - 1]);
                for (int i = 0; i < count; ++i)
                {
                    var light = _store.Lights[i];
                    if (i > 0) GUILayout.Space(2f);
                    GUILayout.BeginHorizontal(OptEmpty);
                    DrawSwatch(light.Color, 16f, 24f);
                    GUILayout.Space(5f);
                    string suffix = !light.Enabled
                        ? T("  ·  OFF", "  ·  ВЫКЛ")
                        : (light.Kind == LightKind.Spot
                            ? T("  ·  Spot", "  ·  Прож.")
                            : (light.Torch ? T("  ·  Torch", "  ·  Факел") : string.Empty));
                    var label = _listLabels[i];
                    if (label.Name != light.Name || label.Suffix != suffix)
                        _listLabels[i] = label = (light.Name, suffix, suffix.Length == 0 ? light.Name : light.Name + suffix);
                    bool isSel = ReferenceEquals(light, _selected);
                    if (GUILayout.Button(label.Text, isSel ? _btnListSelectedStyle : _btnListStyle, OptH24))
                    {
                        Select(light);
                        _mode = ActionMode.None;
                    }
                    GUILayout.EndHorizontal();
                }
                GUILayout.EndScrollView();
                GUILayout.EndVertical();
            }
            GUILayout.EndVertical();
        }

        private void DrawInspectorCard(LightEntry light)
        {
            GUILayout.BeginVertical(_cardStyle);
            bool dataChanged = false;

            // Row 1: Name text field + tactile Power ON/OFF toggle button (no checkbox).
            GUILayout.BeginHorizontal(OptEmpty);
            GUI.SetNextControlName(NameField);
            string nextName = GUILayout.TextField(light.Name, 48, _fieldStyle, OptH24);
            if (nextName != light.Name)
            {
                light.Name = nextName;
                dataChanged = true;
            }
            GUILayout.Space(4f);
            if (GUILayout.Button(
                light.Enabled ? T("ON", "ВКЛ") : T("OFF", "ВЫКЛ"),
                light.Enabled ? _btnSelectedStyle : _btnStyle, OptPowerBtn))
            {
                light.Enabled = !light.Enabled;
                dataChanged = true;
            }
            GUILayout.EndHorizontal();

            // Row 2: Board actions (Focus / Move / Aim).
            GUILayout.Space(5f);
            GUILayout.BeginHorizontal(OptEmpty);
            if (GUILayout.Button(T("Focus", "Найти"), _btnStyle, OptEqualBtn24) && CameraController.HasInstance)
                CameraController.LookAtTarget(light.Position);
            GUILayout.Space(3f);
            if (GUILayout.Button(T("Move", "Переместить"),
                _mode == ActionMode.Move ? _btnSelectedStyle : _btnStyle, OptEqualBtn24))
                Begin(ActionMode.Move);
            if (light.Kind == LightKind.Spot)
            {
                GUILayout.Space(3f);
                if (GUILayout.Button(T("Aim", "Навести"),
                    _mode == ActionMode.Aim ? _btnSelectedStyle : _btnStyle, OptEqualBtn24))
                    Begin(ActionMode.Aim);
            }
            GUILayout.EndHorizontal();

            // Row 3: 3D Gizmo mode segmented buttons.
            GUILayout.Space(3f);
            GUILayout.BeginHorizontal(OptEmpty);
            GizmoButton(false, T("Move Axes", "Оси перемещения"));
            GUILayout.Space(3f);
            GizmoButton(true, T("Rotate Rings", "Кольца вращения"));
            GUILayout.EndHorizontal();

            if (_mode == ActionMode.None)
            {
                GUILayout.Space(3f);
                GUILayout.Label(_gizmo.Rotate
                    ? T("Drag the X, Y, or Z ring on the board. RMB slider to reset.", "Тяни кольцо X, Y или Z на доске. ПКМ по ползунку — сброс.")
                    : T("Drag the X, Y, or Z arrow on the board. RMB slider to reset.", "Тяни стрелку X, Y или Z на доске. ПКМ по ползунку — сброс."), _mutedStyle);
            }

            // Sub-card: Light Parameters.
            GUILayout.Space(5f);
            GUILayout.BeginVertical(_subCardStyle);
            dataChanged |= DrawSlider(0, T("Height", "Высота"), ref light.Height, -3f, 16f, light.DefaultHeight, "0.00");
            dataChanged |= DrawSlider(1, T("Radius", "Радиус"), ref light.Range, 0.75f, 48f, light.DefaultRange, "0.0");
            dataChanged |= DrawSlider(2, T("Intensity", "Интенсивность"), ref light.Intensity, 0f, light.MaxIntensity, light.DefaultIntensity, "0.0");

            if (light.Kind == LightKind.Point)
            {
                GUILayout.Space(4f);
                if (GUILayout.Button(
                    light.Torch ? T("Torch Flicker: ON", "Факел: ВКЛ") : T("Torch Flicker: OFF", "Факел: ВЫКЛ"),
                    light.Torch ? _btnSelectedStyle : _btnStyle, OptH24))
                {
                    light.Torch = !light.Torch;
                    dataChanged = true;
                }
            }
            else
            {
                dataChanged |= DrawSlider(3, T("Cone Angle", "Угол луча"), ref light.Angle, 12f, 120f, 55f, "0°");
                var dir = light.Direction;
                bool vertical = Mathf.Abs(dir.y) > 0.9995f;
                Vector3 horizRef = vertical ? Vector3.ProjectOnPlane(light.Rotation * Vector3.up, Vector3.up) : dir;
                float yaw = horizRef.sqrMagnitude > 0.0001f ? Mathf.Atan2(horizRef.x, horizRef.z) * Mathf.Rad2Deg : 0f;
                float pitch = Mathf.Clamp(-Mathf.Asin(Mathf.Clamp(dir.y, -1f, 1f)) * Mathf.Rad2Deg, -89.9f, 89.9f);
                float newYaw = yaw;
                float newPitch = pitch;
                bool yawChanged = DrawSlider(4, T("Yaw", "Поворот"), ref newYaw, -180f, 180f, 0f, "0°");
                bool pitchChanged = DrawSlider(5, T("Pitch", "Наклон"), ref newPitch, -89.9f, 89.9f, 89.9f, "0°");
                if (pitchChanged || (!vertical && yawChanged))
                {
                    light.Aim(Quaternion.Euler(newPitch, newYaw, 0f) * Vector3.forward);
                    dataChanged = true;
                }
                else if (vertical && yawChanged)
                {
                    light.SetRotation(Quaternion.AngleAxis(newYaw - yaw, Vector3.up) * light.Rotation);
                    dataChanged = true;
                }
            }
            GUILayout.EndVertical();

            // Sub-card: Color + 1-click tabletop presets + RGB sliders + HEX.
            GUILayout.Space(6f);
            GUILayout.BeginVertical(_subCardStyle);
            GUILayout.BeginHorizontal(OptEmpty);
            GUILayout.Label(T("Color", "Цвет"), _sectionTitleStyle, OptH20);
            GUILayout.FlexibleSpace();
            for (int p = 0; p < ColorPresets.Length; ++p)
            {
                if (p > 0) GUILayout.Space(3f);
                if (DrawPresetChip(ColorPresets[p]))
                {
                    light.Color = ColorPresets[p];
                    _hex = ColorUtility.ToHtmlStringRGB(light.Color);
                    dataChanged = true;
                }
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(3f);
            Color c = light.Color;
            bool rgbChanged = false;
            rgbChanged |= DrawSlider(6, "R", ref c.r, 0f, 1f, 1.00f, "0.00");
            rgbChanged |= DrawSlider(7, "G", ref c.g, 0f, 1f, 0.79f, "0.00");
            rgbChanged |= DrawSlider(8, "B", ref c.b, 0f, 1f, 0.55f, "0.00");
            if (rgbChanged)
            {
                light.Color = c;
                _hex = ColorUtility.ToHtmlStringRGB(light.Color);
                dataChanged = true;
            }

            GUILayout.Space(4f);
            GUILayout.BeginHorizontal(OptEmpty);
            DrawSwatch(light.Color, 22f, 24f);
            GUILayout.Space(4f);
            GUI.SetNextControlName(ColorField);
            _hex = GUILayout.TextField(_hex, 7, _fieldStyle, OptH24);
            GUILayout.Space(4f);
            if (GUILayout.Button(T("Apply HEX", "Задать HEX"), _btnStyle, OptApplyHexBtn))
            {
                if (ColorUtility.TryParseHtmlString(_hex.StartsWith("#") ? _hex : "#" + _hex, out Color parsed))
                {
                    if (light.Color != parsed)
                    {
                        light.Color = parsed;
                        dataChanged = true;
                    }
                    _hex = ColorUtility.ToHtmlStringRGB(light.Color);
                    _notice = null;
                }
                else
                    _notice = T("Color must be in RRGGBB format.", "Цвет должен быть в формате RRGGBB.");
            }
            GUILayout.EndHorizontal();
            GUILayout.EndVertical();

            // Sub-card: Shadows (tactile toggle button, no checkbox).
            GUILayout.Space(6f);
            GUILayout.BeginVertical(_subCardStyle);
            bool castsShadows = light.Shadows != ShadowMode.Off;
            if (GUILayout.Button(
                castsShadows ? T("Casts Shadows: ON", "Тени: ВКЛ") : T("Casts Shadows: OFF", "Тени: ВЫКЛ"),
                castsShadows ? _btnSelectedStyle : _btnStyle, OptH24))
            {
                light.SetShadowCasting(!castsShadows);
                castsShadows = !castsShadows;
                dataChanged = true;
            }
            if (castsShadows)
            {
                bool native = _lightingBackend.Value == LightingBackend.Native;
                GUILayout.Space(4f);
                GUILayout.BeginHorizontal(OptEmpty);
                dataChanged |= ShadowButton(light, ShadowMode.Hard, native ? T("Hard", "Жёсткие") : T("Sharp Map", "Карта"));
                GUILayout.Space(3f);
                dataChanged |= ShadowButton(light, ShadowMode.Pcss, native ? T("Soft", "Мягкие") : "PCSS");
                GUILayout.EndHorizontal();
                if (!native && light.Shadows == ShadowMode.Pcss)
                {
                    GUILayout.Space(3f);
                    dataChanged |= DrawSlider(9, T("Softness", "Мягкость"), ref light.EmitterRadius, 0.03f, 0.9f, 0.05f, "0.00");
                }
            }
            GUILayout.EndVertical();

            // Footer: Delete light confirmation.
            GUILayout.Space(6f);
            if (_confirmRemove)
            {
                GUILayout.BeginHorizontal(OptEmpty);
                if (GUILayout.Button(T("Confirm Delete", "Удалить"), _btnDangerStyle, OptEqualBtn24))
                {
                    _store.Remove(light);
                    Select(null);
                    _mode = ActionMode.None;
                    GUILayout.EndHorizontal();
                    GUILayout.EndVertical();
                    return;
                }
                GUILayout.Space(4f);
                if (GUILayout.Button(T("Cancel", "Отмена"), _btnStyle, OptEqualBtn24))
                    _confirmRemove = false;
                GUILayout.EndHorizontal();
            }
            else if (GUILayout.Button(T("Delete Light...", "Удалить светильник…"), _btnStyle, OptH24))
            {
                _confirmRemove = true;
            }

            if (dataChanged && _selected == light)
                _store.Changed();

            string focused = GUI.GetNameOfFocusedControl();
            _editingText = focused == NameField || focused == ColorField;
            GUILayout.EndVertical();
        }

        private void BackendButton(LightingBackend backend, string label)
        {
            var style = _lightingBackend.Value == backend ? _btnSelectedStyle : _btnStyle;
            if (GUILayout.Button(label, style, OptEqualBtn24) && _lightingBackend.Value != backend)
                _lightingBackend.Value = backend;
        }

        private void SettingButton(ConfigEntry<int> setting, int value, string label, GUILayoutOption[] opts)
        {
            var style = setting.Value == value ? _btnSelectedStyle : _btnStyle;
            if (GUILayout.Button(label, style, opts) && setting.Value != value)
                setting.Value = value;
        }

        private bool ShadowButton(LightEntry light, ShadowMode mode, string label)
        {
            if (GUILayout.Button(label, light.Shadows == mode ? _btnSelectedStyle : _btnStyle, OptEqualBtn24) && light.Shadows != mode)
            {
                light.SetShadowMode(mode);
                return true;
            }
            return false;
        }

        private void GizmoButton(bool rotate, string label)
        {
            bool active = _mode == ActionMode.None && _gizmo.Rotate == rotate;
            if (GUILayout.Button(label, active ? _btnSelectedStyle : _btnStyle, OptEqualBtn24))
            {
                if (ClaimTool())
                {
                    _notice = null;
                    _mode = ActionMode.None;
                    _gizmo.Rotate = rotate;
                }
                else
                    _notice = T("Close the game menu and try again.", "Закрой игровое меню и повтори действие.");
            }
        }

        private bool DrawSlider(int slot, string label, ref float value, float min, float max, float defaultValue, string fmt)
        {
            GUILayout.BeginHorizontal(OptEmpty);
            GUILayout.Label(label, _labelStyle, OptSliderLabel);
            Rect labelRect = GUILayoutUtility.GetLastRect();
            Rect sliderRect = GUILayoutUtility.GetRect(SliderMeasureContent, _sliderStyle);

            // Intercept RMB over slider track/thumb BEFORE GUI.HorizontalSlider (Unity's SliderHandler consumes RMB).
            Event ev = Event.current;
            bool resetRequested = false;
            if (ev.type == EventType.MouseDown && ev.button == 1 && sliderRect.Contains(ev.mousePosition))
            {
                ev.Use();
                resetRequested = true;
            }

            float next = GUI.HorizontalSlider(sliderRect, value, min, max, _sliderStyle, _sliderThumbStyle);

            // Draw sleek 2px active progress bar along the left rail up to the circular thumb.
            if (ev.type == EventType.Repaint && max > min)
            {
                float t = Mathf.Clamp01(((resetRequested ? defaultValue : next) - min) / (max - min));
                float fillW = Mathf.Max(0f, t * Mathf.Max(0f, sliderRect.width - 12f));
                if (fillW > 0.5f)
                    GUI.DrawTexture(new Rect(sliderRect.x + 1f, sliderRect.y + 6f, fillW, 2f), _texSliderFill);
            }

            string formatted = FormatCached(slot, resetRequested ? defaultValue : next, fmt);
            GUILayout.Label(formatted, _valueStyle, OptSliderValue);
            Rect valRect = GUILayoutUtility.GetLastRect();
            GUILayout.EndHorizontal();

            // Also support RMB on the label or numeric readout.
            if (!resetRequested && ev.type == EventType.MouseDown && ev.button == 1)
            {
                float yMin = Mathf.Min(labelRect.yMin, sliderRect.yMin);
                float yMax = Mathf.Max(labelRect.yMax, sliderRect.yMax);
                var rowRect = new Rect(labelRect.xMin, yMin, valRect.xMax - labelRect.xMin, yMax - yMin);
                if (rowRect.Contains(ev.mousePosition))
                {
                    ev.Use();
                    resetRequested = true;
                }
            }

            if (resetRequested)
            {
                if (!Mathf.Approximately(value, defaultValue))
                {
                    value = defaultValue;
                    return true;
                }
                return false;
            }

            if (!Mathf.Approximately(next, value))
            {
                value = next;
                return true;
            }
            return false;
        }

        private string FormatCached(int slot, float val, string fmt)
        {
            if (slot < 0 || slot >= _sliderCache.Length)
                return FormatValue(val, fmt);
            ref CachedValueString entry = ref _sliderCache[slot];
            if (!entry.Valid || entry.Format != fmt || !Mathf.Approximately(entry.Value, val))
            {
                entry.Value = val;
                entry.Format = fmt;
                entry.Text = FormatValue(val, fmt);
                entry.Valid = true;
            }
            return entry.Text;
        }

        private static string FormatValue(float val, string fmt)
        {
            float clean = Mathf.Abs(val) < 0.0005f ? 0f : val;
            string text = clean.ToString(fmt, CultureInfo.InvariantCulture);
            if (text == "-0.00") return "0.00";
            if (text == "-0.0") return "0.0";
            if (text == "-0°") return "0°";
            return text;
        }

        private void Select(LightEntry light)
        {
            _selected = light;
            _editingText = false;
            _notice = null;
            _confirmRemove = false;
            _hex = light == null ? string.Empty : ColorUtility.ToHtmlStringRGB(light.Color);
            for (int i = 0; i < _sliderCache.Length; ++i)
                _sliderCache[i].Valid = false;
        }

        private void DrawSwatch(Color color, float size, float rowHeight)
        {
            GUILayoutOption[] opts = size > 18f ? OptSwatch22 : OptSwatch16;
            Rect outer = GUILayoutUtility.GetRect(size, rowHeight, opts);
            float y = outer.y + Mathf.Round((rowHeight - size) * 0.5f);
            var frame = new Rect(outer.x, y, size, size);
            GUI.DrawTexture(frame, _texSwatchBorder);
            var inner = new Rect(frame.x + 1f, frame.y + 1f, size - 2f, size - 2f);
            var old = GUI.color;
            GUI.color = color;
            GUI.DrawTexture(inner, Texture2D.whiteTexture);
            GUI.color = old;
        }

        private bool DrawPresetChip(Color color)
        {
            Rect rect = GUILayoutUtility.GetRect(18f, 18f, OptPresetChip);
            bool hover = rect.Contains(Event.current.mousePosition);
            GUI.DrawTexture(rect, hover ? _texSliderFill : _texSwatchBorder);
            var inner = new Rect(rect.x + 1f, rect.y + 1f, rect.width - 2f, rect.height - 2f);
            var old = GUI.color;
            GUI.color = color;
            GUI.DrawTexture(inner, Texture2D.whiteTexture);
            GUI.color = old;
            return GUI.Button(rect, GUIContent.none, GUIStyle.none);
        }

        private void EnsureStyles()
        {
            if (_stylesReady) return;
            _stylesReady = true;

            _texWindow = MakeBorderedTex(new Color32(17, 22, 31, 248), new Color32(58, 76, 102, 255));
            _texCard = MakeBorderedTex(new Color32(26, 34, 46, 255), new Color32(44, 58, 78, 255));
            _texSubCard = MakeBorderedTex(new Color32(20, 27, 37, 255), new Color32(40, 52, 70, 255));
            _texBtn = MakeBorderedTex(new Color32(34, 45, 60, 255), new Color32(52, 68, 90, 255));
            _texBtnHover = MakeBorderedTex(new Color32(44, 58, 77, 255), new Color32(72, 95, 125, 255));
            _texAccent = MakeBorderedTex(new Color32(44, 96, 144, 255), new Color32(82, 146, 202, 255));
            _texAccentHover = MakeBorderedTex(new Color32(54, 112, 166, 255), new Color32(98, 164, 220, 255));
            _texDanger = MakeBorderedTex(new Color32(118, 42, 48, 255), new Color32(178, 74, 82, 255));
            _texDangerHover = MakeBorderedTex(new Color32(142, 52, 58, 255), new Color32(204, 90, 98, 255));
            _texAdvActive = MakeBorderedTex(new Color32(39, 64, 92, 255), new Color32(72, 112, 152, 255));
            _texField = MakeBorderedTex(new Color32(15, 20, 28, 255), new Color32(52, 68, 90, 255));
            _texFieldFocus = MakeBorderedTex(new Color32(18, 24, 34, 255), new Color32(82, 146, 202, 255));
            _texDivider = MakeSolidTex(new Color32(52, 68, 90, 180));
            _texSliderTrack = MakeSliderTrackTex();
            _texSliderFill = MakeSolidTex(new Color32(78, 146, 206, 255));
            _texSliderThumb = MakeSliderThumbTex(new Color32(110, 174, 228, 255), new Color32(190, 224, 252, 255));
            _texSliderThumbActive = MakeSliderThumbTex(new Color32(146, 202, 248, 255), new Color32(235, 246, 255, 255));
            _texSwatchBorder = MakeSolidTex(new Color32(72, 92, 118, 255));
            _font = Font.CreateDynamicFontFromOSFont(new[] { "Segoe UI", "Arial" }, 13);

            var border1 = new RectOffset(1, 1, 1, 1);

            _winStyle = new GUIStyle(GUI.skin.window)
            {
                font = _font,
                border = border1,
                padding = new RectOffset(11, 11, 10, 11)
            };
            _winStyle.normal.background = _texWindow;
            _winStyle.onNormal.background = _texWindow;
            _winStyle.focused.background = _texWindow;
            _winStyle.onFocused.background = _texWindow;

            _cardStyle = new GUIStyle(GUI.skin.box)
            {
                border = border1,
                padding = new RectOffset(9, 9, 7, 7),
                margin = new RectOffset(0, 0, 0, 0)
            };
            _cardStyle.normal.background = _texCard;
            _cardStyle.focused.background = null;

            _subCardStyle = new GUIStyle(GUI.skin.box)
            {
                border = border1,
                padding = new RectOffset(8, 8, 6, 6),
                margin = new RectOffset(0, 0, 0, 0)
            };
            _subCardStyle.normal.background = _texSubCard;
            _subCardStyle.focused.background = null;

            _headerStyle = new GUIStyle(GUI.skin.label)
            {
                font = _font,
                fontSize = 15,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleLeft,
                margin = new RectOffset(0, 0, 0, 0),
                padding = new RectOffset(0, 0, 0, 0)
            };
            _headerStyle.normal.textColor = new Color32(242, 247, 254, 255);

            _versionStyle = new GUIStyle(GUI.skin.label)
            {
                font = _font,
                fontSize = 11,
                alignment = TextAnchor.MiddleLeft,
                margin = new RectOffset(0, 0, 1, 0),
                padding = new RectOffset(0, 0, 0, 0)
            };
            _versionStyle.normal.textColor = new Color32(130, 152, 178, 255);

            _sectionTitleStyle = new GUIStyle(GUI.skin.label)
            {
                font = _font,
                fontSize = 12,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleLeft,
                clipping = TextClipping.Clip,
                margin = new RectOffset(0, 0, 0, 0),
                padding = new RectOffset(0, 0, 0, 0)
            };
            _sectionTitleStyle.normal.textColor = new Color32(188, 208, 232, 255);

            _labelStyle = new GUIStyle(GUI.skin.label)
            {
                font = _font,
                fontSize = 12,
                alignment = TextAnchor.MiddleLeft,
                clipping = TextClipping.Clip,
                margin = new RectOffset(0, 0, 0, 0),
                padding = new RectOffset(0, 0, 0, 0)
            };
            _labelStyle.normal.textColor = new Color32(226, 235, 245, 255);

            _valueStyle = new GUIStyle(_labelStyle)
            {
                alignment = TextAnchor.MiddleRight
            };
            _valueStyle.normal.textColor = new Color32(166, 188, 212, 255);

            _mutedStyle = new GUIStyle(GUI.skin.label)
            {
                font = _font,
                fontSize = 11,
                wordWrap = true,
                alignment = TextAnchor.MiddleLeft,
                margin = new RectOffset(0, 0, 0, 0),
                padding = new RectOffset(0, 0, 0, 0)
            };
            _mutedStyle.normal.textColor = new Color32(150, 170, 194, 255);

            _hintStyle = new GUIStyle(_mutedStyle);
            _hintStyle.normal.textColor = new Color32(142, 206, 255, 255);

            _statusCountStyle = new GUIStyle(_labelStyle)
            {
                fontSize = 11,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleRight
            };
            _statusCountStyle.normal.textColor = new Color32(118, 214, 206, 255);

            _statusMutedStyle = new GUIStyle(_statusCountStyle)
            {
                fontStyle = FontStyle.Normal
            };
            _statusMutedStyle.normal.textColor = new Color32(138, 158, 182, 255);

            _gizmoLabelStyle = new GUIStyle(_labelStyle)
            {
                alignment = TextAnchor.MiddleCenter,
                fontStyle = FontStyle.Bold
            };

            _btnStyle = new GUIStyle(GUI.skin.button)
            {
                font = _font,
                fontSize = 12,
                border = border1,
                alignment = TextAnchor.MiddleCenter,
                clipping = TextClipping.Clip,
                padding = new RectOffset(6, 6, 2, 2),
                margin = new RectOffset(0, 0, 0, 0)
            };
            _btnStyle.normal.background = _texBtn;
            _btnStyle.normal.textColor = new Color32(224, 234, 245, 255);
            _btnStyle.hover.background = _texBtnHover;
            _btnStyle.hover.textColor = Color.white;
            _btnStyle.active.background = _texAccent;
            _btnStyle.active.textColor = Color.white;
            _btnStyle.focused.background = null;
            _btnStyle.onNormal.background = null;
            _btnStyle.onHover.background = null;
            _btnStyle.onActive.background = null;
            _btnStyle.onFocused.background = null;

            _btnSelectedStyle = new GUIStyle(_btnStyle);
            _btnSelectedStyle.normal.background = _texAccent;
            _btnSelectedStyle.normal.textColor = Color.white;
            _btnSelectedStyle.hover.background = _texAccentHover;
            _btnSelectedStyle.hover.textColor = Color.white;

            _btnDangerStyle = new GUIStyle(_btnStyle);
            _btnDangerStyle.normal.background = _texDanger;
            _btnDangerStyle.normal.textColor = Color.white;
            _btnDangerStyle.hover.background = _texDangerHover;
            _btnDangerStyle.hover.textColor = Color.white;
            _btnDangerStyle.active.background = _texDangerHover;

            _btnListStyle = new GUIStyle(_btnStyle)
            {
                alignment = TextAnchor.MiddleLeft,
                padding = new RectOffset(8, 8, 2, 2)
            };

            _btnListSelectedStyle = new GUIStyle(_btnSelectedStyle)
            {
                alignment = TextAnchor.MiddleLeft,
                padding = new RectOffset(8, 8, 2, 2)
            };

            _smallBtnStyle = new GUIStyle(_btnStyle)
            {
                fontSize = 11,
                padding = new RectOffset(5, 5, 2, 2)
            };

            _advBtnStyle = new GUIStyle(_btnStyle)
            {
                fontSize = 11,
                padding = new RectOffset(4, 4, 1, 1)
            };
            _advBtnStyle.normal.textColor = new Color32(178, 198, 220, 255);

            _advBtnOpenStyle = new GUIStyle(_advBtnStyle);
            _advBtnOpenStyle.normal.background = _texAdvActive;
            _advBtnOpenStyle.normal.textColor = new Color32(225, 240, 255, 255);
            _advBtnOpenStyle.hover.background = _texAccent;

            _fieldStyle = new GUIStyle(GUI.skin.textField)
            {
                font = _font,
                fontSize = 12,
                border = border1,
                alignment = TextAnchor.MiddleLeft,
                padding = new RectOffset(6, 6, 2, 2),
                margin = new RectOffset(0, 0, 0, 0)
            };
            _fieldStyle.normal.background = _texField;
            _fieldStyle.normal.textColor = new Color32(236, 243, 252, 255);
            _fieldStyle.hover.background = _texField;
            _fieldStyle.hover.textColor = Color.white;
            _fieldStyle.focused.background = _texFieldFocus;
            _fieldStyle.focused.textColor = Color.white;
            _fieldStyle.active.background = _texFieldFocus;
            _fieldStyle.active.textColor = Color.white;

            _dividerStyle = new GUIStyle
            {
                margin = new RectOffset(0, 0, 0, 0),
                padding = new RectOffset(0, 0, 0, 0)
            };
            _dividerStyle.normal.background = _texDivider;

            _sliderStyle = new GUIStyle(GUI.skin.horizontalSlider)
            {
                fixedHeight = 14f,
                margin = new RectOffset(4, 4, 3, 3),
                padding = new RectOffset(0, 0, 0, 0),
                border = new RectOffset(1, 1, 0, 0),
                overflow = new RectOffset(0, 0, 0, 0)
            };
            _sliderStyle.normal.background = _texSliderTrack;
            _sliderStyle.focused.background = null;

            _sliderThumbStyle = new GUIStyle(GUI.skin.horizontalSliderThumb)
            {
                fixedWidth = 12f,
                fixedHeight = 14f,
                margin = new RectOffset(0, 0, 0, 0),
                padding = new RectOffset(0, 0, 0, 0),
                border = new RectOffset(0, 0, 0, 0),
                overflow = new RectOffset(0, 0, 0, 0)
            };
            _sliderThumbStyle.normal.background = _texSliderThumb;
            _sliderThumbStyle.hover.background = _texSliderThumbActive;
            _sliderThumbStyle.active.background = _texSliderThumbActive;
            _sliderThumbStyle.focused.background = null;
        }

        private static Texture2D MakeSolidTex(Color32 color)
        {
            var tex = new Texture2D(1, 1, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
            tex.SetPixel(0, 0, color);
            tex.Apply(false, true);
            return tex;
        }

        private static Texture2D MakeBorderedTex(Color32 fill, Color32 border)
        {
            var tex = new Texture2D(3, 3, TextureFormat.RGBA32, false)
            {
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.HideAndDontSave
            };
            for (int y = 0; y < 3; y++)
            {
                for (int x = 0; x < 3; x++)
                    tex.SetPixel(x, y, (x == 1 && y == 1) ? fill : border);
            }
            tex.Apply(false, true);
            return tex;
        }

        private static Texture2D MakeSliderTrackTex()
        {
            var tex = new Texture2D(4, 14, TextureFormat.RGBA32, false)
            {
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.HideAndDontSave
            };
            var clear = new Color32(0, 0, 0, 0);
            var border = new Color32(52, 68, 90, 255);
            var fill = new Color32(15, 20, 28, 255);
            for (int y = 0; y < 14; y++)
            {
                Color32 c = (y == 5 || y == 8) ? border : ((y == 6 || y == 7) ? fill : clear);
                for (int x = 0; x < 4; x++)
                    tex.SetPixel(x, y, c);
            }
            tex.Apply(false, true);
            return tex;
        }

        private static Texture2D MakeSliderThumbTex(Color32 fill, Color32 rim)
        {
            var tex = new Texture2D(12, 14, TextureFormat.RGBA32, false)
            {
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.HideAndDontSave
            };
            var clear = new Color32(0, 0, 0, 0);
            for (int y = 0; y < 14; y++)
            {
                for (int x = 0; x < 12; x++)
                {
                    float dx = (x - 5.5f) / 4.8f;
                    float dy = (y - 6.5f) / 5.4f;
                    float d2 = dx * dx + dy * dy;
                    if (d2 > 1.0f) tex.SetPixel(x, y, clear);
                    else if (d2 > 0.65f) tex.SetPixel(x, y, rim);
                    else tex.SetPixel(x, y, fill);
                }
            }
            tex.Apply(false, true);
            return tex;
        }

        public void Dispose()
        {
            Close();
            _inputBlocker.Dispose();
            if (_toolObject != null) Object.Destroy(_toolObject);
            if (_font != null) Object.Destroy(_font);
            if (_texWindow != null) Object.Destroy(_texWindow);
            if (_texCard != null) Object.Destroy(_texCard);
            if (_texSubCard != null) Object.Destroy(_texSubCard);
            if (_texBtn != null) Object.Destroy(_texBtn);
            if (_texBtnHover != null) Object.Destroy(_texBtnHover);
            if (_texAccent != null) Object.Destroy(_texAccent);
            if (_texAccentHover != null) Object.Destroy(_texAccentHover);
            if (_texDanger != null) Object.Destroy(_texDanger);
            if (_texDangerHover != null) Object.Destroy(_texDangerHover);
            if (_texAdvActive != null) Object.Destroy(_texAdvActive);
            if (_texField != null) Object.Destroy(_texField);
            if (_texFieldFocus != null) Object.Destroy(_texFieldFocus);
            if (_texDivider != null) Object.Destroy(_texDivider);
            if (_texSliderTrack != null) Object.Destroy(_texSliderTrack);
            if (_texSliderFill != null) Object.Destroy(_texSliderFill);
            if (_texSliderThumb != null) Object.Destroy(_texSliderThumb);
            if (_texSliderThumbActive != null) Object.Destroy(_texSliderThumbActive);
            if (_texSwatchBorder != null) Object.Destroy(_texSwatchBorder);
        }
    }
}
