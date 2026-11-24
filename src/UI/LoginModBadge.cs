using System;
using BepInEx.Logging;
using TMPro;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace TSDynamicLights
{
    internal sealed class LoginModBadge : IDisposable
    {
        private const string LoginScene = "Login";
        private const string Header = "Installed Mods:";
        private const string HeaderSuffix = "\n\n" + Header;

        private readonly string _entry;
        private readonly ManualLogSource _log;
        private TMP_Text _target;
        private bool _addedHeader;

        public LoginModBadge(string name, string version, ManualLogSource log)
        {
            _entry = $"\n<indent=5%>{name} - {version}</indent>";
            _log = log;
            SceneManager.sceneLoaded += OnSceneLoaded;
            SceneManager.sceneUnloaded += OnSceneUnloaded;
            Apply(SceneManager.GetActiveScene());
        }

        private void OnSceneLoaded(Scene scene, LoadSceneMode mode) => Apply(scene);

        private void OnSceneUnloaded(Scene scene)
        {
            if (scene.name != LoginScene) return;
            _target = null;
            _addedHeader = false;
        }

        private void Apply(Scene scene)
        {
            if (scene.name != LoginScene) return;
            try
            {
                foreach (TMP_Text label in Object.FindObjectsOfType<TMP_Text>(true))
                {
                    if (label == null || label.name != "Copyright Text" || label.gameObject.scene != scene) continue;
                    string text = label.text ?? string.Empty;
                    if (text.IndexOf(_entry, StringComparison.Ordinal) >= 0) return;
                    _target = label;
                    _addedHeader = text.IndexOf(Header, StringComparison.OrdinalIgnoreCase) < 0;
                    label.text = text + (_addedHeader ? HeaderSuffix : string.Empty) + _entry;
                    return;
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning($"Could not add the login screen mod entry: {ex.Message}");
            }
        }

        public void Dispose()
        {
            SceneManager.sceneLoaded -= OnSceneLoaded;
            SceneManager.sceneUnloaded -= OnSceneUnloaded;
            if (_target == null) return;

            string text = _target.text ?? string.Empty;
            int start = text.IndexOf(_entry, StringComparison.Ordinal);
            if (start >= 0)
            {
                text = text.Remove(start, _entry.Length);
                if (_addedHeader && text.EndsWith(HeaderSuffix, StringComparison.Ordinal))
                    text = text.Substring(0, text.Length - HeaderSuffix.Length);
                _target.text = text;
            }
            _target = null;
            _addedHeader = false;
        }
    }
}
