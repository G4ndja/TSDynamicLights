using System;
using System.Reflection;
using BepInEx.Configuration;
using BepInEx.Logging;
using TaleSpire.Ui;
using TSDynamicLights.Rendering;
using UnityEngine;

namespace TSDynamicLights
{
    internal sealed class LightEditor : IDisposable
    {
        private enum ActionMode { None, Point, Spot, Move, Aim }
        private const string NameField = "TSDynamicLights.Name";
        private const string ColorField = "TSDynamicLights.Hex";

        private static readonly MethodInfo SwitchTool = typeof(BoardToolManager).GetMethod("SwitchToTool",
            BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(BoardTool), typeof(BoardToolManager.Type) }, null);
        private readonly BoardLightStore _store;
        private readonly ConfigEntry<LightingBackend> _lightingBackend;
        private readonly ConfigEntry<int> _shadowRefreshRate;
        private readonly ConfigEntry<int> _shadowResolution;
        private readonly ConfigEntry<string> _uiLanguage;
        private readonly ManualLogSource _log;
        private readonly LightTransformGizmo _gizmo = new LightTransformGizmo();
        private readonly int _windowId = "TSDynamicLights.Editor".GetHashCode();
        private Rect _window = new Rect(24, 85, 412, 634);
        private Vector2 _listScroll, _editorScroll;
        private bool _open, _ready, _confirmRemove, _gizmoConsumedClick;
        private bool _canEdit;
        private bool _editingText;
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
        private GUIStyle _header, _body, _muted, _button, _selectedButton, _field, _gizmoLabel, _shadowCount;
        private Font _font;
        private Texture2D _panel, _card, _accent, _hover;
        private GUIStyle _windowStyle, _cardStyle;

        // Cached formatted labels to avoid per-OnGUI-event string allocations.
        private int _cachedShadowed = -1, _cachedVisible = -1, _cachedReceived = -2;
        private bool _cachedStatusRu;
        private string _cachedShadowedText = "0";
        private string _cachedVisibleText = string.Empty;
        private string _cachedReceivedText = string.Empty;

        public LightEditor(BoardLightStore store, ConfigEntry<LightingBackend> lightingBackend,
            ConfigEntry<int> shadowRefreshRate, ConfigEntry<int> shadowResolution,
            ConfigEntry<string> uiLanguage, ManualLogSource log)
        {
            _store = store;
            _lightingBackend = lightingBackend;
            _shadowRefreshRate = shadowRefreshRate;
            _shadowResolution = shadowResolution;
            _uiLanguage = uiLanguage;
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
            if (boardAvailable) ClaimTool();
        }

        public void SetBoardAvailable(bool ready)
        {
            if (!ready) FinishGizmo();
            if (!_ready && ready && _open) ClaimTool();
            _ready = ready;
            if (_open && Input.GetKeyDown(KeyCode.Escape) && !InputFieldManager.IsInputFieldActive())
            {
                _escapedFrame = Time.frameCount;
                Back();
            }
        }

        public void OnBoardChanged()
        {
            FinishGizmo();
            ReleaseTool();
            Select(null);
            _mode = ActionMode.None;
            _notice = null;
            _editingText = false;
        }

        private void Close()
        {
            FinishGizmo();
            _open = false;
            _mode = ActionMode.None;
            _editingText = false;
            ReleaseTool();
        }

        internal void Back()
        {
            if (DraggingGizmo) FinishGizmo(cancel: true);
            else if (_mode != ActionMode.None) _mode = ActionMode.None;
            else Close();
        }

        internal void OnToolEnded()
        {
            FinishGizmo();
            _previousTool = null;
            _mode = ActionMode.None;
            _open = false;
            _editingText = false;
        }

        internal void OnFocusLost() => FinishGizmo();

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
            if (!_ready || !_canEdit || !CameraController.HasInstance) return;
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

        public void RendererStatus(Camera camera, LightRenderer renderer, ShadowCache shadows, NativeLightRenderer nativeRenderer)
        {
            _camera = camera;
            _renderer = renderer;
            _shadows = shadows;
            _nativeRenderer = nativeRenderer;
        }

        private void DrawRendererStatus()
        {
            bool native = _lightingBackend.Value == LightingBackend.Native;
            bool ru = IsRu;
            if (_camera == null)
                GUILayout.Label(T("Open a board to configure lights.", "Открой доску, чтобы настроить свет."), _muted);
            else if (!native && _camera.actualRenderingPath != RenderingPath.DeferredShading)
                GUILayout.Label(T("Custom lighting requires Deferred rendering.", "Свету нужен отложенный рендер доски (Deferred)."), _muted);
            else if (!native && _renderer == null)
                GUILayout.Label(T("Lighting shader unavailable.", "Шейдер освещения недоступен."), _muted);
            else
            {
                int shadowed = native ? _nativeRenderer.Shadowed : _renderer.Shadowed;
                int visible = native ? _nativeRenderer.Visible : _renderer.Visible;
                if (shadowed != _cachedShadowed)
                {
                    _cachedShadowed = shadowed;
                    _cachedShadowedText = shadowed.ToString();
                }
                if (visible != _cachedVisible || ru != _cachedStatusRu)
                {
                    _cachedVisible = visible;
                    _cachedStatusRu = ru;
                    _cachedVisibleText = ru ? $"Всего источников в кадре — {visible}" : $"Total lights in view: {visible}";
                }
                string status = _cachedVisibleText;
                if (native && QualitySettings.shadows == ShadowQuality.Disable)
                    status = T("Shadows are disabled in TaleSpire graphics settings.", "Тени отключены в настройках TaleSpire.");
                else if (!native && !_shadows.Available)
                    status = T("Shadow maps unavailable.", "Карты теней недоступны.");

                GUILayout.BeginHorizontal(_cardStyle);
                GUILayout.Label(_cachedShadowedText, _shadowCount);
                GUILayout.BeginVertical();
                GUILayout.Label(native
                    ? T("Lights with Unity shadows active", "Источников с включёнными тенями Unity")
                    : T("Shadow-casting lights in view", "Источников с тенями в кадре"), _body);
                GUILayout.Label(status, _muted);
                GUILayout.EndVertical();
                GUILayout.EndHorizontal();
            }
        }

        public void Draw()
        {
            if (!_open) return;
            SetupStyles();
            _window.height = _ready && _canEdit ? Mathf.Clamp(Screen.height - 100, 430, 680) :
                (_lightingBackend.Value == LightingBackend.Custom ? 292f : 254f);
            _window.x = Mathf.Clamp(_window.x, 0, Mathf.Max(0, Screen.width - _window.width));
            _window.y = Mathf.Clamp(_window.y, 0, Mathf.Max(0, Screen.height - _window.height));
            if (_ready && _canEdit && Event.current.type == EventType.Repaint)
            {
                LightGizmos.Draw(_camera, _store.Lights, _selected, _body);
                if (_mode == ActionMode.None) _gizmo.Draw(_camera, _selected, _gizmoLabel);
            }
            _window = GUILayout.Window(_windowId, _window, DrawWindow, string.Empty, _windowStyle, GUILayout.Width(_window.width));
            if (_mode != ActionMode.None && !MouseOverWindow)
            {
                Vector3 cursor = Input.mousePosition;
                var target = new Rect(cursor.x + 15, Screen.height - cursor.y + 10, 170, 26);
                GUI.Label(target, _mode == ActionMode.Aim
                    ? T("⊕  Aim target", "⊕  Цель луча")
                    : T("⊕  Place point", "⊕  Точка установки"), _body);
            }
        }

        private void DrawWindow(int id)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(T("Dynamic Lights", "Освещение"), _header);
            GUILayout.FlexibleSpace();
            if (GUILayout.Button(IsRu ? "RU" : "EN", _button, GUILayout.Width(36)) && _uiLanguage != null)
            {
                _uiLanguage.Value = IsRu ? "EN" : "RU";
                _cachedVisible = -1;
                _cachedReceived = -2;
            }
            if (GUILayout.Button("×", _button, GUILayout.Width(29))) Close();
            GUILayout.EndHorizontal();
            GUILayout.Space(3);
            DrawRendererStatus();
            GUILayout.Space(6);
            DrawRenderSettings();
            GUILayout.Space(11);
            if (!_ready)
            {
                GUI.DragWindow(new Rect(0, 0, _window.width - 80, 38));
                return;
            }

            if (!_canEdit)
            {
                if (_store.Error != null)
                    GUILayout.Label(_store.Error, _body);
                else
                {
                    int recv = _receivedLights ?? -1;
                    if (recv != _cachedReceived || IsRu != _cachedStatusRu)
                    {
                        _cachedReceived = recv;
                        _cachedReceivedText = recv >= 0
                            ? (IsRu ? $"Источников от мастера — {recv} (управляет ГМ)" : $"Lights synced from GM: {recv} (Controlled by GM)")
                            : T("Waiting for lighting from Game Master.", "Ожидание освещения от мастера.");
                    }
                    GUILayout.Label(_cachedReceivedText, _body);
                }
                GUI.DragWindow(new Rect(0, 0, _window.width - 80, 38));
                return;
            }

            GUILayout.BeginHorizontal();
            if (GUILayout.Button(T("+ Point Light", "+ Точечный"), _mode == ActionMode.Point ? _selectedButton : _button)) Begin(ActionMode.Point);
            if (GUILayout.Button(T("+ Spotlight", "+ Прожектор"), _mode == ActionMode.Spot ? _selectedButton : _button)) Begin(ActionMode.Spot);
            GUILayout.EndHorizontal();
            string hint = _mode switch
            {
                ActionMode.Point or ActionMode.Spot => T("LMB on surface to place light. RMB / Esc to cancel.", "ЛКМ по поверхности, чтобы поставить свет. ПКМ / Esc — отмена."),
                ActionMode.Move => T("LMB on new anchor point. RMB / Esc to cancel.", "ЛКМ по новой точке установки. ПКМ / Esc — отмена."),
                ActionMode.Aim => T("LMB on target point. RMB / Esc to exit aiming.", "ЛКМ по цели прожектора. ПКМ / Esc — выйти из наведения."),
                _ => null
            };
            if (hint != null || _notice != null || _store.Error != null)
                GUILayout.Label(_store.Error ?? _notice ?? hint, _body);

            GUILayout.Space(8);
            if (_store.Lights.Count != 0)
            {
                _listScroll = GUILayout.BeginScrollView(_listScroll, GUILayout.Height(Mathf.Min(134, 31 * _store.Lights.Count + 6)));
                for (int i = 0; i < _store.Lights.Count; ++i)
                {
                    var light = _store.Lights[i];
                    GUILayout.BeginHorizontal();
                    DrawSwatch(light.Color);
                    string label = light.Enabled ? light.Name : light.Name + T(" · off", " · выкл.");
                    if (GUILayout.Button(label, ReferenceEquals(light, _selected) ? _selectedButton : _button))
                    {
                        Select(light);
                        _mode = ActionMode.None;
                    }
                    GUILayout.EndHorizontal();
                }
                GUILayout.EndScrollView();
            }
            else
            {
                GUILayout.Label(T("No lights placed on this board yet.", "На доске пока нет светильников."), _muted);
            }

            if (_selected != null)
            {
                GUILayout.Space(9);
                _editorScroll = GUILayout.BeginScrollView(_editorScroll);
                DrawInspector(_selected);
                GUILayout.EndScrollView();
            }
            GUI.DragWindow(new Rect(0, 0, _window.width - 80, 38));
        }

        private void DrawRenderSettings()
        {
            GUILayout.BeginVertical(_cardStyle);
            GUILayout.BeginHorizontal();
            GUILayout.Label(T("Render mode", "Метод рендера"), _body);
            GUILayout.FlexibleSpace();
            BackendButton(LightingBackend.Custom, T("PCSS Map", "Карта / PCSS"));
            BackendButton(LightingBackend.Native, T("Native", "Нативный"));
            GUILayout.EndHorizontal();
            GUILayout.Space(4);
            if (_lightingBackend.Value == LightingBackend.Custom)
            {
                GUILayout.BeginHorizontal();
                GUILayout.Label(T("Shadow refresh", "Обновление теней"), _body);
                GUILayout.FlexibleSpace();
                SettingButton(_shadowRefreshRate, 30, T("30 Hz", "30 Гц"), 58);
                SettingButton(_shadowRefreshRate, 60, T("60 Hz", "60 Гц"), 58);
                GUILayout.EndHorizontal();
                GUILayout.BeginHorizontal();
                GUILayout.Label(T("Shadow map size", "Размер карты теней"), _body);
                GUILayout.FlexibleSpace();
                SettingButton(_shadowResolution, 256, "256", 46);
                SettingButton(_shadowResolution, 512, "512", 46);
                SettingButton(_shadowResolution, 1024, "1024", 48);
                SettingButton(_shadowResolution, 2048, "2048", 48);
                GUILayout.EndHorizontal();
            }
            else
                GUILayout.Label(T("Shadow quality follows TaleSpire graphics settings.", "Качество теней задаётся настройками TaleSpire."), _muted);
            GUILayout.EndVertical();
        }

        private void BackendButton(LightingBackend backend, string label)
        {
            var style = _lightingBackend.Value == backend ? _selectedButton : _button;
            if (GUILayout.Button(label, style, GUILayout.Width(104)) && _lightingBackend.Value != backend)
                _lightingBackend.Value = backend;
        }

        private void SettingButton(ConfigEntry<int> setting, int value, string label, float width)
        {
            var style = setting.Value == value ? _selectedButton : _button;
            if (GUILayout.Button(label, style, GUILayout.Width(width)) && setting.Value != value)
                setting.Value = value;
        }

        private void DrawInspector(LightEntry light)
        {
            GUILayout.BeginVertical(_cardStyle);
            GUI.changed = false;
            GUILayout.BeginHorizontal();
            GUI.SetNextControlName(NameField);
            light.Name = GUILayout.TextField(light.Name, 48, _field);
            light.Enabled = GUILayout.Toggle(light.Enabled, T("On", "Вкл."), GUILayout.Width(58));
            GUILayout.EndHorizontal();

            bool dataChanged = GUI.changed;
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(T("Focus", "Найти"), _button) && CameraController.HasInstance)
                CameraController.LookAtTarget(light.Position);
            if (GUILayout.Button(T("Move", "Переместить"), _mode == ActionMode.Move ? _selectedButton : _button)) Begin(ActionMode.Move);
            if (light.Kind == LightKind.Spot &&
                GUILayout.Button(T("Aim", "Навести"), _mode == ActionMode.Aim ? _selectedButton : _button)) Begin(ActionMode.Aim);
            GUILayout.EndHorizontal();
            GUILayout.BeginHorizontal();
            GizmoButton(false, T("Move Axes", "Оси перемещения"));
            GizmoButton(true, T("Rotate Rings", "Кольца вращения"));
            GUILayout.EndHorizontal();
            GUI.changed = dataChanged;

            if (_mode == ActionMode.None)
                GUILayout.Label(_gizmo.Rotate
                    ? T("Drag the X, Y, or Z ring on the board.", "Перетащи кольцо X, Y или Z на доске.")
                    : T("Drag the X, Y, or Z arrow on the board.", "Перетащи стрелку X, Y или Z на доске."), _muted);

            light.Height = Slider(T("Height", "Высота"), light.Height, -3f, 16f, "0.00");
            light.Range = Slider(T("Radius", "Радиус"), light.Range, 0.75f, 48f, "0.0");
            light.Intensity = Slider(T("Intensity", "Интенсивность"), light.Intensity, 0f, light.MaxIntensity, "0.0");
            if (light.Kind == LightKind.Point)
                light.Torch = GUILayout.Toggle(light.Torch, T("Torch flicker", "Факел"));
            if (light.Kind == LightKind.Spot)
            {
                light.Angle = Slider(T("Cone angle", "Угол луча"), light.Angle, 12f, 120f, "0°");
                var dir = light.Direction;
                bool vertical = Mathf.Abs(dir.y) > 0.9995f;
                Vector3 horizRef = vertical ? Vector3.ProjectOnPlane(light.Rotation * Vector3.up, Vector3.up) : dir;
                float yaw = horizRef.sqrMagnitude > 0.0001f ? Mathf.Atan2(horizRef.x, horizRef.z) * Mathf.Rad2Deg : 0f;
                float pitch = Mathf.Clamp(-Mathf.Asin(Mathf.Clamp(dir.y, -1f, 1f)) * Mathf.Rad2Deg, -89.9f, 89.9f);
                float newYaw = Slider(T("Yaw", "Поворот"), yaw, -180f, 180f, "0°");
                float newPitch = Slider(T("Pitch", "Наклон"), pitch, -89.9f, 89.9f, "0°");
                if (Mathf.Abs(newPitch - pitch) > 0.005f || (!vertical && Mathf.Abs(newYaw - yaw) > 0.01f))
                    light.Aim(Quaternion.Euler(newPitch, newYaw, 0f) * Vector3.forward);
                else if (vertical && Mathf.Abs(newYaw - yaw) > 0.01f)
                    light.SetRotation(Quaternion.AngleAxis(newYaw - yaw, Vector3.up) * light.Rotation);
            }

            GUILayout.Space(5);
            GUILayout.Label(T("Color", "Цвет"), _body);
            var color = light.Color;
            light.Color = new Color(Slider("R", color.r, 0f, 1f, "0.00"), Slider("G", color.g, 0f, 1f, "0.00"),
                Slider("B", color.b, 0f, 1f, "0.00"));
            if (light.Color != color) _hex = ColorUtility.ToHtmlStringRGB(light.Color);
            dataChanged = GUI.changed;
            GUILayout.BeginHorizontal();
            DrawSwatch(light.Color);
            GUI.SetNextControlName(ColorField);
            _hex = GUILayout.TextField(_hex, 7, _field);
            if (GUILayout.Button(T("Apply HEX", "Задать HEX"), _button, GUILayout.Width(106)))
            {
                if (ColorUtility.TryParseHtmlString(_hex.StartsWith("#") ? _hex : "#" + _hex, out Color parsed))
                {
                    if (light.Color != parsed)
                    {
                        light.Color = parsed;
                        dataChanged = true;
                    }
                    _notice = null;
                }
                else
                    _notice = T("Color must be in RRGGBB format.", "Цвет должен быть в формате RRGGBB.");
            }
            GUILayout.EndHorizontal();
            GUI.changed = dataChanged;

            GUILayout.Space(5);
            bool castsShadows = light.Shadows != ShadowMode.Off;
            bool cast = GUILayout.Toggle(castsShadows, T("Casts shadows", "Отбрасывает тени"));
            if (cast != castsShadows) light.SetShadowCasting(cast);
            if (cast)
            {
                bool native = _lightingBackend.Value == LightingBackend.Native;
                GUILayout.BeginHorizontal();
                ShadowButton(light, ShadowMode.Hard, native ? T("Hard", "Жёсткие") : T("Sharp Map", "Карта"));
                ShadowButton(light, ShadowMode.Pcss, native ? T("Soft", "Мягкие") : "PCSS");
                GUILayout.EndHorizontal();
                if (!native && light.Shadows == ShadowMode.Pcss)
                    light.EmitterRadius = Slider(T("Softness", "Размер источника"), light.EmitterRadius, 0.03f, 0.9f, "0.00");
            }

            dataChanged = GUI.changed;
            GUILayout.Space(8);
            if (_confirmRemove)
            {
                GUILayout.BeginHorizontal();
                if (GUILayout.Button(T("Delete Light", "Удалить светильник"), _button))
                {
                    _store.Remove(light);
                    Select(null);
                    _mode = ActionMode.None;
                    GUILayout.EndHorizontal();
                    GUILayout.EndVertical();
                    return;
                }
                if (GUILayout.Button(T("Cancel", "Отмена"), _button)) _confirmRemove = false;
                GUILayout.EndHorizontal();
            }
            else if (GUILayout.Button(T("Delete...", "Удалить…"), _button))
                _confirmRemove = true;

            if (dataChanged && _selected == light)
                _store.Changed();
            string focused = GUI.GetNameOfFocusedControl();
            _editingText = focused == NameField || focused == ColorField;
            GUILayout.EndVertical();
        }

        private void ShadowButton(LightEntry light, ShadowMode mode, string label)
        {
            bool changed = GUI.changed;
            if (GUILayout.Button(label, light.Shadows == mode ? _selectedButton : _button) && light.Shadows != mode)
            {
                light.SetShadowMode(mode);
                changed = true;
            }
            GUI.changed = changed;
        }

        private void GizmoButton(bool rotate, string label)
        {
            bool changed = GUI.changed;
            if (GUILayout.Button(label, _mode == ActionMode.None && _gizmo.Rotate == rotate ? _selectedButton : _button))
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
            GUI.changed = changed;
        }

        private float Slider(string label, float value, float min, float max, string format)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(label, _body, GUILayout.Width(119));
            float result = GUILayout.HorizontalSlider(value, min, max);
            GUILayout.Label(result.ToString(format), _muted, GUILayout.Width(37));
            GUILayout.EndHorizontal();
            return result;
        }

        private void Select(LightEntry light)
        {
            _selected = light;
            _editorScroll = Vector2.zero;
            _confirmRemove = false;
            _hex = light == null ? string.Empty : ColorUtility.ToHtmlStringRGB(light.Color);
        }

        private static void DrawSwatch(Color color)
        {
            Rect rect = GUILayoutUtility.GetRect(17, 17, GUILayout.Width(17), GUILayout.Height(17));
            var old = GUI.color;
            GUI.color = color;
            GUI.DrawTexture(rect, Texture2D.whiteTexture);
            GUI.color = old;
        }

        private void SetupStyles()
        {
            if (_windowStyle != null) return;
            _font = Font.CreateDynamicFontFromOSFont(new[] { "Segoe UI", "Arial" }, 13);
            _panel = Texture(new Color32(19, 25, 35, 252));
            _card = Texture(new Color32(29, 38, 51, 255));
            _accent = Texture(new Color32(47, 99, 146, 255));
            _hover = Texture(new Color32(43, 56, 74, 255));
            _windowStyle = new GUIStyle(GUI.skin.window) { normal = { background = _panel }, onNormal = { background = _panel },
                padding = new RectOffset(14, 14, 12, 12) };
            _header = new GUIStyle(GUI.skin.label) { font = _font, fontSize = 20, fontStyle = FontStyle.Bold };
            _shadowCount = new GUIStyle(_header) { fontSize = 27, alignment = TextAnchor.MiddleCenter,
                normal = { textColor = new Color32(111, 221, 209, 255) }, stretchWidth = false };
            _body = new GUIStyle(GUI.skin.label) { font = _font, wordWrap = true };
            _gizmoLabel = new GUIStyle(_body) { alignment = TextAnchor.MiddleCenter, fontStyle = FontStyle.Bold };
            _muted = new GUIStyle(_body) { fontSize = 12, normal = { textColor = new Color32(177, 194, 214, 255) } };
            _button = new GUIStyle(GUI.skin.button) { font = _font, fixedHeight = 27,
                normal = { background = _card }, hover = { background = _hover }, active = { background = _accent } };
            _selectedButton = new GUIStyle(_button) { normal = { background = _accent } };
            _field = new GUIStyle(GUI.skin.textField) { font = _font, fixedHeight = 26 };
            _cardStyle = new GUIStyle { normal = { background = _card }, padding = new RectOffset(10, 10, 9, 9) };
        }

        private static Texture2D Texture(Color color)
        {
            var tex = new Texture2D(1, 1, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
            tex.SetPixel(0, 0, color);
            tex.Apply(false, true);
            return tex;
        }

        public void Dispose()
        {
            Close();
            if (_toolObject != null) UnityEngine.Object.Destroy(_toolObject);
            if (_font != null) UnityEngine.Object.Destroy(_font);
            if (_panel != null) UnityEngine.Object.Destroy(_panel);
            if (_card != null) UnityEngine.Object.Destroy(_card);
            if (_accent != null) UnityEngine.Object.Destroy(_accent);
            if (_hover != null) UnityEngine.Object.Destroy(_hover);
        }
    }
}
