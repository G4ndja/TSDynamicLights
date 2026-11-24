using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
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
            Formatting = Formatting.Indented
        };

        private readonly string _directory;
        private readonly ManualLogSource _log;
        private string _path;
        private bool _dirty;
        private float _saveAt;
        private Document _document = new Document();

        public IReadOnlyList<LightEntry> Lights => _document.Lights;
        public bool Ready => _path != null;
        public string Error { get; private set; }
        public ulong Revision { get; private set; }

        public BoardLightStore(string directory, ManualLogSource log)
        {
            _directory = directory;
            _log = log;
        }

        public bool SwitchBoard(Guid id)
        {
            string path = id == Guid.Empty ? null : Path.Combine(_directory, id.ToString("N") + ".json");
            if (path == _path) return true;
            if ((_dirty && Error != null && Time.unscaledTime < _saveAt) || !Flush()) return false;
            _path = path;
            _document = new Document();
            Error = null;
            if (!File.Exists(path)) return true;

            try
            {
                var document = JsonConvert.DeserializeObject<Document>(File.ReadAllText(path), Serializer);
                if (document?.Lights == null) throw new InvalidDataException("Missing lights list.");
                Normalize(document.Lights);
                _document = document;
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is JsonException || ex is UnauthorizedAccessException)
            {
                Error = "Не удалось прочитать светильники этой доски.";
                _log.LogWarning($"Lights: {path}: {ex.Message}");
                return false;
            }
        }

        public LightEntry Add(LightKind kind, Vector3 anchor)
        {
            if (!Ready || Error != null) return null;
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
            if (_document.Lights.Remove(light)) Changed();
        }

        public void Changed()
        {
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

        internal void Adopt(List<LightEntry> lights)
        {
            _document = new Document { Lights = lights };
            Changed();
        }

        private static void Normalize(List<LightEntry> lights)
        {
            lights.RemoveAll(light => light == null);
            var ids = new HashSet<string>();
            foreach (var light in lights)
            {
                light.Normalize();
                if (!ids.Add(light.Id)) light.Id = Guid.NewGuid().ToString("N");
            }
        }

        public void Tick()
        {
            if (_dirty && Time.unscaledTime >= _saveAt) Flush();
        }

        public bool Flush()
        {
            if (!_dirty || _path == null) return true;
            try
            {
                Directory.CreateDirectory(_directory);
                string temporary = _path + ".tmp";
                File.WriteAllText(temporary, JsonConvert.SerializeObject(_document, Serializer));
                if (File.Exists(_path)) File.Replace(temporary, _path, null);
                else File.Move(temporary, _path);
                _dirty = false;
                Error = null;
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is JsonException || ex is UnauthorizedAccessException)
            {
                _saveAt = Time.unscaledTime + 5f;
                Error = "Файл светильников пока не сохранился.";
                _log.LogWarning($"Could not save lights: {ex.Message}");
                return false;
            }
        }
    }
}
