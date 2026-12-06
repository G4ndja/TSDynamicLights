using System;
using System.Reflection;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;

namespace TSDynamicLights
{
    internal sealed class MenuDeleteBinding : IDisposable
    {
        private static ConfigEntry<KeyCode> _menuKey;
        private static Func<bool> _suppressEscape;
        private readonly Harmony _harmony = new Harmony(Plugin.PluginGuid + ".input");
        private MethodInfo _gameHandler;
        private MethodInfo _escapeHandler;

        public bool Ready => _gameHandler != null;

        public MenuDeleteBinding(ConfigEntry<KeyCode> menuKey, Func<bool> suppressEscape, ManualLogSource log)
        {
            _menuKey = menuKey;
            _suppressEscape = suppressEscape;
            try
            {
                var handler = AccessTools.Method(typeof(ControllerManager.ActionEvent), "Performed",
                    new[] { typeof(InputAction.CallbackContext) });
                if (handler == null) throw new MissingMethodException("TaleSpire's board input handler was not found.");
                _harmony.Patch(handler, prefix: new HarmonyMethod(typeof(MenuDeleteBinding), nameof(AllowGameAction)));
                _gameHandler = handler;
            }
            catch (Exception ex)
            {
                log.LogWarning($"Delete cannot be reserved for the light menu: {ex.Message}");
            }

            try
            {
                var escapeHandler = AccessTools.Method(typeof(BoardToolManager), "ControllerManager_OnEscapePress");
                if (escapeHandler != null)
                {
                    _harmony.Patch(escapeHandler, prefix: new HarmonyMethod(typeof(MenuDeleteBinding), nameof(AllowEscapeMenu)));
                    _escapeHandler = escapeHandler;
                }
            }
            catch (Exception ex)
            {
                log.LogWarning($"Escape suppression hook unavailable: {ex.Message}");
            }
        }

        // The shortcut shares a key with the game's Delete action. Scope the interception
        // to that action and its physical Delete binding so rebindings remain functional.
        private static bool AllowGameAction(ControllerManager.ActionEvent __instance, InputAction.CallbackContext context)
        {
            if (_menuKey?.Value != KeyCode.Delete || __instance != ControllerManager.ToolControls.Delete)
                return true;
            return !(context.control is KeyControl key && key.keyCode == Key.Delete);
        }

        // Prevent TaleSpire's exit menu from opening on the same Esc press that closes the light window
        // (e.g. for players or when the asset drawer prevents claiming LightPlacementTool),
        // without blocking Esc when TaleSpire's own main menu or settings overlay is already open.
        private static bool AllowEscapeMenu()
        {
            try
            {
                if (GUIManager.HasInstance && GUIManager.MainMenuIsOpen) return true;
                if (GameSettings.IsOpen) return true;
            }
            catch { }
            return _suppressEscape?.Invoke() != true;
        }

        public void Dispose()
        {
            _menuKey = null;
            _suppressEscape = null;
            if (_gameHandler != null) _harmony.Unpatch(_gameHandler, HarmonyPatchType.Prefix, _harmony.Id);
            if (_escapeHandler != null) _harmony.Unpatch(_escapeHandler, HarmonyPatchType.Prefix, _harmony.Id);
        }
    }
}
