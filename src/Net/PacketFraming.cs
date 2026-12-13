using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;

namespace TSDynamicLights.Net
{
    [Flags]
    internal enum PacketFlags : byte
    {
        None = 0,
        DeflateCompressed = 1
    }

    internal sealed class ReassembledMessage
    {
        public byte MessageType { get; set; }
        public byte[] Payload { get; set; }
        public int SenderActorId { get; set; }
        public uint TransferId { get; set; }
    }

    /// <summary>
    /// Pure C# binary framing with optional Deflate compression and chunking for Photon UDP limits.
    /// Zero Unity dependencies.
    /// </summary>
    internal static class PacketFraming
    {
        public const byte ProtocolVersion = 1;
        public const int HeaderSize = 16;
        public const int MaxChunkPayloadBytes = 900;
        public const int MaxMessageBytes = 128 * 1024;
        public const int MaxDecompressedBytes = 1024 * 1024;
        public const int MaxChunksPerMessage = 160;
        public const int CompressThresholdBytes = 256;

        private static readonly byte[] MagicBytes = { (byte)'T', (byte)'S', (byte)'D', (byte)'L' };

        public static List<byte[]> EncodeMessage(
            byte messageType,
            byte[] rawPayload,
            uint transferId,
            int maxChunkPayload = MaxChunkPayloadBytes)
        {
            if (maxChunkPayload < 1 || maxChunkPayload > MaxChunkPayloadBytes)
                throw new ArgumentOutOfRangeException(nameof(maxChunkPayload));

            byte[] source = rawPayload ?? Array.Empty<byte>();
            if (source.Length > MaxDecompressedBytes)
                throw new InvalidOperationException($"Uncompressed payload ({source.Length} bytes) exceeds the snapshot limit.");
            byte flags = (byte)PacketFlags.None;
            byte[] wirePayload = source;

            if (source.Length >= CompressThresholdBytes)
            {
                byte[] compressed = CompressDeflate(source);
                if (compressed != null && compressed.Length < source.Length)
                {
                    wirePayload = compressed;
                    flags = (byte)PacketFlags.DeflateCompressed;
                }
            }

            if (wirePayload.Length > MaxMessageBytes)
                throw new InvalidOperationException($"Encoded payload ({wirePayload.Length} bytes) exceeds max limit ({MaxMessageBytes} bytes).");

            int chunkCount = wirePayload.Length == 0
                ? 1
                : (wirePayload.Length + maxChunkPayload - 1) / maxChunkPayload;

            if (chunkCount > MaxChunksPerMessage)
                throw new InvalidOperationException($"Chunk count ({chunkCount}) exceeds max limit ({MaxChunksPerMessage}).");

            var packets = new List<byte[]>(chunkCount);
            ushort countU16 = (ushort)chunkCount;

            for (int i = 0; i < chunkCount; i++)
            {
                int offset = i * maxChunkPayload;
                int len = wirePayload.Length == 0 ? 0 : Math.Min(maxChunkPayload, wirePayload.Length - offset);
                var packet = new byte[HeaderSize + len];

                packet[0] = MagicBytes[0];
                packet[1] = MagicBytes[1];
                packet[2] = MagicBytes[2];
                packet[3] = MagicBytes[3];
                packet[4] = ProtocolVersion;
                packet[5] = messageType;
                packet[6] = flags;
                packet[7] = 0;

                WriteUInt32Le(packet, 8, transferId);
                WriteUInt16Le(packet, 12, (ushort)i);
                WriteUInt16Le(packet, 14, countU16);

                if (len > 0)
                    Buffer.BlockCopy(wirePayload, offset, packet, HeaderSize, len);

                packets.Add(packet);
            }

            return packets;
        }

        internal static byte[] CompressDeflate(byte[] raw)
        {
            using (var ms = new MemoryStream())
            {
                using (var deflate = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                {
                    deflate.Write(raw, 0, raw.Length);
                }
                return ms.ToArray();
            }
        }

        internal static bool TryDecompressDeflate(byte[] compressed, int maxOutputBytes, out byte[] decompressed)
        {
            decompressed = null;
            if (compressed == null)
                return false;

            try
            {
                using (var input = new MemoryStream(compressed))
                using (var deflate = new DeflateStream(input, CompressionMode.Decompress))
                using (var output = new MemoryStream())
                {
                    var buffer = new byte[4096];
                    int total = 0;
                    int read;
                    while ((read = deflate.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        total += read;
                        if (total > maxOutputBytes)
                            return false;
                        output.Write(buffer, 0, read);
                    }
                    decompressed = output.ToArray();
                    return true;
                }
            }
            catch
            {
                decompressed = null;
                return false;
            }
        }

        internal static bool TryParseHeader(
            byte[] packet,
            out byte messageType,
            out byte flags,
            out uint transferId,
            out ushort chunkIndex,
            out ushort chunkCount)
        {
            messageType = 0;
            flags = 0;
            transferId = 0;
            chunkIndex = 0;
            chunkCount = 0;

            if (packet == null || packet.Length < HeaderSize || packet.Length > HeaderSize + MaxChunkPayloadBytes)
                return false;

            if (packet[0] != MagicBytes[0] ||
                packet[1] != MagicBytes[1] ||
                packet[2] != MagicBytes[2] ||
                packet[3] != MagicBytes[3])
                return false;

            if (packet[4] != ProtocolVersion || packet[7] != 0)
                return false;

            messageType = packet[5];
            flags = packet[6];
            transferId = ReadUInt32Le(packet, 8);
            chunkIndex = ReadUInt16Le(packet, 12);
            chunkCount = ReadUInt16Le(packet, 14);

            if (flags > (byte)PacketFlags.DeflateCompressed || chunkCount < 1 || chunkCount > MaxChunksPerMessage || chunkIndex >= chunkCount)
                return false;

            return true;
        }

        private static void WriteUInt32Le(byte[] buf, int offset, uint value)
        {
            buf[offset] = (byte)(value & 0xFF);
            buf[offset + 1] = (byte)((value >> 8) & 0xFF);
            buf[offset + 2] = (byte)((value >> 16) & 0xFF);
            buf[offset + 3] = (byte)((value >> 24) & 0xFF);
        }

        private static void WriteUInt16Le(byte[] buf, int offset, ushort value)
        {
            buf[offset] = (byte)(value & 0xFF);
            buf[offset + 1] = (byte)((value >> 8) & 0xFF);
        }

        private static uint ReadUInt32Le(byte[] buf, int offset)
        {
            return (uint)(buf[offset] | (buf[offset + 1] << 8) | (buf[offset + 2] << 16) | (buf[offset + 3] << 24));
        }

        private static ushort ReadUInt16Le(byte[] buf, int offset)
        {
            return (ushort)(buf[offset] | (buf[offset + 1] << 8));
        }
    }

    internal sealed class ChunkReassembler
    {
        public const int MaxPendingPerSender = 16;

        private struct TransferKey : IEquatable<TransferKey>
        {
            public readonly int SenderActorId;
            public readonly uint TransferId;

            public TransferKey(int senderActorId, uint transferId)
            {
                SenderActorId = senderActorId;
                TransferId = transferId;
            }

            public bool Equals(TransferKey other)
            {
                return SenderActorId == other.SenderActorId && TransferId == other.TransferId;
            }

            public override bool Equals(object obj)
            {
                return obj is TransferKey other && Equals(other);
            }

            public override int GetHashCode()
            {
                unchecked
                {
                    return (SenderActorId * 397) ^ (int)TransferId;
                }
            }
        }

        private sealed class PendingTransfer
        {
            public byte MessageType;
            public byte Flags;
            public ushort ChunkCount;
            public byte[][] Chunks;
            public int ReceivedCount;
            public int TotalBytes;
            public long LastUpdatedUtcMs;
        }

        private readonly Dictionary<TransferKey, PendingTransfer> _pending = new Dictionary<TransferKey, PendingTransfer>();
        private readonly List<TransferKey> _pruneScratch = new List<TransferKey>();

        public int PendingCount => _pending.Count;

        public void Clear()
        {
            _pending.Clear();
        }

        public int PruneExpired(long nowUtcMs, long timeoutMs = 15000)
        {
            if (_pending.Count == 0)
                return 0;

            _pruneScratch.Clear();
            foreach (var kv in _pending)
            {
                if (nowUtcMs - kv.Value.LastUpdatedUtcMs >= timeoutMs)
                    _pruneScratch.Add(kv.Key);
            }

            for (int i = 0; i < _pruneScratch.Count; i++)
                _pending.Remove(_pruneScratch[i]);

            return _pruneScratch.Count;
        }

        public bool TryPushChunk(int senderActorId, byte[] packet, long nowUtcMs, out ReassembledMessage completed)
        {
            completed = null;
            if (!PacketFraming.TryParseHeader(packet, out byte msgType, out byte flags, out uint transferId, out ushort chunkIndex, out ushort chunkCount))
                return false;

            int sliceLen = packet.Length - PacketFraming.HeaderSize;
            if (sliceLen < 0 || sliceLen > PacketFraming.MaxChunkPayloadBytes)
                return false;

            if (chunkCount == 1)
            {
                var wire = new byte[sliceLen];
                if (sliceLen > 0)
                    Buffer.BlockCopy(packet, PacketFraming.HeaderSize, wire, 0, sliceLen);

                return TryBuildCompleted(msgType, flags, senderActorId, transferId, wire, out completed);
            }

            var key = new TransferKey(senderActorId, transferId);
            if (!_pending.TryGetValue(key, out var pending))
            {
                EnforcePerSenderLimit(senderActorId);
                pending = new PendingTransfer
                {
                    MessageType = msgType,
                    Flags = flags,
                    ChunkCount = chunkCount,
                    Chunks = new byte[chunkCount][],
                    ReceivedCount = 0,
                    TotalBytes = 0,
                    LastUpdatedUtcMs = nowUtcMs
                };
                _pending[key] = pending;
            }
            else
            {
                if (pending.MessageType != msgType || pending.Flags != flags || pending.ChunkCount != chunkCount)
                    return false;

                if (pending.Chunks[chunkIndex] != null)
                    return false;
            }

            if (pending.TotalBytes + sliceLen > PacketFraming.MaxMessageBytes)
            {
                _pending.Remove(key);
                return false;
            }

            var chunkData = new byte[sliceLen];
            if (sliceLen > 0)
                Buffer.BlockCopy(packet, PacketFraming.HeaderSize, chunkData, 0, sliceLen);

            pending.Chunks[chunkIndex] = chunkData;
            pending.ReceivedCount++;
            pending.TotalBytes += sliceLen;
            pending.LastUpdatedUtcMs = nowUtcMs;

            if (pending.ReceivedCount < pending.ChunkCount)
                return false;

            _pending.Remove(key);

            var assembled = new byte[pending.TotalBytes];
            int writePos = 0;
            for (int i = 0; i < pending.ChunkCount; i++)
            {
                byte[] part = pending.Chunks[i];
                if (part == null)
                    return false;
                if (part.Length > 0)
                {
                    Buffer.BlockCopy(part, 0, assembled, writePos, part.Length);
                    writePos += part.Length;
                }
            }

            return TryBuildCompleted(msgType, flags, senderActorId, transferId, assembled, out completed);
        }

        private static bool TryBuildCompleted(
            byte messageType,
            byte flags,
            int senderActorId,
            uint transferId,
            byte[] wirePayload,
            out ReassembledMessage completed)
        {
            completed = null;
            byte[] finalPayload = wirePayload;

            if ((flags & (byte)PacketFlags.DeflateCompressed) != 0)
            {
                if (!PacketFraming.TryDecompressDeflate(wirePayload, PacketFraming.MaxDecompressedBytes, out finalPayload))
                    return false;
            }

            completed = new ReassembledMessage
            {
                MessageType = messageType,
                Payload = finalPayload,
                SenderActorId = senderActorId,
                TransferId = transferId
            };
            return true;
        }

        private void EnforcePerSenderLimit(int senderActorId)
        {
            int count = 0;
            bool hasOldest = false;
            TransferKey oldestKey = default;
            long oldestTs = long.MaxValue;

            foreach (var kv in _pending)
            {
                if (kv.Key.SenderActorId != senderActorId)
                    continue;
                count++;
                if (kv.Value.LastUpdatedUtcMs < oldestTs)
                {
                    oldestTs = kv.Value.LastUpdatedUtcMs;
                    oldestKey = kv.Key;
                    hasOldest = true;
                }
            }

            if (count >= MaxPendingPerSender && hasOldest)
                _pending.Remove(oldestKey);
        }
    }
}
