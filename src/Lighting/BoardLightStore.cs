using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security;
using BepInEx.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using UnityEngine;

namespace TSDynamicLights
{
    internal sealed class BoardLightStore
    {
        [Serializable]
        private sealed class Document
        {
            [JsonProperty(Required = Required.Always)]
            public List<LightEntry> Lights = new List<LightEntry>();
        }

        private sealed class LightContractResolver : DefaultContractResolver
        {
            protected override IList<JsonProperty> CreateProperties(Type type, MemberSerialization serialization)
            {
                if (type != typeof(Vector3) && type != typeof(Color))
                    return base.CreateProperties(type, serialization);

                var properties = new List<JsonProperty>(4);
                foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public))
                    properties.Add(CreateProperty(field, MemberSerialization.OptOut));
                return properties;
            }
        }

        private static readonly JsonSerializerSettings Serializer = new JsonSerializerSettings
        {
            ContractResolver = new LightContractResolver(),
            CheckAdditionalContent = true,
            MaxDepth = 16,
            Formatting = Formatting.Indented
        };

        private readonly string _directory;
        private readonly ManualLogSource _log;
        private Guid _board;
        private string _path;
        private bool _dirty;
        private bool _loadFailed;
        private float _saveAt;
        private Document _document = new Document();

        public IReadOnlyList<LightEntry> Lights => _document.Lights;
        public bool Ready => _path != null;
        public bool CanEdit => _path != null && !_loadFailed;
        public bool HasSavedFile { get; private set; }
        public string Error { get; private set; }
        public ulong Revision { get; private set; }

        public BoardLightStore(string directory, ManualLogSource log)
        {
            _directory = directory;
            _log = log;
        }

        public bool SwitchBoard(Guid id)
        {
            if (id == _board) return true;
            // Keep the old document alive on write failure. Tick retries after the
            // backoff, and Plugin keeps the old lights off the destination board.
            if (_dirty && ((Error != null && Time.unscaledTime < _saveAt) || !Flush()))
                return false;

            string path = id == Guid.Empty ? null : Path.Combine(_directory, id.ToString("N") + ".json");
            _board = id;
            _path = path;
            _document = new Document();
            _dirty = false;
            _loadFailed = false;
            HasSavedFile = false;
            Error = null;
            if (path == null) return true;

            HasSavedFile = true;
            try
            {
                var document = JsonConvert.DeserializeObject<Document>(File.ReadAllText(path), Serializer);
                if (document?.Lights == null) throw new InvalidDataException("Missing lights list.");
                Normalize(document.Lights);
                _document = document;
                return true;
            }
            catch (Exception ex) when (IsIoOrFormatError(ex))
            {
                if (ex is FileNotFoundException || ex is DirectoryNotFoundException)
                {
                    HasSavedFile = false;
                    return true;
                }
                // Keep _path bound in read-only error state so we neither re-log every frame
                // nor risk overwriting the unreadable/corrupted file on disk.
                _loadFailed = true;
                Error = "Could not read lights for this board (file protected from overwrite).";
                _log.LogWarning($"Lights: {path}: {ex.Message}");
                return true;
            }
        }

        public LightEntry Add(LightKind kind, Vector3 anchor)
        {
            if (!CanEdit) return null;
            var light = new LightEntry
            {
                Kind = kind,
                Anchor = anchor,
                Height = kind == LightKind.Spot ? 3f : 1.25f,
                Intensity = kind == LightKind.Spot ? 12f : 5f,
                Range = kind == LightKind.Spot ? 15f : 10f
            };
            light.Normalize();
            _document.Lights.Add(light);
            Changed();
            return light;
        }

        public void Remove(LightEntry light)
        {
            if (!CanEdit) return;
            if (_document.Lights.Remove(light)) Changed();
        }

        public void Changed()
        {
            if (!CanEdit) return;
            ++Revision;
            _dirty = true;
            _saveAt = Time.unscaledTime + 0.45f;
        }

        internal string EncodeSnapshot() => JsonConvert.SerializeObject(_document.Lights, Formatting.None, Serializer);

        internal static List<LightEntry> DecodeSnapshot(string json)
        {
            var lights = JsonConvert.DeserializeObject<List<LightEntry>>(json, Serializer)
                ?? throw new InvalidDataException("Missing lights list.");
            Normalize(lights);
            return lights;
        }

        internal void Adopt(IReadOnlyList<LightEntry> lights)
        {
            if (!CanEdit || lights == null) return;
            var cloned = new List<LightEntry>(lights.Count);
            foreach (var light in lights)
                if (light != null) cloned.Add(light.Clone());
            Normalize(cloned);
            _document = new Document { Lights = cloned };
            Changed();
        }

        private static void Normalize(List<LightEntry> lights)
        {
            lights.RemoveAll(light => light == null);
            var ids = new HashSet<string>();
            foreach (var light in lights)
            {
                light.Normalize();
                while (!ids.Add(light.Id)) light.Id = Guid.NewGuid().ToString("N");
            }
        }

        public void Tick()
        {
            if (_dirty && Time.unscaledTime >= _saveAt) Flush();
        }

        public bool Flush()
        {
            if (!_dirty || _path == null || _loadFailed) return true;
            try
            {
                Directory.CreateDirectory(_directory);
                string temporary = _path + ".tmp";
                File.WriteAllText(temporary, JsonConvert.SerializeObject(_document, Serializer));
                if (HasSavedFile && File.Exists(_path)) File.Replace(temporary, _path, null);
                else File.Move(temporary, _path);
                _dirty = false;
                HasSavedFile = true;
                Error = null;
                return true;
            }
            catch (Exception ex) when (IsIoOrFormatError(ex))
            {
                _saveAt = Time.unscaledTime + 5f;
                Error = "Lights file could not be saved yet.";
                _log.LogWarning($"Could not save lights: {ex.Message}");
                return false;
            }
        }

        private static bool IsIoOrFormatError(Exception ex) =>
            ex is IOException || ex is InvalidDataException || ex is JsonException || ex is UnauthorizedAccessException ||
            ex is NotSupportedException || ex is ArgumentException || ex is FormatException ||
            ex is SecurityException;
    }
}
