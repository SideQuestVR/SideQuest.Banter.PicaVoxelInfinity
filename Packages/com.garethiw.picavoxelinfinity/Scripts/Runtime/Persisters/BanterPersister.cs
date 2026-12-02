using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using UnityEngine;

namespace PicaVoxel
{
    /// <summary>
    /// Keeps chunk edits on the Banter persistence server, which stores one record per chunk.
    ///
    /// A save replaces the whole record, so a chunk must not save before it has the record that is there; the persister
    /// therefore reports every load (<see cref="TracksLoads"/>) and chunks refuse edits until theirs has been answered.
    /// A failed load is retried, with backing off, for as long as the chunk is in range, and a failed save is too.
    /// Saves for one chunk go out one at a time, newest data last, so an older save can't land after a newer one.
    ///
    /// Everything that touches chunks happens on the main thread; the HTTP work runs on tasks and hands its result back.
    /// </summary>
    public class BanterPersister : MonoBehaviour, I_VoxelDataPersister
    {
        public bool IsReady => true;
        public bool TracksLoads => true;

        public string SpaceName;
        public string BaseURL;

        [Tooltip("Most chunks asked for in one request")]
        public int BatchGetSize = 100;
        public float BatchGetInterval = 0.1f;
        [Tooltip("Requests are kept under this length: the keys are in the URL, which servers and proxies cap")]
        public int MaxBatchUrlLength = 6000;
        public int MaxConcurrentLoads = 2;
        public int MaxConcurrentSaves = 6;
        public float RequestTimeoutSeconds = 15f;
        [Tooltip("The wait before the first retry; it doubles each time, up to the maximum")]
        public float RetryDelayMin = 1f;
        public float RetryDelayMax = 20f;
        [Tooltip("When on, a reply that doesn't have a record for every chunk asked for counts as a failure. " +
                 "When off, the chunks it leaves out are taken to have nothing saved")]
        public bool RequireRecordForEveryKey = false;

        /// <summary>Chunks waiting for their saved edits, including ones waiting to retry.</summary>
        public int PendingLoads => _queue.Count + _incoming.Count + _loadsInFlight;
        /// <summary>Chunk saves not yet confirmed by the server.</summary>
        public int PendingSaves { get { lock (_saves) return _saves.Count; } }
        public int LoadFailures { get; private set; }
        public int SaveFailures { get; private set; }

        private HttpClient _httpClient;
        private string _baseUrl;
        private Volume _volume;
        private static readonly int RecordSize = 12 + Voxel.BYTE_SIZE;

        // Loads ///////////////////////////////////////////////////////////
        private sealed class LoadRequest
        {
            public string Key;
            public (int x, int y, int z) Pos;
            public int Generation;
            public int Attempts;
            public float NotBefore;
        }

        // LoadChunk is called from the chunks' data jobs, on worker threads
        private readonly ConcurrentQueue<LoadRequest> _incoming = new();
        private readonly List<LoadRequest> _queue = new();
        private int _loadsInFlight;
        private float _batchTimer;

        // Saves ///////////////////////////////////////////////////////////
        private sealed class SaveSlot
        {
            public string Key;
            public byte[] Payload;
            public bool Dirty;
            public bool InFlight;
            public int Attempts;
            public float NotBefore;
        }

        private readonly Dictionary<string, SaveSlot> _saves = new();
        private int _savesInFlight;

        // Results come back from tasks as work for the main thread
        private readonly ConcurrentQueue<Action> _completions = new();
        private float _lastLog;

        private void OnEnable()
        {
            _baseUrl = (BaseURL ?? string.Empty).TrimEnd('/');
            _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(Mathf.Max(1f, RequestTimeoutSeconds)) };
            _volume = GetComponent<Volume>();
        }

        private void OnDisable()
        {
            _httpClient?.Dispose();
            _httpClient = null;
        }

        private string KeyFor(Volume vol, int x, int y, int z)
        {
            return $"{SpaceName}_{vol.Identifier.Replace("{", "").Replace("}", "")}_{x}_{y}_{z}";
        }

        // I_VoxelDataPersister ////////////////////////////////////////////
        public bool SaveChunk(Volume vol, int x, int y, int z, byte[] data)
        {
            string key = KeyFor(vol, x, y, z);

            byte[] payload = new byte[12 + data.Length];
            Buffer.BlockCopy(BitConverter.GetBytes(x), 0, payload, 0, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(y), 0, payload, 4, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(z), 0, payload, 8, 4);
            Buffer.BlockCopy(data, 0, payload, 12, data.Length);

            lock (_saves)
            {
                if (!_saves.TryGetValue(key, out SaveSlot slot))
                    _saves[key] = slot = new SaveSlot { Key = key };
                // Newest data replaces what hasn't been sent; what is in flight finishes first
                slot.Payload = payload;
                slot.Dirty = true;
                if (!slot.InFlight)
                    slot.NotBefore = 0f;
            }

            // Straight away, so that a save made as the app pauses is on its way before anything else happens
            if (Volume.IsMainThread)
                StartDueSaves(Time.unscaledTime);
            return true;
        }

        public bool LoadChunk(Volume vol, int x, int y, int z)
        {
            Chunk chunk = vol.GetChunk((x, y, z));
            if (!chunk)
                return false;

            _incoming.Enqueue(new LoadRequest { Key = KeyFor(vol, x, y, z), Pos = (x, y, z), Generation = chunk.Generation });
            return true;
        }

        // Main thread /////////////////////////////////////////////////////
        private void Update()
        {
            float now = Time.unscaledTime;

            while (_completions.TryDequeue(out Action done))
            {
                try { done(); }
                catch (Exception e) { Debug.LogException(e); }
            }

            while (_incoming.TryDequeue(out LoadRequest r))
                _queue.Add(r);

            _batchTimer += Time.unscaledDeltaTime;
            if (_batchTimer >= BatchGetInterval && _loadsInFlight < MaxConcurrentLoads && _queue.Count > 0)
            {
                _batchTimer = 0f;
                StartLoadBatch(now);
            }

            StartDueSaves(now);
        }

        private bool IsCurrent(LoadRequest r)
        {
            Chunk c = _volume != null ? _volume.GetChunk(r.Pos) : null;
            return c != null && c.Generation == r.Generation;
        }

        private void StartLoadBatch(float now)
        {
            var batch = new List<LoadRequest>();
            var keys = new StringBuilder();
            int urlBudget = Mathf.Max(256, MaxBatchUrlLength - _baseUrl.Length - 16);

            for (int i = 0; i < _queue.Count && batch.Count < BatchGetSize;)
            {
                LoadRequest r = _queue[i];
                if (!IsCurrent(r))
                {
                    // The chunk has moved on to another position; it asked again for that one
                    _queue.RemoveAt(i);
                    continue;
                }
                if (r.NotBefore > now)
                {
                    i++;
                    continue;
                }
                if (batch.Count > 0 && keys.Length + r.Key.Length + 1 > urlBudget)
                    break;

                if (batch.Count > 0)
                    keys.Append(',');
                keys.Append(r.Key);
                batch.Add(r);
                _queue.RemoveAt(i);
            }

            if (batch.Count == 0)
                return;

            _loadsInFlight++;
            string url = $"{_baseUrl}/{keys}";
            _ = RunLoad(batch, url);
        }

        private async Task RunLoad(List<LoadRequest> batch, string url)
        {
            byte[] body = null;
            string error = null;
            try
            {
                HttpClient client = _httpClient;
                if (client == null)
                    throw new ObjectDisposedException(nameof(BanterPersister));
                using (HttpResponseMessage response = await client.GetAsync(url).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    body = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            _completions.Enqueue(() => FinishLoad(batch, body, error));
        }

        private void FinishLoad(List<LoadRequest> batch, byte[] body, string error)
        {
            _loadsInFlight--;

            if (body == null)
            {
                LoadFailures++;
                Log($"Loading {batch.Count} chunks failed ({error}); retrying");
                foreach (LoadRequest r in batch)
                    Retry(r);
                return;
            }

            var byPos = new Dictionary<(int x, int y, int z), List<LoadRequest>>();
            foreach (LoadRequest r in batch)
            {
                if (!byPos.TryGetValue(r.Pos, out var list))
                    byPos[r.Pos] = list = new List<LoadRequest>();
                list.Add(r);
            }
            var settled = new HashSet<LoadRequest>();

            void Answer(LoadRequest r, byte[] data)
            {
                if (!settled.Add(r))
                    return;
                Chunk c = _volume != null ? _volume.GetChunk(r.Pos) : null;
                if (c != null && c.Generation == r.Generation)
                    c.CompletePersistedLoad(r.Generation, data);
            }

            void Fail(LoadRequest r)
            {
                if (!settled.Add(r))
                    return;
                LoadFailures++;
                Retry(r);
            }

            try
            {
                // One record for each chunk asked for, in order: a length, then that many bytes (0 for nothing saved)
                using (var stream = new MemoryStream(body))
                using (var reader = new BinaryReader(stream))
                {
                    int i = 0;
                    while (stream.Position < stream.Length)
                    {
                        if (stream.Length - stream.Position < 4)
                            throw new InvalidDataException("truncated record length");
                        int l = reader.ReadInt32();
                        if (l < 0 || l > stream.Length - stream.Position)
                            throw new InvalidDataException($"record {i} claims {l} bytes with {stream.Length - stream.Position} left");

                        byte[] data = l == 0 ? null : reader.ReadBytes(l);
                        LoadRequest positional = i < batch.Count ? batch[i] : null;
                        i++;

                        if (l == 0)
                        {
                            if (positional != null)
                                Answer(positional, null);
                        }
                        else if (l % RecordSize == 0)
                        {
                            // Old format, with no header: it belongs to the chunk asked for at this place in the reply.
                            // It's saved back in the new format.
                            if (positional == null)
                                continue;
                            if (IsCurrent(positional))
                                SaveChunk(_volume, positional.Pos.x, positional.Pos.y, positional.Pos.z, data);
                            Answer(positional, data);
                        }
                        else if (l >= 12 && (l - 12) % RecordSize == 0)
                        {
                            var pos = (BitConverter.ToInt32(data, 0), BitConverter.ToInt32(data, 4), BitConverter.ToInt32(data, 8));
                            byte[] stripped = new byte[l - 12];
                            Buffer.BlockCopy(data, 12, stripped, 0, l - 12);
                            if (byPos.TryGetValue(pos, out var list))
                            {
                                foreach (LoadRequest r in list)
                                    Answer(r, stripped);
                            }
                            else
                            {
                                Log($"Reply held a chunk nobody asked for: {pos}");
                                if (positional != null)
                                    Fail(positional);
                            }
                        }
                        else
                        {
                            Log($"Reply record of {l} bytes isn't a chunk record");
                            if (positional != null)
                                Fail(positional);
                        }
                    }
                }
            }
            catch (Exception e)
            {
                // Don't trust what is left of a reply that doesn't parse: those chunks ask again
                LoadFailures++;
                Log($"Reply didn't parse ({e.Message}); retrying the chunks it left unanswered");
                foreach (LoadRequest r in batch)
                    Fail(r);
                return;
            }

            // A reply can leave out the chunks that have nothing saved
            foreach (LoadRequest r in batch)
            {
                if (settled.Contains(r))
                    continue;
                if (RequireRecordForEveryKey)
                    Fail(r);
                else
                    Answer(r, null);
            }
        }

        private void Retry(LoadRequest r)
        {
            r.Attempts++;
            float delay = Mathf.Min(RetryDelayMax, RetryDelayMin * Mathf.Pow(2f, Mathf.Min(r.Attempts - 1, 10)));
            r.NotBefore = Time.unscaledTime + delay;

            Chunk c = _volume != null ? _volume.GetChunk(r.Pos) : null;
            if (c == null || c.Generation != r.Generation)
                return;
            c.FailPersistedLoad(r.Generation);
            _queue.Add(r);
        }

        private void StartDueSaves(float now)
        {
            List<SaveSlot> due = null;
            lock (_saves)
            {
                foreach (SaveSlot slot in _saves.Values)
                {
                    if (_savesInFlight + (due?.Count ?? 0) >= MaxConcurrentSaves)
                        break;
                    if (slot.Dirty && !slot.InFlight && slot.NotBefore <= now)
                        (due ??= new List<SaveSlot>()).Add(slot);
                }

                if (due == null)
                    return;
                foreach (SaveSlot slot in due)
                {
                    slot.InFlight = true;
                    slot.Dirty = false;
                    _savesInFlight++;
                }
            }

            foreach (SaveSlot slot in due)
            {
                byte[] payload;
                lock (_saves)
                    payload = slot.Payload;
                _ = RunSave(slot, payload);
            }
        }

        private async Task RunSave(SaveSlot slot, byte[] payload)
        {
            string error = null;
            try
            {
                HttpClient client = _httpClient;
                if (client == null)
                    throw new ObjectDisposedException(nameof(BanterPersister));
                using (var content = new ByteArrayContent(payload))
                {
                    content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
                    using (HttpResponseMessage response = await client.PostAsync($"{_baseUrl}/save/{slot.Key}", content).ConfigureAwait(false))
                        response.EnsureSuccessStatusCode();
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            _completions.Enqueue(() => FinishSave(slot, error));
        }

        private void FinishSave(SaveSlot slot, string error)
        {
            lock (_saves)
            {
                _savesInFlight--;
                slot.InFlight = false;
                if (error == null)
                {
                    slot.Attempts = 0;
                    // Nothing newer is waiting: the server has what the chunk has
                    if (!slot.Dirty)
                        _saves.Remove(slot.Key);
                    return;
                }

                // Send again (newest data), after a wait that grows
                SaveFailures++;
                slot.Attempts++;
                slot.Dirty = true;
                slot.NotBefore = Time.unscaledTime + Mathf.Min(RetryDelayMax, RetryDelayMin * Mathf.Pow(2f, Mathf.Min(slot.Attempts - 1, 10)));
            }
            Log($"Saving {slot.Key} failed ({error}); retrying");
        }

        private void Log(string message)
        {
            // (A server that is down would otherwise fill the log)
            if (Time.unscaledTime - _lastLog < 5f)
                return;
            _lastLog = Time.unscaledTime;
            Debug.LogWarning($"BanterPersister: {message}");
        }
    }
}
