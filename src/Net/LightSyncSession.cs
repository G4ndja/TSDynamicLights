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
        private Guid _board;
        private int _localActor, _authority;
        private ulong _observedEdit, _publishedRevision, _receivedRevision;
        private uint _transfer;
        private List<LightEntry> _remote;
        private bool _publish;
        private float _publishAt, _nextSend, _nextRequest, _nextPrune;
        private List<byte[]> _outbound;
        private int _target, _chunk;

        public bool IsPublisher => _authority != 0 && _authority == _localActor;
        public bool Following => _authority != 0 && !IsPublisher;
        public IReadOnlyList<LightEntry> Remote => _remote;

        public LightSyncSession(BoardLightStore store, ManualLogSource log)
        {
            _store = store;
            _log = log;
        }

        public void SetRoom(Guid board, int localActor, int authority)
        {
            if (_board == board && _localActor == localActor && _authority == authority) return;
            bool sameBoard = board != Guid.Empty && _board == board && _localActor == localActor;
            // A replacement GM continues from the last snapshot it received on this board.
            if (sameBoard && authority == localActor && _remote != null)
            {
                _store.Adopt(_remote);
                _remote = null;
            }
            else if (!sameBoard)
                _remote = null;
            else if (IsPublisher)
                _remote = new List<LightEntry>(_store.Lights);
            _board = board;
            _localActor = localActor;
            _authority = authority;
            _receivedRevision = 0;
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
            if (IsPublisher)
            {
                if (kind == Request && flags == 0 && chunks == 1 && packet.Length == PacketFraming.HeaderSize + 16 &&
                    new Guid(new ReadOnlySpan<byte>(packet, PacketFraming.HeaderSize, 16)) == _board &&
                    _requests.Count < 64)
                    _requests.Add(sender);
                return;
            }

            if (!Following || sender != _authority || kind != Snapshot ||
                !_reassembler.TryPushChunk(sender, packet, nowMs, out var snapshot)) return;
            byte[] payload = snapshot.Payload;
            if (payload.Length <= SnapshotHeader || new Guid(new ReadOnlySpan<byte>(payload, 0, 16)) != _board)
                return;
            ulong revision = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(
                new ReadOnlySpan<byte>(payload, 16, 8));
            if (revision <= _receivedRevision) return;

            try
            {
                var lights = BoardLightStore.DecodeSnapshot(Utf8.GetString(payload, SnapshotHeader,
                    payload.Length - SnapshotHeader));
                if (_remote != null) ReuseLights(lights);
                _remote = lights;
                _receivedRevision = revision;
            }
            catch (Exception ex) when (ex is JsonException || ex is IOException || ex is DecoderFallbackException)
            {
                _log.LogDebug("Invalid light snapshot: " + ex.Message);
            }
        }

        private void ReuseLights(List<LightEntry> lights)
        {
            var previous = new Dictionary<string, LightEntry>(_remote.Count);
            foreach (var light in _remote) previous.Add(light.Id, light);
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
                    _reassembler.PruneExpired(nowMs);
                }
                if (_receivedRevision == 0 && now >= _nextRequest)
                {
                    _nextRequest = now + 4f;
                    send(_authority, PacketFraming.EncodeMessage(Request, _board.ToByteArray(), ++_transfer)[0]);
                }
                return;
            }
            if (!IsPublisher || !_store.Ready || _store.Error != null) return;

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
