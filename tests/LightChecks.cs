using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using TSDynamicLights;
using TSDynamicLights.Net;
using UnityEditor;
using UnityEngine;

// The test project uses the production light model, storage, wire protocol and Unity APIs.
// Only logging and the Photon transport are replaced. All files go under obj/LightChecks.
namespace BepInEx.Logging
{
    internal sealed class ManualLogSource
    {
        public void LogDebug(string message) { }
        public void LogWarning(string message) => Debug.Log("Expected warning: " + message);
    }
}

public static partial class LightChecks
{
    private static readonly BepInEx.Logging.ManualLogSource Log = new BepInEx.Logging.ManualLogSource();
    private static int passed, failed;

    public static void Run() => EditorApplication.isPlaying = true;

    [RuntimeInitializeOnLoadMethod]
    private static void Start()
    {
        try
        {
            Storage();
            Wire();
            Roles();
            Transfer();
            Rendering();
            if (failed != 0) throw new Exception($"{failed} checks failed");
            Debug.Log($"DL PASS {passed} checks");
            EditorApplication.Exit(0);
        }
        catch (Exception ex)
        {
            Debug.LogException(ex);
            EditorApplication.Exit(1);
        }
    }

    private static void Check(bool condition, string name)
    {
        if (condition) ++passed;
        else { ++failed; Debug.LogError("DL FAIL " + name); }
    }

    private static void Storage()
    {
        var board = Guid.NewGuid();
        var other = Guid.NewGuid();
        string dir = Path.Combine(Application.temporaryCachePath, "lights-" + board.ToString("N"));
        string path = Path.Combine(dir, board.ToString("N") + ".json");
        var store = new BoardLightStore(dir, Log);
        Check(store.SwitchBoard(board) && store.CanEdit, "open new board");
        var light = store.Add(LightKind.Spot, Vector3.one);
        Check(light.Height == 3f && light.Range == 15f && light.Intensity == 12f, "spot defaults");
        light.Name = "Фонарь";
        Check(!store.EncodeSnapshot().Contains("Motion"), "no runtime cache in network snapshot");
        Check(store.Flush(), "save");
        Check(store.SwitchBoard(other) && store.Lights.Count == 0, "isolate boards");
        Check(store.SwitchBoard(board) && store.Lights[0].Name == light.Name, "load Unicode");
        var restored = store.Lights[0];
        Check(restored.Id == light.Id && restored.Anchor == Vector3.one, "stable id and position");
        restored.Name = "Changed";
        store.Changed();
        Directory.CreateDirectory(path + ".tmp");
        Check(!store.SwitchBoard(other), "failed write blocks destructive switch");
        Check(store.Lights.Count == 1 && store.Lights[0].Name == "Changed", "keep unsaved edits");
        Directory.Delete(path + ".tmp");
        Check(store.Flush() && store.SwitchBoard(other) && store.SwitchBoard(board) &&
            store.Lights[0].Name == "Changed", "retry and reload");
        store.SwitchBoard(other);
        File.WriteAllText(path, "{}");
        store.SwitchBoard(board);
        Check(!store.CanEdit && store.Add(LightKind.Point, Vector3.zero) == null, "reject missing Lights");
        store.SwitchBoard(other);
        Check(File.ReadAllText(path) == "{}", "protect malformed file");
        File.WriteAllText(path, "{\"Lights\":null}");
        store.SwitchBoard(board);
        Check(!store.CanEdit, "reject null list without throwing");
        File.Delete(path);
        Directory.Delete(dir);
    }

    private static void Wire()
    {
        var source = new byte[10000];
        new System.Random(123).NextBytes(source);
        var packets = PacketFraming.EncodeMessage(2, source, 4);
        var rx = new ChunkReassembler();
        ReassembledMessage payload = null;
        for (int i = packets.Count - 1; i >= 0; --i)
            rx.TryPushChunk(3, packets[i], 1, out payload);
        Check(payload != null && source.AsSpan().SequenceEqual(payload.Payload), "out of order chunks");
        rx.TryPushChunk(3, packets[0], 0, out _);
        Check(rx.PruneExpired(16000) == 1, "expire missing chunks");
        var compressed = PacketFraming.EncodeMessage(2, new byte[4096], 5);
        Check(rx.TryPushChunk(3, compressed[0], 0, out payload) && payload.Payload.Length == 4096, "deflate");
        Check(!PacketFraming.TryParseHeader(new byte[2], out _, out _, out _, out _, out _), "short packet");
    }

    private static byte[] Snapshot(Guid board, ulong revision, string json)
    {
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms);
        writer.Write(board.ToByteArray());
        writer.Write(revision);
        writer.Write(Encoding.UTF8.GetBytes(json));
        return PacketFraming.EncodeMessage(2, ms.ToArray(), (uint)revision)[0];
    }

    private static void Roles()
    {
        Guid board = Guid.NewGuid();
        var store = new BoardLightStore(Application.temporaryCachePath, Log);
        store.SwitchBoard(board);
        store.Add(LightKind.Point, Vector3.zero);
        var session = new LightSyncSession(store, Log);
        var gm = new HashSet<int> { 6 };
        var packet = Snapshot(board, 2, store.EncodeSnapshot());
        session.SetRoom(board, 9, false, gm);
        session.Receive(4, packet, 0);
        Check(session.Remote == null, "ignore player");
        session.Receive(6, Snapshot(Guid.NewGuid(), 1, "[]"), 0);
        Check(session.Remote == null, "ignore other board");
        session.Receive(6, packet, 0);
        Check(session.Remote?.Count == 1, "GM sends snapshot");
        session.Receive(6, Snapshot(board, 1, "[]"), 1);
        Check(session.Remote?.Count == 1, "ignore old revision");
        gm.Add(2);
        int sent = 0;
        for (int i = 0; i < 60; ++i)
        {
            session.SetRoom(board, 9, false, gm);
            session.Tick(i / 60f, i * 16, false, (target, data) => { ++sent; return true; });
        }
        Check(sent == 1, "no repeated lower-GM requests during roster updates");
        session.Receive(2, Snapshot(board, 1, "[]"), 1000);
        Check(session.Remote?.Count == 0, "switch publisher even with lower revision");
        session.Receive(6, Snapshot(board, 3, store.EncodeSnapshot()), 1001);
        Check(session.Remote?.Count == 0, "ignore superseded GM");
        session.SetRoom(board, 9, false, new HashSet<int>(), new HashSet<int> { 2, 6 });
        session.Receive(2, packet, 1002);
        Check(session.Remote?.Count == 0, "preview keeps previous lights but rejects writes");
        session.SetRoom(board, 9, false, new HashSet<int>(), new HashSet<int> { 6 });
        Check(session.Remote == null, "clear departed GM lights");
        session.SetRoom(Guid.NewGuid(), 9, false, gm);
        Check(session.Remote == null, "clear remote lights on board change");
    }

    private static void Transfer()
    {
        var board = Guid.NewGuid();
        var source = new BoardLightStore(Application.temporaryCachePath, Log);
        var receiver = new BoardLightStore(Application.temporaryCachePath, Log);
        source.SwitchBoard(board);
        receiver.SwitchBoard(board);
        for (int i = 0; i < 120; i++) source.Add(LightKind.Point, new Vector3(i, 0, 1));
        var gm = new LightSyncSession(source, Log);
        var peer = new LightSyncSession(receiver, Log);
        var roles = new HashSet<int> { 2, 5 };
        gm.SetRoom(board, 2, true, roles);
        peer.SetRoom(board, 5, true, roles);
        int attempts = 0;
        gm.Tick(0, 0, false, (actor, data) => { ++attempts; return false; });
        gm.Tick(0.5f, 500, false, (actor, data) => { ++attempts; return true; });
        Check(attempts == 1, "back off on transport failure");
        var packets = new List<byte[]>();
        for (int i = 10; i < 30; ++i)
            gm.Tick(i * 0.1f, i * 100L, false, (actor, data) => { packets.Add(data); return true; });
        Check(packets.Count > 1, "large snapshot split");
        peer.Tick(0, 0, false, (actor, data) => true);
        peer.Receive(2, packets[0], 3300);
        int redundant = 0;
        peer.Tick(4, 4000, false, (actor, data) => { ++redundant; return true; });
        Check(peer.Following && redundant == 0, "wait for active transfer before takeover");
        for (int i = 1; i < packets.Count; ++i) peer.Receive(2, packets[i], 4100);
        Check(peer.Remote?.Count == 120 && receiver.Lights.Count == 0, "receive without touching local board");
        peer.SetRoom(board, 5, true, new HashSet<int> { 3, 5 });
        peer.Tick(5, 5000, false, (actor, data) => true);
        peer.Tick(9, 9000, false, (actor, data) => true);
        Check(peer.IsPublisher && receiver.Lights.Count == 120, "inherit on timeout with unmodded co-GM");
        Check(receiver.Lights[0].Id == source.Lights[0].Id, "preserve light identity");
        peer.SetRoom(board, 5, true, roles);
        peer.Receive(2, Snapshot(board, 99, "[]"), 9100);
        peer.SetRoom(board, 5, true, new HashSet<int> { 5 });
        Check(receiver.Lights.Count == 120, "do not overwrite the GM's local lights");
    }
}
