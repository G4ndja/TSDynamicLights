using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using BepInEx.Logging;
using Newtonsoft.Json;

namespace TSDynamicLights.Net
{
    internal sealed class LightSyncSession
    {
        private const byte Request = 1, Snapshot = 2;
        private const int SnapshotHeader = 24;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        private readonly BoardLightStore _store;
        private readonly ManualLogSource _log;
        private readonly ChunkReassembler _reassembler = new ChunkReassembler();
        private readonly HashSet<int> _requests = new HashSet<int>();
        private readonly HashSet<int> _gmActors = new HashSet<int>();
        private Guid _board;
        private int _localActor;
        private bool _localGm;
        private int _confirmedRemotePublisher;
        private ulong _observedEdit, _publishedRevision, _receivedRevision;
        private uint _transfer;
        private List<LightEntry> _remote;
        private bool _publish;
        private bool _needsResync;
        private float _publishAt, _nextSend, _nextRequest, _nextPrune;
        private List<byte[]> _outbound;
        private int _target, _chunk;

        public bool IsPublisher => _board != Guid.Empty && _localActor > 0 && _localGm && _confirmedRemotePublisher == 0;
        public bool Following => _board != Guid.Empty && _localActor > 0 &&
            (!_localGm ? _gmActors.Count > 0 : _confirmedRemotePublisher != 0);
        public IReadOnlyList<LightEntry> Remote => _remote;

        public LightSyncSession(BoardLightStore store, ManualLogSource log)
        {
            _store = store;
            _log = log;
        }

        public void SetRoom(Guid board, int localActor, bool localGm, HashSet<int> gmActors)
        {
            bool boardOrActorChanged = _board != board || _localActor != localActor;
            bool wasPublisher = IsPublisher;
            bool wasFollowing = Following;
            int prevPublisher = _confirmedRemotePublisher;

            _gmActors.Clear();
            if (gmActors != null)
                foreach (int actor in gmActors)
                    if (actor > 0) _gmActors.Add(actor);

            if (boardOrActorChanged || _confirmedRemotePublisher != 0 &&
                (!_gmActors.Contains(_confirmedRemotePublisher) || (localGm && localActor < _confirmedRemotePublisher)))
            {
                _confirmedRemotePublisher = 0;
            }

            bool sameBoard = board != Guid.Empty && !boardOrActorChanged;
            _board = board;
            _localActor = localActor;
            _localGm = localGm;

            bool roleChanged = boardOrActorChanged || wasPublisher != IsPublisher ||
                prevPublisher != _confirmedRemotePublisher || (wasFollowing != Following && _confirmedRemotePublisher == 0);
            if (!roleChanged) return;

            if (!sameBoard)
            {
                _remote = null;
            }
            else if (IsPublisher)
            {
                // Only adopt a received session snapshot if this GM has no saved lighting file
                // of their own for this board yet — never overwrite existing saved board data.
                if (_remote != null && _remote.Count > 0 && !_store.HasSavedFile && _store.Lights.Count == 0)
                    _store.Adopt(_remote);
                _remote = null;
            }
            else if (wasPublisher)
            {
                // Deep-clone so incoming ReuseLights mutations never touch _store.Lights references.
                _remote = CloneLights(_store.Lights);
            }

            _receivedRevision = 0;
            _needsResync = !IsPublisher;
            _observedEdit = _store.Revision;
            _publish = IsPublisher;
            _publishAt = _nextRequest = _nextSend = 0;
            _outbound = null;
            _requests.Clear();
            _reassembler.Clear();
        }

        public void Receive(int sender, byte[] packet, long nowMs)
        {
            if (_board == Guid.Empty || sender <= 0 || sender == _localActor) return;
            if (!PacketFraming.TryParseHeader(packet, out byte kind, out byte flags, out _, out _, out ushort chunks))
                return;

            if (kind == Request)
            {
                if (IsPublisher && flags == 0 && chunks == 1 && packet.Length == PacketFraming.HeaderSize + 16 &&
                    new Guid(new ReadOnlySpan<byte>(packet, PacketFraming.HeaderSize, 16)) == _board &&
                    _requests.Count < 64)
                    _requests.Add(sender);
                return;
            }

            if (kind != Snapshot || !_gmActors.Contains(sender)) return;

            // A local GM only yields authority to a lower-ID GM who actually has the mod
            // and publishes a valid snapshot for this board; modless co-GMs never block editing.
            if (_localGm && sender > _localActor) return;
            if (_confirmedRemotePublisher != 0 && sender > _confirmedRemotePublisher) return;

            if (!_reassembler.TryPushChunk(sender, packet, nowMs, out var snapshot)) return;
            byte[] payload = snapshot.Payload;
            if (payload.Length <= SnapshotHeader || new Guid(new ReadOnlySpan<byte>(payload, 0, 16)) != _board)
                return;
            ulong revision = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(
                new ReadOnlySpan<byte>(payload, 16, 8));

            bool publisherSwitched = _confirmedRemotePublisher != sender;
            if (!publisherSwitched && revision <= _receivedRevision) return;

            try
            {
                var lights = BoardLightStore.DecodeSnapshot(Utf8.GetString(payload, SnapshotHeader,
                    payload.Length - SnapshotHeader));

                if (_localGm && _confirmedRemotePublisher == 0)
                {
                    // Yield to the lower-ID modded GM cleanly without mutating _store.Lights.
                    _outbound = null;
                    _publish = false;
                    _requests.Clear();
                    _remote = CloneLights(_store.Lights);
                }

                if (_remote != null) ReuseLights(lights);
                _remote = lights;
                _confirmedRemotePublisher = sender;
                _receivedRevision = revision;
                _needsResync = false;
            }
            catch (Exception ex) when (ex is JsonException || ex is IOException || ex is DecoderFallbackException)
            {
                _log.LogDebug("Invalid light snapshot: " + ex.Message);
            }
        }

        private static List<LightEntry> CloneLights(IReadOnlyList<LightEntry> source)
        {
            var copy = new List<LightEntry>(source.Count);
            for (int i = 0; i < source.Count; ++i)
                copy.Add(source[i].Clone());
            return copy;
        }

        private void ReuseLights(List<LightEntry> lights)
        {
            var previous = new Dictionary<string, LightEntry>(_remote.Count);
            foreach (var light in _remote) previous[light.Id] = light;
            for (int i = 0; i < lights.Count; ++i)
            {
                var current = lights[i];
                if (!previous.TryGetValue(current.Id, out var old)) continue;
                old.Apply(current);
                lights[i] = old;
            }
        }

        public void Tick(float now, long nowMs, bool editing, Func<int, byte[], bool> send)
        {
            if (Following)
            {
                if (now >= _nextPrune)
                {
                    _nextPrune = now + 2f;
                    if (_reassembler.PruneExpired(nowMs) > 0)
                        _needsResync = true;
                }
                if ((_receivedRevision == 0 || _needsResync) && now >= _nextRequest)
                {
                    _nextRequest = now + 4f;
                    int requestTarget = GetRequestTarget();
                    if (requestTarget >= 0)
                        send(requestTarget, PacketFraming.EncodeMessage(Request, _board.ToByteArray(), ++_transfer)[0]);
                }
                return;
            }
            if (!IsPublisher || !_store.CanEdit || _store.Error != null) return;

            if (_store.Revision != _observedEdit)
            {
                _observedEdit = _store.Revision;
                _publish = true;
                _publishAt = now + 0.2f;
            }
            if (now < _nextSend) return;
            _nextSend = now + 0.05f;
            if (_outbound == null && !editing && now >= _publishAt)
            {
                int target = 0;
                if (!_publish)
                {
                    if (_requests.Count == 0) return;
                    foreach (int requested in _requests) { target = requested; break; }
                    _requests.Remove(target);
                }
                else _requests.Clear();
                _publish = false;
                _outbound = BuildSnapshot();
                _target = target;
                _chunk = 0;
            }

            for (int budget = 0; _outbound != null && budget < 3; ++budget)
            {
                if (!send(_target, _outbound[_chunk]))
                {
                    // Retry a partial transfer with a new ID, after the transport recovers.
                    _outbound = null;
                    if (_target == 0) _publish = true;
                    else _requests.Add(_target);
                    _nextSend = now + 1f;
                    return;
                }
                if (++_chunk == _outbound.Count) _outbound = null;
            }
        }

        private int GetRequestTarget()
        {
            if (_confirmedRemotePublisher > 0 && _gmActors.Contains(_confirmedRemotePublisher))
                return _confirmedRemotePublisher;
            int singleGm = -1;
            int remoteGmCount = 0;
            foreach (int gm in _gmActors)
            {
                if (gm == _localActor) continue;
                singleGm = gm;
                ++remoteGmCount;
            }
            if (remoteGmCount == 0) return -1;
            return remoteGmCount == 1 ? singleGm : 0;
        }

        private List<byte[]> BuildSnapshot()
        {
            try
            {
                using var data = new MemoryStream();
                using var writer = new BinaryWriter(data);
                writer.Write(_board.ToByteArray());
                writer.Write(++_publishedRevision);
                writer.Write(Utf8.GetBytes(_store.EncodeSnapshot()));
                return PacketFraming.EncodeMessage(Snapshot, data.ToArray(), ++_transfer);
            }
            catch (Exception ex) when (ex is JsonException || ex is IOException || ex is InvalidOperationException ||
                ex is EncoderFallbackException)
            {
                _log.LogWarning("Could not publish board lighting: " + ex.Message);
                return null;
            }
        }
    }
}
