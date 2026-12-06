using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using BepInEx.Logging;

namespace TSDynamicLights.Net
{
    internal sealed class LightPhotonSync : IDisposable
    {
        // CharacterSheet5e and Dynamic FoV already use 177 and 178.
        private const byte EventCode = 179;
        private readonly LightSyncSession _session;
        private readonly ManualLogSource _log;
        private RoomChannel _channel;
        private float _retryAt;

        public LightPhotonSync(LightSyncSession session, ManualLogSource log)
        {
            _session = session;
            _log = log;
        }

        public void Tick(Guid board, float now, bool editing)
        {
            if (now < _retryAt) return;
            try
            {
                if (board != Guid.Empty && PhotonConnectionManager.HasInstance && BoardSessionManager.HasInstance &&
                    BoardSessionManager.InBoard && BoardSessionManager.HasBoardAndIsInNominalState)
                    TickReadyRoom(board, now, editing);
                else if (_channel != null)
                    Dispose();
            }
            catch (Exception ex)
            {
                _retryAt = now + 3f;
                _log.LogWarning("Light sync will reconnect: " + ex.Message);
                Dispose();
            }
        }

        // Avoid initializing Photon while TaleSpire is on the title screen or logging in.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void TickReadyRoom(Guid board, float now, bool editing)
        {
            if (!PhotonNetwork.inRoom || PhotonNetwork.player == null)
            {
                if (_channel != null) Dispose();
                return;
            }
            _channel ??= new RoomChannel(_session);
            _channel.Tick(board, now, PhotonNetwork.player.ID, editing);
        }

        public void Dispose()
        {
            try { _channel?.Dispose(); }
            finally
            {
                _channel = null;
                _session.SetRoom(Guid.Empty, 0, false, null);
            }
        }

        private sealed class RoomChannel : IDisposable
        {
            private readonly Queue<(int sender, byte[] data)> _inbox = new Queue<(int, byte[])>();
            private readonly HashSet<int> _gmActors = new HashSet<int>();
            private readonly RaiseEventOptions _broadcastOptions = new RaiseEventOptions { CachingOption = EventCaching.DoNotCache, Receivers = ReceiverGroup.Others };
            private readonly RaiseEventOptions _targetedOptions = new RaiseEventOptions { CachingOption = EventCaching.DoNotCache };
            private readonly int[] _singleTarget = new int[1];
            private readonly LightSyncSession _session;
            private readonly Func<int, byte[], bool> _send;
            private Guid _board;
            private int _localActor;
            private bool _localGm;
            private float _nextRosterCheck;

            public RoomChannel(LightSyncSession session)
            {
                _session = session;
                _send = Send;
                PhotonNetwork.OnEventCall += OnEvent;
            }

            private void OnEvent(byte code, object content, int sender)
            {
                if (code != EventCode || sender <= 0 || !(content is byte[] bytes) ||
                    bytes.Length < PacketFraming.HeaderSize ||
                    bytes.Length > PacketFraming.HeaderSize + PacketFraming.MaxChunkPayloadBytes) return;
                lock (_inbox)
                {
                    if (_inbox.Count == 256) _inbox.Dequeue();
                    _inbox.Enqueue((sender, bytes));
                }
            }

            public void Tick(Guid board, float now, int localActor, bool editing)
            {
                bool gm = LocalClient.HasInstance && LocalClient.IsInGmMode;
                bool incoming;
                lock (_inbox) incoming = _inbox.Count > 0;
                if (incoming || _board != board || _localActor != localActor || _localGm != gm ||
                    now >= _nextRosterCheck)
                {
                    _board = board;
                    _localActor = localActor;
                    _localGm = gm;
                    _nextRosterCheck = now + 0.5f;
                    _gmActors.Clear();
                    if (gm && localActor > 0) _gmActors.Add(localActor);
                    foreach (var player in PhotonNetwork.otherPlayers)
                    {
                        if (player == null || player.IsInactive || player.ID <= 0) continue;
                        if (IsRemoteActorGm(player.ID))
                            _gmActors.Add(player.ID);
                    }
                    _session.SetRoom(board, localActor, gm, _gmActors);
                }
                long nowMs = (long)(now * 1000.0);
                if (incoming)
                    for (int i = 0; i < 256; ++i)
                    {
                        (int sender, byte[] data) packet;
                        lock (_inbox)
                        {
                            if (_inbox.Count == 0) break;
                            packet = _inbox.Dequeue();
                        }
                        _session.Receive(packet.sender, packet.data, nowMs);
                    }
                _session.Tick(now, nowMs, editing, _send);
            }

            private static bool IsRemoteActorGm(int actorId)
            {
                try
                {
                    if (BoardSessionManager.PhotonIdToClientGuid != null &&
                        BoardSessionManager.PhotonIdToClientGuid.TryGetValue(actorId, out var client))
                    {
                        if (BoardSessionManager.ClientsModes != null &&
                            BoardSessionManager.ClientsModes.TryGetValue(client, out var mode))
                            return mode == ClientMode.GameMaster;

                        if (BoardSessionManager.ClientsPlayerGuids != null &&
                            BoardSessionManager.ClientsPlayerGuids.TryGetValue(client, out var playerGuid))
                            return CampaignSessionManager.AreAnyOfPlayersClientsInGmMode(playerGuid);
                    }
                }
                catch { }
                return false;
            }

            private bool Send(int actor, byte[] data)
            {
                if (actor > 0)
                {
                    _singleTarget[0] = actor;
                    _targetedOptions.TargetActors = _singleTarget;
                    return PhotonNetwork.RaiseEvent(EventCode, data, true, _targetedOptions);
                }
                return PhotonNetwork.RaiseEvent(EventCode, data, true, _broadcastOptions);
            }

            public void Dispose()
            {
                PhotonNetwork.OnEventCall -= OnEvent;
                lock (_inbox) _inbox.Clear();
            }
        }
    }
}
