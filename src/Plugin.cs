using System;
using System.IO;
using BepInEx;
using BepInEx.Configuration;
using TaleSpire.Ui;
using TSDynamicLights.Net;
using TSDynamicLights.Rendering;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using TMPro;

namespace TSDynamicLights
{
    [BepInPlugin(PluginGuid, PluginName, Version)]
    [DefaultExecutionOrder(1000)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.akmen.talespire.dynamiclights";
        public const string PluginName = "TSDynamicLights";
        public const string Version = "0.2.6";
        private ConfigEntry<KeyCode> _menuKey;
        private ConfigEntry<string> _uiLanguage;
        private ConfigEntry<float> _windowX;
        private ConfigEntry<float> _windowY;
        private ConfigEntry<int> _shadowRefreshRate;
        private ConfigEntry<int> _shadowResolution;
        private ConfigEntry<LightingBackend> _lightingBackend;
        private ConfigEntry<float> _shadowDistance;
        private ConfigEntry<float> _lightDistance;
        private LightingBackend? _activeBackend;
        private BoardLightStore _store;
        private LightEditor _editor;
        private LightRenderer _renderer;
        private NativeLightRenderer _nativeRenderer;
        private ShadowCache _shadows;
        private LightSyncSession _lightSession;
        private LightPhotonSync _lightSync;
        private LoginModBadge _loginBadge;
        private MenuDeleteBinding _deleteBinding;
        private AssetBundle _bundle;
        private Guid _boardId;
        private Guid _requestedBoard;
        private float _retryCustomAt;

        private void Awake()
        {
            useGUILayout = false;
            try { AppStateManager.UsingCodeInjection = true; }
            catch (Exception ex) { Logger.LogWarning($"Could not set UsingCodeInjection flag: {ex.Message}"); }

            _menuKey = Config.Bind("Управление", "MenuKey", KeyCode.Delete, "Hotkey to open or close the Dynamic Lights window.");
            _uiLanguage = Config.Bind("General", "Language", "EN", new ConfigDescription(
                "In-game UI language (EN or RU).", new AcceptableValueList<string>("EN", "RU")));
            _windowX = Config.Bind("UI", "WindowX", -1f, "Saved window X position (-1 = default left-center).");
            _windowY = Config.Bind("UI", "WindowY", -1f, "Saved window Y position (-1 = default left-center).");
            _lightingBackend = Config.Bind("Рендер", "LightingBackend", LightingBackend.Custom,
                "Local lighting render backend: Custom (PCSS shadow maps) or Native (TaleSpire / Unity lights).");
            if (_lightingBackend.Value is not (LightingBackend.Custom or LightingBackend.Native))
                _lightingBackend.Value = LightingBackend.Custom;
            _shadowResolution = Config.Bind("Тени", "Resolution", 512, new ConfigDescription(
                "Shadow cubemap face resolution in Custom / PCSS mode.", new AcceptableValueList<int>(256, 512, 1024, 2048)));
            _shadowRefreshRate = Config.Bind("Тени", "ShadowRefreshRate", 30, new ConfigDescription(
                "Local shadow refresh rate for flickering torches and moving miniatures (Hz).", new AcceptableValueList<int>(30, 60)));
            _shadowDistance = Config.Bind("DistanceLOD", "ShadowDistance", 64f, new ConfigDescription(
                "Distance from the camera to the light radius boundary beyond which shadows fade out.",
                new AcceptableValueRange<float>(4f, 256f)));
            _lightDistance = Config.Bind("DistanceLOD", "LightDistance", 120f, new ConfigDescription(
                "Distance from the camera to the light radius boundary beyond which lights fade out.",
                new AcceptableValueRange<float>(8f, 512f)));

            _store = new BoardLightStore(Path.Combine(Paths.ConfigPath, "TSDynamicLights", "boards"), Logger);
            _lightSession = new LightSyncSession(_store, Logger);
            _lightSync = new LightPhotonSync(_lightSession, Logger);
            _editor = new LightEditor(_store, _lightingBackend, _shadowRefreshRate, _shadowResolution,
                _uiLanguage, _windowX, _windowY, Logger);
            _nativeRenderer = new NativeLightRenderer(() => _shadowDistance.Value, () => _lightDistance.Value);
            _loginBadge = new LoginModBadge(PluginName, Version, Logger);
            ValidateDistance(_shadowDistance);
            ValidateDistance(_lightDistance);
            Logger.LogInfo($"{PluginName} {Version} initialized. Open with {_menuKey.Value}.");
        }

        private static void ValidateDistance(ConfigEntry<float> setting)
        {
            if (!float.IsFinite(setting.Value)) setting.Value = (float)setting.DefaultValue;
        }

        private void OnEnable()
        {
            if (_menuKey != null)
                _deleteBinding ??= new MenuDeleteBinding(_menuKey, () => _editor?.SuppressEscape == true, Logger);
        }

        private void SetLightingBackend(LightingBackend backend)
        {
            if (_activeBackend == backend) return;
            if (backend == LightingBackend.Native)
            {
                ReleaseCustomRenderer();
                _activeBackend = LightingBackend.Native;
                _retryCustomAt = 0f;
                Logger.LogInfo("Lighting backend: Native");
                return;
            }
            if (Time.unscaledTime < _retryCustomAt) return;
            try
            {
                using var stream = GetType().Assembly.GetManifestResourceStream("TSDynamicLights.assets.bundles.tsdynamiclights_shaders.bundle");
                if (stream == null) throw new InvalidDataException("Embedded lighting shaders missing.");
                // The resource stream is disposed at the end of this block. Unity
                // may access LoadFromStream data for the entire bundle lifetime.
                var bytes = new byte[checked((int)stream.Length)];
                for (int offset = 0; offset < bytes.Length;)
                {
                    int read = stream.Read(bytes, offset, bytes.Length - offset);
                    if (read == 0) throw new EndOfStreamException();
                    offset += read;
                }
                _bundle = AssetBundle.LoadFromMemory(bytes);
                var shader = _bundle?.LoadAsset<Shader>("Assets/Shaders/DynamicLights.shader");
                if (shader == null || !shader.isSupported || shader.passCount < 4) throw new InvalidDataException("Deferred lighting shader unavailable.");
                var cullCompute = _bundle?.LoadAsset<ComputeShader>("Assets/Shaders/DynamicLightsCull.compute");
                if (cullCompute == null)
                    Logger.LogWarning("Custom board culling compute shader not found in bundle; falling back to TaleSpire culler.");
                _renderer = new LightRenderer(shader, () => _shadowDistance.Value, () => _lightDistance.Value);
                _shadows = new ShadowCache(_shadowResolution.Value, shader, cullCompute, Logger);
                _activeBackend = LightingBackend.Custom;
                _nativeRenderer.Clear();
                _retryCustomAt = 0f;
                Logger.LogInfo("Lighting backend: Custom");
            }
            catch (Exception ex)
            {
                ReleaseCustomRenderer();
                _activeBackend = LightingBackend.Native;
                if (_retryCustomAt == 0f) Logger.LogWarning($"Using Native until custom lighting recovers: {ex.Message}");
                _retryCustomAt = Time.unscaledTime + 30f;
            }
        }

        private void ReleaseCustomRenderer()
        {
            _renderer?.Dispose();
            _renderer = null;
            _shadows?.Dispose();
            _shadows = null;
            if (_bundle != null) _bundle.Unload(true);
            _bundle = null;
        }

        private void LateUpdate()
        {
            if (_store == null) return;
            if (!_editor.DraggingGizmo) _store.Tick();
            bool ready = BoardSessionManager.HasInstance && BoardSessionManager.InBoard &&
                BoardSessionManager.CurrentBoardInfo.IsValid &&
                BoardSessionManager.BoardPresentation != null && CameraController.HasInstance;
            Guid current = ready ? (Guid)BoardSessionManager.CurrentBoardInfo.Id.Value : Guid.Empty;
            bool boardAvailable = true;
            if (_requestedBoard != current)
            {
                _requestedBoard = current;
                _editor.OnBoardChanged();
                _shadows?.UseBoard(null);
                _nativeRenderer.Clear();
            }
            if (_boardId != current)
            {
                if (_store.SwitchBoard(current)) _boardId = current;
                else boardAvailable = false;
            }

            Camera camera = ready && boardAvailable ? CameraController.GetCamera() : null;
            _lightSync.Tick(camera != null ? current : Guid.Empty, Time.unscaledTime, _editor.DraggingGizmo);
            bool canEdit = camera != null && _store.CanEdit && LocalClient.HasInstance && LocalClient.IsInGmMode && !_lightSession.Following;
            _editor.SetEditingAccess(canEdit, _lightSession.Remote?.Count);
            KeyCode menuKey = _menuKey.Value;
            if (Input.GetKeyDown(menuKey) && !_editor.EditingText && !IsTextInputFocused() &&
                (menuKey != KeyCode.Delete || _deleteBinding?.Ready == true))
                _editor.Toggle(camera != null);

            _editor.SetBoardAvailable(camera != null);
            _editor.SyncBlocker();
            useGUILayout = _editor.IsOpen;
            var lights = canEdit ? _store.Lights : _lightSession.Remote;
            bool customRequested = _lightingBackend.Value == LightingBackend.Custom;
            bool compatible = camera != null && camera.actualRenderingPath == RenderingPath.DeferredShading &&
                SystemInfo.supportsComputeShaders && SystemInfo.supportsInstancing;
            // A missing camera during transitions must not trigger a bundle reload.
            if (camera != null)
                SetLightingBackend(customRequested && compatible ? LightingBackend.Custom : LightingBackend.Native);
            if (_activeBackend == LightingBackend.Native)
                _nativeRenderer.Render(camera, lights);
            else if (_renderer != null)
            {
                _shadows.UseBoard(camera != null ? BoardSessionManager.BoardPresentation : null);
                _shadows.SetResolution(_shadowResolution.Value);
                _shadows.SetRefreshRate(_shadowRefreshRate.Value);
                _renderer.Render(camera, lights, _shadows);
            }
            _editor.RendererStatus(camera, _renderer, _shadows, _nativeRenderer,
                _activeBackend == LightingBackend.Native);
        }

        private static bool IsTextInputFocused()
        {
            if (InputFieldManager.IsInputFieldActive()) return true;
            var selected = EventSystem.current?.currentSelectedGameObject;
            return selected != null && (selected.GetComponent<InputField>()?.isFocused == true ||
                selected.GetComponent<TMP_InputField>()?.isFocused == true);
        }

        private void OnGUI()
        {
            if (_editor != null && _editor.IsOpen)
                _editor.Draw();
        }

        private void OnApplicationFocus(bool focus)
        {
            if (!focus) _editor?.OnFocusLost();
        }

        private void OnDisable()
        {
            try { _editor?.Close(); } catch (Exception ex) { Logger.LogWarning(ex.Message); }
            try { _store?.Flush(); } catch (Exception ex) { Logger.LogWarning(ex.Message); }
            try { _lightSync?.Dispose(); } catch (Exception ex) { Logger.LogWarning(ex.Message); }
            try { _deleteBinding?.Dispose(); } catch (Exception ex) { Logger.LogWarning(ex.Message); }
            _deleteBinding = null;
            useGUILayout = false;
            _retryCustomAt = 0f;
            try { _nativeRenderer?.Clear(); } catch { }
            try { ReleaseCustomRenderer(); } catch { }
            _activeBackend = null;
        }

        private void OnDestroy()
        {
            // Flush unsaved board lights first so shutdown exceptions in UI/scene teardown cannot lose edits.
            try { _store?.Flush(); } catch (Exception ex) { Logger.LogWarning($"Flush on destroy failed: {ex.Message}"); }
            try { _lightSync?.Dispose(); } catch { }
            try { _editor?.Dispose(); } catch { }
            try { _deleteBinding?.Dispose(); } catch { }
            try { _loginBadge?.Dispose(); } catch { }
        }
    }
}
