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
        private readonly Harmony _harmony = new Harmony(Plugin.PluginGuid + ".delete");
        private MethodInfo _gameHandler;

        public bool Ready => _gameHandler != null;

        public MenuDeleteBinding(ConfigEntry<KeyCode> menuKey, ManualLogSource log)
        {
            try
            {
                var handler = AccessTools.Method(typeof(ControllerManager.ActionEvent), "Performed",
                    new[] { typeof(InputAction.CallbackContext) });
                if (handler == null) throw new MissingMethodException("TaleSpire's board input handler was not found.");
                _harmony.Patch(handler, prefix: new HarmonyMethod(typeof(MenuDeleteBinding), nameof(AllowGameAction)));
                _gameHandler = handler;
                _menuKey = menuKey;
            }
            catch (Exception ex)
            {
                log.LogWarning($"Delete cannot be reserved for the light menu: {ex.Message}");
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

        public void Dispose()
        {
            _menuKey = null;
            if (_gameHandler != null) _harmony.Unpatch(_gameHandler, HarmonyPatchType.Prefix, _harmony.Id);
        }
    }
}
