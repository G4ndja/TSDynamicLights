using System;
using System.IO;
using BepInEx;
using BepInEx.Configuration;
using TSDynamicLights.Net;
using TSDynamicLights.Rendering;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using TMPro;

namespace TSDynamicLights
{
    [BepInPlugin(PluginGuid, PluginName, Version)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.akmen.talespire.dynamiclights";
        public const string PluginName = "TSDynamicLights";
        public const string Version = "0.1.11";
        private ConfigEntry<KeyCode> _menuKey;
        private ConfigEntry<int> _shadowRefreshRate;
        private BoardLightStore _store;
        private LightEditor _editor;
        private LightRenderer _renderer;
        private ShadowCache _shadows;
        private LightSyncSession _lightSession;
        private LightPhotonSync _lightSync;
        private LoginModBadge _loginBadge;
        private MenuDeleteBinding _deleteBinding;
        private AssetBundle _bundle;
        private Guid _boardId;

        private void Awake()
        {
            _menuKey = Config.Bind("Управление", "MenuKey", KeyCode.Delete, "Открыть окно источников света.");
            _deleteBinding = new MenuDeleteBinding(_menuKey, Logger);
            var resolution = Config.Bind("Тени", "Resolution", 512, new ConfigDescription(
                "Разрешение грани карты теней.", new AcceptableValueList<int>(256, 512, 1024)));
            _shadowRefreshRate = Config.Bind("Тени", "ShadowRefreshRate", 30, new ConfigDescription(
                "Локальная частота обновления движущихся теней.", new AcceptableValueList<int>(30, 60)));
            var shadowDistance = Config.Bind("DistanceLOD", "ShadowDistance", 64f, new ConfigDescription(
                "Расстояние от камеры до границы радиуса источника, после которого тени отключаются.",
                new AcceptableValueRange<float>(4f, 256f)));
            var lightDistance = Config.Bind("DistanceLOD", "LightDistance", 120f, new ConfigDescription(
                "Расстояние от камеры до границы радиуса источника, после которого свет отключается.",
                new AcceptableValueRange<float>(8f, 512f)));
            _store = new BoardLightStore(Path.Combine(Paths.ConfigPath, "TSDynamicLights", "boards"), Logger);
            _lightSession = new LightSyncSession(_store, Logger);
            _lightSync = new LightPhotonSync(_lightSession, Logger);
            _editor = new LightEditor(_store, _shadowRefreshRate, Logger);
            _shadows = new ShadowCache(resolution.Value, Logger);
            _loginBadge = new LoginModBadge(PluginName, Version, Logger);
            try
            {
                using var stream = GetType().Assembly.GetManifestResourceStream("TSDynamicLights.assets.bundles.tsdynamiclights_shaders.bundle");
                if (stream == null) throw new InvalidDataException("Embedded lighting shaders missing.");
                _bundle = AssetBundle.LoadFromStream(stream);
                var shader = _bundle?.LoadAsset<Shader>("Assets/Shaders/DynamicLights.shader");
                if (shader == null || !shader.isSupported) throw new InvalidDataException("Deferred lighting shader unavailable.");
                _renderer = new LightRenderer(shader, shadowDistance.Value, lightDistance.Value);
                Logger.LogInfo($"TSDynamicLights {Version} initialized. Open with {_menuKey.Value}.");
            }
            catch (Exception ex)
            {
                Logger.LogError($"Dynamic Lights initialization: {ex.Message}");
            }
        }

        private void LateUpdate()
        {
            if (!_editor.DraggingGizmo) _store.Tick();
            bool ready = BoardSessionManager.InBoard && BoardSessionManager.CurrentBoardInfo.IsValid &&
                BoardSessionManager.BoardPresentation != null && CameraController.HasInstance;
            Guid current = ready ? (Guid)BoardSessionManager.CurrentBoardInfo.Id.Value : Guid.Empty;
            bool boardAvailable = true;
            if (_boardId != current)
            {
                _editor.OnBoardChanged();
                _shadows.UseBoard(null);
                if (_store.SwitchBoard(current)) _boardId = current;
                else boardAvailable = false;
            }

            Camera camera = ready && boardAvailable ? CameraController.GetCamera() : null;
            _lightSync.Tick(camera != null ? current : Guid.Empty, Time.unscaledTime, _editor.DraggingGizmo);
            bool canEdit = camera != null && LocalClient.HasInstance && LocalClient.IsInGmMode && !_lightSession.Following;
            _editor.SetEditingAccess(canEdit, _lightSession.Remote?.Count);
            KeyCode menuKey = _menuKey.Value;
            if (Input.GetKeyDown(menuKey) && !IsTextInputFocused() &&
                (menuKey != KeyCode.Delete || (_deleteBinding.Ready && !_editor.EditingText)))
                _editor.Toggle(camera != null);

            _editor.SetBoardAvailable(camera != null);
            _shadows.UseBoard(camera != null ? BoardSessionManager.BoardPresentation : null);
            _shadows.SetRefreshRate(_shadowRefreshRate.Value);
            _renderer?.Render(camera, canEdit ? _store.Lights : _lightSession.Remote, _shadows);
            _editor.RendererStatus(camera, _renderer, _shadows);
        }

        private static bool IsTextInputFocused()
        {
            var selected = EventSystem.current?.currentSelectedGameObject;
            return selected != null && (selected.GetComponent<InputField>()?.isFocused == true ||
                selected.GetComponent<TMP_InputField>()?.isFocused == true);
        }

        private void OnGUI() => _editor?.Draw();

        private void OnApplicationFocus(bool focus)
        {
            if (!focus) _editor?.OnFocusLost();
        }

        private void OnDestroy()
        {
            _editor?.Dispose();
            _deleteBinding?.Dispose();
            _loginBadge?.Dispose();
            _lightSync?.Dispose();
            _store?.Flush();
            _renderer?.Dispose();
            _shadows?.Dispose();
            if (_bundle != null) _bundle.Unload(true);
        }
    }
}
