using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using NUnit.Framework;
using PicaVoxel;
using UnityEngine;
using UnityEngine.TestTools;
#if UNITY_EDITOR
using UnityEditor;
#endif

namespace PicaVoxelPerf
{
    /// <summary>
    /// A chunk saves all of its edits over whatever the server holds, so it mustn't be edited until it has the edits the
    /// server holds. These cover the lock, the retry, and BanterPersister against a server that fails.
    /// </summary>
    public class PersistedLoadLockTests
    {
        readonly List<GameObject> _cleanup = new();
        static readonly Vector3 Spawn = new Vector3(3f, 2f, 3f);

        // A persister that answers when the test says so
        class ManualPersister : MonoBehaviour, I_VoxelDataPersister
        {
            public bool IsReady => true;
            public bool TracksLoads => true;
            public readonly ConcurrentQueue<(int x, int y, int z, int generation)> Loads = new();
            public readonly ConcurrentQueue<(int x, int y, int z, byte[] data)> Saves = new();

            public bool SaveChunk(Volume vol, int x, int y, int z, byte[] data)
            {
                Saves.Enqueue((x, y, z, data));
                return true;
            }

            public bool LoadChunk(Volume vol, int x, int y, int z)
            {
                var c = vol.GetChunk((x, y, z));
                if (!c) return false;
                Loads.Enqueue((x, y, z, c.Generation));
                return true;
            }

            public int GenerationOf(int x, int y, int z)
            {
                int g = -1;
                foreach (var l in Loads) if (l.x == x && l.y == y && l.z == z) g = l.generation;
                return g;
            }
        }

        Transform MakeCamera()
        {
            foreach (var other in UnityEngine.Object.FindObjectsByType<Camera>(FindObjectsSortMode.None)) other.gameObject.SetActive(false);
            foreach (var other in UnityEngine.Object.FindObjectsByType<Volume>(FindObjectsSortMode.None)) other.gameObject.SetActive(false);
            var camGo = new GameObject("Main Camera") { tag = "MainCamera" };
            camGo.AddComponent<Camera>();
            _cleanup.Add(camGo);
            camGo.transform.position = Spawn;
            return camGo.transform;
        }

        Volume MakeVolume(Action<GameObject> addPersister)
        {
            var go = new GameObject("Volume");
            _cleanup.Add(go);
            go.SetActive(false);
            var volume = go.AddComponent<Volume>();
#if UNITY_EDITOR
            volume.ChunkPrefab = AssetDatabase.LoadAssetAtPath<GameObject>("Packages/com.garethiw.picavoxelinfinity/Prefabs/PicaVoxelChunk.prefab");
#endif
            volume.ChunkSize = 16;
            volume.IsInfinite = true;
            volume.InfiniteChunkRadius = 3;
            volume.InfiniteChunkBounds = new Vector3Int(0, 1, 0);
            volume.MeshingMode = MeshingMode.Culled;
            volume.CaveCulling = false;
            volume.CullWorldFloor = false;
            volume.CollisionMode = CollisionMode.MeshColliderConcave;
            volume.ChunkLayer = 0;
            volume.PersistenceInterval = 0.2f;
            var gen = go.AddComponent<TerrainGenerator>();
            gen.HeightMin = -6;
            gen.HeightMax = 6;
            gen.Trees = false;
            addPersister(go);
            go.SetActive(true);
            return volume;
        }

        static IEnumerator Wait(float seconds)
        {
            float start = Time.realtimeSinceStartup;
            while (Time.realtimeSinceStartup - start < seconds)
                yield return null;
        }

        static IEnumerator WaitUntil(Func<bool> condition, float timeout)
        {
            float start = Time.realtimeSinceStartup;
            while (!condition() && Time.realtimeSinceStartup - start < timeout)
                yield return null;
        }

        static Vector3 CentreOf(Chunk c, Volume v, int vx, int vy, int vz)
        {
            return c.transform.TransformPoint(new Vector3(vx + 0.5f, vy + 0.5f, vz + 0.5f) * v.VoxelSize);
        }

        static readonly Voxel Stone = new Voxel { State = 1, Value = 5, Color = new Color32(255, 255, 255, 255) };

        // One saved edit in the form chunks save and load them
        static byte[] Edit(int x, int y, int z, byte state, byte value)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms);
            bw.Write(x); bw.Write(y); bw.Write(z);
            bw.Write(new Voxel { State = state, Value = value, Color = new Color32(255, 255, 255, 255) }.ToBytes());
            bw.Flush();
            return ms.ToArray();
        }

        [UnityTest]
        public IEnumerator ChunksRefuseEditsUntilTheirSavedEditsArrive()
        {
            MakeCamera();
            ManualPersister p = null;
            var v = MakeVolume(go => p = go.AddComponent<ManualPersister>());
            yield return WaitUntil(() => p.GenerationOf(0, 0, 0) >= 0 && v.GetChunk((0, 0, 0)) != null, 10f);
            yield return Wait(1f);

            Chunk chunk = v.GetChunk((0, 0, 0));
            Assert.AreEqual(Chunk.PersistedLoadState.Pending, chunk.LoadState);
            Assert.IsFalse(chunk.IsEditable);

            Assert.IsNull(v.SetVoxelAtWorldPosition(CentreOf(chunk, v, 4, 4, 4), Stone, out _, out _), "edit while waiting");
            yield return Wait(0.6f);   // (past the persist interval)
            Assert.IsTrue(p.Saves.IsEmpty, "nothing saved");

            // The saved edits arrive: now it's editable, and they're in
            chunk.CompletePersistedLoad(p.GenerationOf(0, 0, 0), Edit(2, 2, 2, 1, 9));
            yield return WaitUntil(() => chunk.IsEditable, 3f);
            Assert.AreEqual(Chunk.PersistedLoadState.Loaded, chunk.LoadState);
            Assert.AreEqual(9, chunk.GetVoxel((2, 2, 2)).Value.Value, "saved edit applied");
            Assert.IsNotNull(v.SetVoxelAtWorldPosition(CentreOf(chunk, v, 4, 4, 4), Stone, out _, out _), "edit once loaded");

            // ...and the save has the saved edit as well as the new one
            yield return WaitUntil(() => !p.Saves.IsEmpty, 3f);
            Assert.IsTrue(p.Saves.TryPeek(out var save));
            Assert.AreEqual((0, 0, 0), (save.x, save.y, save.z));
            Assert.AreEqual(2 * (12 + Voxel.BYTE_SIZE), save.data.Length, "both edits saved");
        }

        [UnityTest]
        public IEnumerator AFailedLoadKeepsTheLockUntilItSucceeds()
        {
            MakeCamera();
            ManualPersister p = null;
            var v = MakeVolume(go => p = go.AddComponent<ManualPersister>());
            yield return WaitUntil(() => p.GenerationOf(0, 0, 0) >= 0 && v.GetChunk((0, 0, 0)) != null, 10f);
            Chunk chunk = v.GetChunk((0, 0, 0));
            int gen = p.GenerationOf(0, 0, 0);

            chunk.FailPersistedLoad(gen);
            Assert.AreEqual(Chunk.PersistedLoadState.Failed, chunk.LoadState);
            Assert.IsFalse(chunk.IsEditable);
            yield return Wait(0.5f);
            Assert.IsNull(v.SetVoxelAtWorldPosition(CentreOf(chunk, v, 4, 4, 4), Stone, out _, out _), "edit after a failed load");

            // The retry gets through (an answer for the same position and generation)
            chunk.CompletePersistedLoad(gen, null);
            yield return WaitUntil(() => chunk.IsEditable, 3f);
            Assert.AreEqual(Chunk.PersistedLoadState.Loaded, chunk.LoadState);
            Assert.IsNotNull(v.SetVoxelAtWorldPosition(CentreOf(chunk, v, 4, 4, 4), Stone, out _, out _), "edit after the retry");
        }

        [UnityTest]
        public IEnumerator AnAnswerForAPositionTheChunkLeftIsIgnored()
        {
            MakeCamera();
            ManualPersister p = null;
            var v = MakeVolume(go => p = go.AddComponent<ManualPersister>());
            yield return WaitUntil(() => p.GenerationOf(0, 0, 0) >= 0 && v.GetChunk((0, 0, 0)) != null, 10f);
            Chunk chunk = v.GetChunk((0, 0, 0));

            chunk.CompletePersistedLoad(p.GenerationOf(0, 0, 0) - 1, Edit(1, 1, 1, 1, 7));   // (a stale generation)
            yield return Wait(0.5f);
            Assert.AreEqual(Chunk.PersistedLoadState.Pending, chunk.LoadState, "stale answer unlocked it");
            Assert.AreNotEqual(7, chunk.GetVoxel((1, 1, 1)).Value.Value);
        }

        [UnityTest]
        public IEnumerator EditsFromOtherPlayersSurviveTheSavedEditsArriving()
        {
            MakeCamera();
            ManualPersister p = null;
            var v = MakeVolume(go => p = go.AddComponent<ManualPersister>());
            yield return WaitUntil(() => p.GenerationOf(0, 0, 0) >= 0 && v.GetChunk((0, 0, 0)) != null, 10f);
            yield return Wait(1f);
            Chunk chunk = v.GetChunk((0, 0, 0));

            // Another player builds at (5,5,5) while this chunk is still waiting for what's saved
            var e = new VoxelEditEventArgs(v.Identifier, 0, 0, 0, 5, 5, 5, 1, 4, Vector3.zero, new Color(1, 1, 1, 1));
            v.SetVoxelByEditEvent(e);
            Assert.AreEqual(4, chunk.GetVoxel((5, 5, 5)).Value.Value, "shown straight away");

            // What was saved is older than that, and has its own version of the voxel, and another one
            byte[] saved = Edit(5, 5, 5, 1, 9).Concat(Edit(6, 6, 6, 1, 3)).ToArray();
            chunk.CompletePersistedLoad(p.GenerationOf(0, 0, 0), saved);
            yield return WaitUntil(() => chunk.IsEditable, 3f);
            yield return Wait(0.3f);

            Assert.AreEqual(4, chunk.GetVoxel((5, 5, 5)).Value.Value, "the other player's edit was put back");
            Assert.AreEqual(3, chunk.GetVoxel((6, 6, 6)).Value.Value, "the saved edit is there");
        }

        [UnityTest]
        public IEnumerator ANeighboursTreeDoesNotOverwriteAnEditedVoxel()
        {
            MakeCamera();
            ManualPersister p = null;
            var v = MakeVolume(go => p = go.AddComponent<ManualPersister>());
            yield return WaitUntil(() => p.GenerationOf(0, 0, 0) >= 0 && v.GetChunk((0, 0, 0)) != null, 10f);
            yield return Wait(1f);
            Chunk chunk = v.GetChunk((0, 0, 0));
            chunk.CompletePersistedLoad(p.GenerationOf(0, 0, 0), Edit(1, 1, 1, 0, 0));   // a saved removal at (1,1,1)
            yield return WaitUntil(() => chunk.IsEditable, 3f);
            Assert.IsNotNull(v.SetVoxelAtWorldPosition(CentreOf(chunk, v, 4, 4, 4), Stone, out _, out _));

            int cs = v.ChunkSize;
            v.WriteVoxelFromNeighbour((0, 0, 0), 4 + cs * (4 + cs * 4), 2, 99);   // over a block placed here
            v.WriteVoxelFromNeighbour((0, 0, 0), 1 + cs * (1 + cs * 1), 2, 99);   // over a saved removal
            v.WriteVoxelFromNeighbour((0, 0, 0), 9 + cs * (9 + cs * 9), 2, 99);   // over nothing anyone touched
            Assert.AreEqual(5, chunk.GetVoxel((4, 4, 4)).Value.Value, "placed block kept");
            Assert.AreEqual(0, chunk.GetVoxel((1, 1, 1)).Value.State, "saved removal kept");
            Assert.AreEqual(99, chunk.GetVoxel((9, 9, 9)).Value.Value, "untouched voxel takes the write");
        }

        [UnityTest]
        public IEnumerator EditsFromOtherPlayersGetTheDefaultColour()
        {
            MakeCamera();
            ManualPersister p = null;
            var v = MakeVolume(go => p = go.AddComponent<ManualPersister>());
            yield return WaitUntil(() => p.GenerationOf(0, 0, 0) >= 0 && v.GetChunk((0, 0, 0)) != null, 10f);
            yield return Wait(1f);
            Chunk chunk = v.GetChunk((0, 0, 0));
            chunk.CompletePersistedLoad(p.GenerationOf(0, 0, 0), null);
            yield return WaitUntil(() => chunk.IsEditable, 3f);

            // As the graph builds it: no colour given
            v.SetVoxelByEditEvent(new VoxelEditEventArgs(v.Identifier, 0, 0, 0, 7, 7, 7, 2, 6, Vector3.zero));
            Color32 c = chunk.GetVoxel((7, 7, 7)).Value.Color;
            Assert.AreEqual(new Color32(255, 255, 255, 255), c);
        }

        // BanterPersister, against a server on this machine //////////////////////////////
        class FakeServer : IDisposable
        {
            readonly HttpListener _listener = new HttpListener();
            readonly Thread _thread;
            public readonly int Port;
            public int FailNextGets;
            public int FailNextPosts;
            public int Gets, Posts;
            public readonly ConcurrentQueue<(string key, byte[] body)> Saved = new();
            public volatile bool Stopped;

            public FakeServer()
            {
                Port = 20000 + new System.Random().Next(20000);
                _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
                _listener.Start();
                _thread = new Thread(Loop) { IsBackground = true };
                _thread.Start();
            }

            // Saved for chunk (0,0,0): one edit
            public static byte[] SavedForOrigin()
            {
                byte[] edit = Edit(3, 3, 3, 1, 7);
                byte[] rec = new byte[12 + edit.Length];
                // header (0,0,0) is zeros
                Buffer.BlockCopy(edit, 0, rec, 12, edit.Length);
                return rec;
            }

            void Loop()
            {
                while (!Stopped)
                {
                    HttpListenerContext ctx;
                    try { ctx = _listener.GetContext(); }
                    catch { return; }
                    try { Handle(ctx); }
                    catch { try { ctx.Response.Abort(); } catch { } }
                }
            }

            void Handle(HttpListenerContext ctx)
            {
                string path = ctx.Request.Url.AbsolutePath.TrimStart('/');
                if (ctx.Request.HttpMethod == "POST")
                {
                    Interlocked.Increment(ref Posts);
                    byte[] body;
                    using (var ms = new MemoryStream()) { ctx.Request.InputStream.CopyTo(ms); body = ms.ToArray(); }
                    if (Interlocked.Decrement(ref FailNextPosts) >= 0)
                    {
                        ctx.Response.StatusCode = 500;
                    }
                    else
                    {
                        Interlocked.Exchange(ref FailNextPosts, 0);
                        Saved.Enqueue((path.Substring("save/".Length), body));
                        ctx.Response.StatusCode = 200;
                    }
                    ctx.Response.Close();
                    return;
                }

                Interlocked.Increment(ref Gets);
                if (Interlocked.Decrement(ref FailNextGets) >= 0)
                {
                    ctx.Response.StatusCode = 500;
                    ctx.Response.Close();
                    return;
                }
                Interlocked.Exchange(ref FailNextGets, 0);

                using var reply = new MemoryStream();
                using var bw = new BinaryWriter(reply);
                foreach (string key in Uri.UnescapeDataString(path).Split(','))
                {
                    if (key.EndsWith("_0_0_0"))
                    {
                        byte[] rec = SavedForOrigin();
                        bw.Write(rec.Length);
                        bw.Write(rec);
                    }
                    else
                        bw.Write(0);
                }
                bw.Flush();
                byte[] bytes = reply.ToArray();
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentLength64 = bytes.Length;
                ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
                ctx.Response.Close();
            }

            public void Dispose()
            {
                Stopped = true;
                try { _listener.Stop(); _listener.Close(); } catch { }
            }
        }

        static bool AllLoaded(Volume v, int radius)
        {
            int n = 0;
            foreach (var c in v.Chunks.Values)
            {
                if (!c) continue;
                n++;
                if (!c.IsEditable) return false;
            }
            return n > 10;
        }

        [UnityTest]
        public IEnumerator BanterPersisterKeepsLoadingAfterTheServerFails()
        {
            // A load that failed used to leave the persister waiting for it for good, so no chunk ever loaded again
            using var server = new FakeServer { FailNextGets = 3 };
            MakeCamera();
            BanterPersister bp = null;
            var v = MakeVolume(go =>
            {
                bp = go.AddComponent<BanterPersister>();
                bp.BaseURL = $"http://127.0.0.1:{server.Port}";
                bp.SpaceName = "test";
                bp.RetryDelayMin = 0.2f;
                bp.RetryDelayMax = 0.5f;
            });

            yield return WaitUntil(() => AllLoaded(v, 3), 30f);
            Assert.IsTrue(AllLoaded(v, 3), $"chunks stuck: {v.Chunks.Values.Count(c => c && !c.IsEditable)} locked, loads pending {bp.PendingLoads}, failures {bp.LoadFailures}");
            Assert.GreaterOrEqual(bp.LoadFailures, 1, "the failures were hit");
            Assert.AreEqual(Chunk.PersistedLoadState.Loaded, v.GetChunk((0, 0, 0)).LoadState);
            Assert.AreEqual(7, v.GetChunk((0, 0, 0)).GetVoxel((3, 3, 3)).Value.Value, "the saved edit came through");
        }

        [UnityTest]
        public IEnumerator BanterPersisterRetriesAFailedSave()
        {
            using var server = new FakeServer();
            MakeCamera();
            BanterPersister bp = null;
            var v = MakeVolume(go =>
            {
                bp = go.AddComponent<BanterPersister>();
                bp.BaseURL = $"http://127.0.0.1:{server.Port}";
                bp.SpaceName = "test";
                bp.RetryDelayMin = 0.2f;
                bp.RetryDelayMax = 0.5f;
            });
            yield return WaitUntil(() => AllLoaded(v, 3), 30f);

            server.FailNextPosts = 2;
            Chunk chunk = v.GetChunk((0, 0, 0));
            Assert.IsNotNull(v.SetVoxelAtWorldPosition(CentreOf(chunk, v, 8, 8, 8), Stone, out _, out _));

            yield return WaitUntil(() => !server.Saved.IsEmpty, 15f);
            Assert.IsFalse(server.Saved.IsEmpty, "the save never got through");
            Assert.GreaterOrEqual(server.Posts, 3, "it was sent again after failing");
            Assert.GreaterOrEqual(bp.SaveFailures, 2);
            yield return WaitUntil(() => bp.PendingSaves == 0, 5f);
            Assert.AreEqual(0, bp.PendingSaves, "confirmed saves are forgotten");

            // The record has the chunk's edits: the saved one and the new one
            var last = server.Saved.Last();
            Assert.AreEqual(12 + 2 * (12 + Voxel.BYTE_SIZE), last.body.Length);
        }

        [UnityTearDown]
        public IEnumerator TearDown()
        {
            foreach (var g in _cleanup)
                if (g != null) UnityEngine.Object.Destroy(g);
            _cleanup.Clear();
            yield return null;
        }
    }
}
