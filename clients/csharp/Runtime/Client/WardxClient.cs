using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Wardx
{
    public sealed class WardxClient : IDisposable
    {
        readonly Settings _settings;
        readonly bool _enabled;
        static readonly TimerToken DisabledTimer = new TimerToken(_ => { });
        readonly WardxCore _core;
        readonly ISyncTransport _transport;
        readonly Func<long> _readRssBytes;
        readonly SdkIdentity _sdk;
        readonly object _gate = new object();
        readonly object _lifecycleGate = new object();
        readonly SemaphoreSlim _syncLock = new SemaphoreSlim(1, 1);
        readonly object _syncQueueGate = new object();
        Task _syncTail = Task.CompletedTask;
        PendingSync _queuedSync;
        readonly object _snapshotQueueGate = new object();
        Task _snapshotTail = Task.CompletedTask;
        TaskCompletionSource<bool> _queuedSnapshot;

        sealed class PendingSync
        {
            public SyncFlags Flags;
            public readonly TaskCompletionSource<bool> Completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        readonly string _instanceId;
        readonly string _sessionId;
        Action _stopScheduler;
        bool _stopped;
        Task _shutdownTask;
        Dictionary<string, object> _attributes;
        string _configContext;

        public LogApi Log { get; }
        public ConfigApi Config { get; }
        public ExperimentApi Experiment { get; }

        internal WardxClient(Settings settings, ISyncTransport transport, Func<long> readRssBytes, SdkIdentity sdk)
        {
            _settings = settings;
            _enabled = settings.Enabled;
            Log = new LogApi(this);
            Config = new ConfigApi(this);
            Experiment = new ExperimentApi(this);
            if (!_enabled) return;
            _attributes = CopyAttributes(settings.Attributes ?? new Dictionary<string, object>());
            _core = new WardxCore(settings);
            _transport = transport;
            _readRssBytes = readRssBytes ?? (() => 0);
            _sdk = sdk;
            _instanceId = Ids.Ulid();
            _sessionId = Ids.Ulid();
            if (settings.ConfigPath != null) RestoreConfig();
        }

        internal void AttachScheduler(Action stopScheduler)
        {
            _stopScheduler = stopScheduler;
        }

        internal WardxCore Core => _core;
        internal bool Enabled => _enabled;

        public void SetAttributes(IReadOnlyDictionary<string, object> attributes)
        {
            if (!_enabled) return;
            var copy = CopyAttributes(attributes);
            lock (_gate) _attributes = copy;
        }

        static Dictionary<string, object> CopyAttributes(IReadOnlyDictionary<string, object> attributes)
        {
            if (attributes == null) throw new ArgumentException("attributes must be an object");
            var copy = new Dictionary<string, object>();
            foreach (var pair in attributes)
            {
                if (string.IsNullOrEmpty(pair.Key)) throw new ArgumentException("attributes keys must be non-empty strings");
                var value = pair.Value;
                var number = value is byte || value is sbyte || value is short || value is ushort ||
                    value is int || value is uint || value is long || value is ulong ||
                    value is float || value is double || value is decimal;
                if (!(value is string) && !(value is bool) && !number)
                    throw new ArgumentException("attributes values must be strings, finite numbers, or booleans");
                if (number)
                {
                    var numeric = Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture);
                    if (double.IsNaN(numeric) || double.IsInfinity(numeric))
                        throw new ArgumentException("attributes values must be finite numbers");
                }
                copy.Add(pair.Key, value);
            }
            return copy;
        }

        public static WardxClient Create(WardxOptions options)
        {
            var settings = Settings.Resolve(options);
            if (!settings.Enabled) return new WardxClient(settings, null, null, null);
#if UNITY_5_3_OR_NEWER
            return UnityBootstrap.Start(settings);
#else
            return DotnetBootstrap.Start(settings);
#endif
        }

        public static WardxClient Create(WardxOptions options, ISyncTransport transport)
        {
            return new WardxClient(Settings.Resolve(options), transport, () => 0, DefaultIdentity());
        }

        static SdkIdentity DefaultIdentity()
        {
#if UNITY_5_3_OR_NEWER
            return new SdkIdentity { Name = "wardx-unity", Version = SdkDefaults.Version, Platform = "unity", Os = UnityBootstrap.OsName() };
#else
            return new SdkIdentity { Name = "wardx-csharp", Version = SdkDefaults.Version, Platform = "csharp", Os = DotnetBootstrap.OsName() };
#endif
        }

        public ICounter Counter<TName>(TName name, IReadOnlyDictionary<string, object> dims = null) where TName : struct, Enum
        {
            if (!_enabled) return NoopCounter.Instance;
            return Counter(EnumNames.Resolve(name), dims);
        }

        public ICounter Counter(string name, IReadOnlyDictionary<string, object> dims = null)
        {
            if (!_enabled) return NoopCounter.Instance;
            lock (_gate) return new LockedCounter(_gate, _core.Counter(name, dims));
        }

        public IGauge Gauge<TName>(TName name, IReadOnlyDictionary<string, object> dims = null) where TName : struct, Enum
        {
            if (!_enabled) return NoopGauge.Instance;
            return Gauge(EnumNames.Resolve(name), dims);
        }

        public IGauge Gauge(string name, IReadOnlyDictionary<string, object> dims = null)
        {
            if (!_enabled) return NoopGauge.Instance;
            lock (_gate) return new LockedGauge(_gate, _core.Gauge(name, dims));
        }

        public IHistogram Histogram<TName>(TName name, IReadOnlyDictionary<string, object> dims = null, double[] buckets = null) where TName : struct, Enum
        {
            if (!_enabled) return NoopHistogram.Instance;
            return Histogram(EnumNames.Resolve(name), dims, buckets);
        }

        public IHistogram Histogram(string name, IReadOnlyDictionary<string, object> dims = null, double[] buckets = null)
        {
            if (!_enabled) return NoopHistogram.Instance;
            lock (_gate) return new LockedHistogram(_gate, _core.Histogram(name, dims, buckets));
        }

        public IDistinct Distinct<TName>(TName name, IReadOnlyDictionary<string, object> dims = null) where TName : struct, Enum
        {
            if (!_enabled) return NoopDistinct.Instance;
            return Distinct(EnumNames.Resolve(name), dims);
        }

        public IDistinct Distinct(string name, IReadOnlyDictionary<string, object> dims = null)
        {
            if (!_enabled) return NoopDistinct.Instance;
            lock (_gate) return new LockedDistinct(_gate, _core.Distinct(name, dims));
        }

        public ICounter RetainedCounter<TName>(TName name, IReadOnlyDictionary<string, object> dims = null) where TName : struct, Enum
        {
            if (!_enabled) return NoopCounter.Instance;
            return RetainedCounter(EnumNames.Resolve(name), dims);
        }

        /// <summary>
        /// A counter persisted to retainedPath until a sync delivers it, reported in that sync's window.
        /// </summary>
        public ICounter RetainedCounter(string name, IReadOnlyDictionary<string, object> dims = null)
        {
            if (!_enabled) return NoopCounter.Instance;
            lock (_gate) return new LockedCounter(_gate, _core.RetainedCounter(name, dims));
        }

        public IDistinct RetainedDistinct<TName>(TName name, IReadOnlyDictionary<string, object> dims = null) where TName : struct, Enum
        {
            if (!_enabled) return NoopDistinct.Instance;
            return RetainedDistinct(EnumNames.Resolve(name), dims);
        }

        /// <summary>
        /// A distinct persisted to retainedPath until a sync delivers it, reported in that sync's window.
        /// </summary>
        public IDistinct RetainedDistinct(string name, IReadOnlyDictionary<string, object> dims = null)
        {
            if (!_enabled) return NoopDistinct.Instance;
            lock (_gate) return new LockedDistinct(_gate, _core.RetainedDistinct(name, dims));
        }

        public TimerToken Timer<TName>(TName name, IReadOnlyDictionary<string, object> dims = null) where TName : struct, Enum
        {
            if (!_enabled) return DisabledTimer;
            return Timer(EnumNames.Resolve(name), dims);
        }

        public TimerToken Timer(string name, IReadOnlyDictionary<string, object> dims = null)
        {
            if (!_enabled) return DisabledTimer;
            var start = Stopwatch.GetTimestamp();
            return new TimerToken(endDims =>
            {
                var duration = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
                lock (_gate)
                {
                    _core.Histogram(name, Dimensions.Merge(dims, endDims)).Observe(duration);
                }
            });
        }

        public void Event<TName>(TName name, IReadOnlyDictionary<string, object> attrs = null) where TName : struct, Enum
        {
            if (!_enabled) return;
            Event(EnumNames.Resolve(name), attrs);
        }

        public void Event(string name, IReadOnlyDictionary<string, object> attrs = null)
        {
            if (!_enabled) return;
            lock (_gate) _core.Event(name, attrs);
        }

        public void RetentionActivity(string userId, string channel = null)
        {
            if (!_enabled) return;
            lock (_gate) _core.RetentionActivity(userId, channel);
        }

        public void Conversion(string userId, string goal)
        {
            if (!_enabled) return;
            lock (_gate) _core.Conversion(userId, goal);
        }

        public void Identify(string subjectId)
        {
            if (!_enabled) return;
            lock (_gate) _core.Identify(subjectId);
        }

        public Task FlushAsync()
        {
            return EnqueueSync(new SyncFlags { Flush = true });
        }

        public Task ShutdownAsync()
        {
            if (!_enabled) return Task.CompletedTask;
            lock (_lifecycleGate)
            {
                if (_shutdownTask == null) _shutdownTask = ShutdownCoreAsync();
                return _shutdownTask;
            }
        }

        async Task ShutdownCoreAsync()
        {
            _stopped = true;
            _stopScheduler?.Invoke();
            await SettleCurrentSync().ConfigureAwait(false);
            using (var finalFlush = new CancellationTokenSource(_settings.HttpTimeoutMs))
            {
                try
                {
                    await RunSync(new SyncFlags { Flush = true }, finalFlush.Token).ConfigureAwait(false);
                }
                finally
                {
                    lock (_gate) _core.SaveRetained();
                    _transport.Close();
                }
            }
        }

        Task SettleCurrentSync()
        {
            lock (_syncQueueGate) return _syncTail;
        }

        public void Stop()
        {
            if (!_enabled) return;
            lock (_gate) _core.SaveRetained();
            lock (_lifecycleGate)
            {
                if (_stopped) return;
                _stopped = true;
                _stopScheduler?.Invoke();
                _transport.Close();
            }
        }

        public void Dispose()
        {
#if UNITY_5_3_OR_NEWER
            Stop();
#else
            ShutdownAsync().GetAwaiter().GetResult();
#endif
        }

        internal void AggregateTick()
        {
            if (!_enabled) return;
            lock (_lifecycleGate)
            {
                if (_stopped) return;
                _ = EnqueueSnapshot();
            }
        }

        internal void Suspend()
        {
            if (!_enabled) return;
            lock (_gate)
            {
                _core.Suspend();
                _core.SaveRetained();
            }
            lock (_lifecycleGate)
            {
                if (_stopped) return;
                _ = EnqueueSync(new SyncFlags { Flush = true });
            }
        }

        internal void Resume()
        {
            if (!_enabled) return;
            lock (_gate) _core.Resume();
        }

        internal Task EnqueueSnapshot()
        {
            if (!_enabled) return Task.CompletedTask;
            TaskCompletionSource<bool> pending;
            Task previous;
            lock (_snapshotQueueGate)
            {
                if (_queuedSnapshot != null) return _queuedSnapshot.Task;
                pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _queuedSnapshot = pending;
                previous = _snapshotTail;
                _snapshotTail = pending.Task;
            }
            _ = RunQueuedSnapshot(pending, previous);
            return pending.Task;
        }

        async Task RunQueuedSnapshot(TaskCompletionSource<bool> pending, Task previous)
        {
            try
            {
                await previous.ConfigureAwait(false);
                void Build()
                {
                    lock (_snapshotQueueGate) _queuedSnapshot = null;
                    var rss = _readRssBytes();
                    Frame frame;
                    lock (_gate)
                    {
                        _core.SaveRetained();
                        _core.RecordProcessRss(rss);
                        frame = _core.CaptureFrameIfDirty();
                    }
                    if (frame == null) return;
                    var batch = FrameBuilder.SplitToMaxBytes(frame, _settings.MaxFrameBytes, _settings.MaxEnvelopeItems);
                    lock (_gate) _core.CommitSnapshot(batch);
                    _core.TraceSnapshot(batch);
                }
#if UNITY_WEBGL && !UNITY_EDITOR
                Build();
#else
                await Task.Run(Build).ConfigureAwait(false);
#endif
            }
            catch
            {
                lock (_gate)
                {
                    _core.AbandonSnapshot();
                    _core.RecordSyncError();
                }
            }
            finally
            {
                lock (_snapshotQueueGate)
                {
                    if (ReferenceEquals(_queuedSnapshot, pending)) _queuedSnapshot = null;
                }
                pending.TrySetResult(true);
            }
        }

        internal Task EnqueueSync(SyncFlags flags)
        {
            if (!_enabled) return Task.CompletedTask;
            PendingSync pending;
            Task previous;
            lock (_lifecycleGate)
            {
                if (_stopped) return _shutdownTask ?? Task.CompletedTask;
                lock (_syncQueueGate)
                {
                    if (_queuedSync != null)
                    {
                        _queuedSync.Flags.Flush |= flags.Flush;
                        _queuedSync.Flags.Bootstrap |= flags.Bootstrap;
                        return _queuedSync.Completion.Task;
                    }
                    pending = new PendingSync { Flags = flags };
                    _queuedSync = pending;
                    previous = _syncTail;
                    _syncTail = pending.Completion.Task;
                }
            }
            _ = RunQueuedSync(pending, previous);
            return pending.Completion.Task;
        }

        async Task RunQueuedSync(PendingSync pending, Task previous)
        {
            try
            {
                await previous.ConfigureAwait(false);
                SyncFlags flags;
                lock (_syncQueueGate)
                {
                    _queuedSync = null;
                    flags = pending.Flags;
                }
                await RunBoundedSync(flags).ConfigureAwait(false);
            }
            catch
            {
                lock (_gate) _core.RecordSyncError();
            }
            finally
            {
                lock (_syncQueueGate)
                {
                    if (ReferenceEquals(_queuedSync, pending)) _queuedSync = null;
                }
                pending.Completion.TrySetResult(true);
            }
        }

        async Task RunBoundedSync(SyncFlags flags)
        {
            using (var timeout = new CancellationTokenSource(_settings.HttpTimeoutMs))
            {
                await RunSync(flags, timeout.Token).ConfigureAwait(false);
            }
        }

        async Task RunSync(SyncFlags flags, CancellationToken transportToken)
        {
            var acquired = false;
            try
            {
                await _syncLock.WaitAsync(transportToken).ConfigureAwait(false);
                acquired = true;
                if (_stopped && !flags.Flush) return;
                await SyncOnceInner(flags, transportToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                lock (_gate) _core.RecordSyncError();
            }
            catch
            {
                lock (_gate) _core.RecordSyncError();
            }
            finally
            {
                if (acquired) _syncLock.Release();
            }
        }

        async Task SyncOnceInner(SyncFlags flags, CancellationToken transportToken)
        {
            bool aligned;
            lock (_gate) aligned = _core.ClockAligned;
            var forced = flags.Flush || flags.Bootstrap;
            if (!await SendPending(flags, !aligned || forced, transportToken).ConfigureAwait(false)) return;
            if (aligned || !forced) return;
            lock (_gate) aligned = _core.ClockAligned;
            if (aligned) await SendPending(flags, false, transportToken).ConfigureAwait(false);
        }

        async Task<bool> SendPending(SyncFlags flags, bool sendEmpty, CancellationToken transportToken)
        {
            if (flags.Flush || flags.Bootstrap) await EnqueueSnapshot().ConfigureAwait(false);
            else
            {
                Task snapshot;
                lock (_snapshotQueueGate) snapshot = _snapshotTail;
                await snapshot.ConfigureAwait(false);
            }
            List<Frame> frames;
            lock (_gate) frames = _core.TakePendingFrames();
            var phase = flags.Bootstrap ? "bootstrap" : flags.Flush ? "flush" : "tick";
            if (sendEmpty || frames.Count > 0)
            {
                var sent = await PostFrames(phase, frames, transportToken).ConfigureAwait(false);
                if (!sent.Ok) return false;
            }
            return await SendRetained(phase, transportToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Retained frames travel in their own envelopes after the regular ones, so they can never
        /// take regular frames down with them. A permanent rejection drops the flight instead of
        /// retrying it on every sync.
        /// </summary>
        async Task<bool> SendRetained(string phase, CancellationToken transportToken)
        {
            FrameBatch retained;
            lock (_gate) retained = _core.CaptureRetainedFrames();
            if (retained == null) return true;
            _core.TraceSnapshot(retained);
            var settled = false;
            try
            {
                var sent = await PostFrames(phase, retained.Frames, transportToken).ConfigureAwait(false);
                settled = sent.Ok || IsPermanentRejection(sent.Status);
                return sent.Ok;
            }
            finally
            {
                lock (_gate)
                {
                    if (settled) _core.CommitRetained();
                    else _core.AbortRetained();
                }
            }
        }

        static bool IsPermanentRejection(int? status)
        {
            return status == 400 || status == 413 || status == 415;
        }

        async Task<(bool Ok, int? Status)> PostFrames(string phase, List<Frame> frames, CancellationToken transportToken)
        {
            var start = 0;
            do
            {
                var sent = await PostEnvelope(phase, frames, start, transportToken).ConfigureAwait(false);
                if (!sent.Ok) return (false, sent.Status);
                start = sent.End;
            } while (start < frames.Count);
            return (true, null);
        }

        async Task<(bool Ok, int End, int? Status)> PostEnvelope(string phase, List<Frame> frames, int start, CancellationToken transportToken)
        {
            var unsent = frames.Count - start;
            var count = unsent;
            var bytesUncompressed = 0;
            var bytesCompressed = 0;
            var started = Stopwatch.GetTimestamp();
            try
            {
                (byte[] Body, int Bytes, int End) Encode()
                {
                    transportToken.ThrowIfCancellationRequested();
                    var envelope = BuildEnvelope();
                    var baseBytes = Encoding.UTF8.GetByteCount(Json.Stringify(envelope));
                    var end = _core.EnvelopeEnd(frames, start, baseBytes);
                    var wireFrames = new List<object>(end - start);
                    for (var i = start; i < end; i++) wireFrames.Add(frames[i].ToWire());
                    envelope["frames"] = wireFrames;
                    var json = Json.Stringify(envelope);
                    var bytes = Encoding.UTF8.GetBytes(json);
                    return (Gzip.Compress(bytes), bytes.Length, end);
                }
#if UNITY_WEBGL && !UNITY_EDITOR
                var encoded = Encode();
#else
                var encoded = await Task.Run(Encode, transportToken).ConfigureAwait(false);
#endif
                count = encoded.End - start;
                var compressed = encoded.Body;
                bytesUncompressed = encoded.Bytes;
                bytesCompressed = compressed.Length;
                lock (_gate) _core.RecordSyncBytes(bytesUncompressed, bytesCompressed);
                transportToken.ThrowIfCancellationRequested();
                started = Stopwatch.GetTimestamp();
                var sentAt = Clock.UnixMs();
                var result = await WithCancellation(
                    _transport.PostAsync(compressed, transportToken),
                    transportToken
                ).ConfigureAwait(false);
                var receivedAt = Clock.UnixMs();
                var ms = (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
                if (!result.Ok)
                {
                    lock (_gate) _core.RecordSyncResult(false, unsent, ms);
                    TraceSync(phase, count, bytesUncompressed, bytesCompressed, ms, false, result.Status, false);
                    return (false, start, result.Status);
                }
                lock (_gate)
                {
                    ApplyResponse(result.Text, sentAt, receivedAt);
                    _core.RecordSyncResult(true, count, ms);
                }
                var applied = false;
                int? version = null;
                lock (_gate)
                {
                    version = _core.ConfigStore.Version;
                    applied = result.Text != null && result.Text.IndexOf("\"config\"", StringComparison.Ordinal) >= 0;
                }
                TraceSync(phase, count, bytesUncompressed, bytesCompressed, ms, true, result.Status, applied, version);
                return (true, encoded.End, result.Status);
            }
            catch (OperationCanceledException)
            {
                var ms = (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
                lock (_gate) _core.RecordSyncResult(false, unsent, ms);
                TraceSync(phase, count, bytesUncompressed, bytesCompressed, ms, false, null, false);
                return (false, start, null);
            }
            catch
            {
                var ms = (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
                lock (_gate) _core.RecordSyncResult(false, unsent, ms);
                TraceSync(phase, count, bytesUncompressed, bytesCompressed, ms, false, null, false);
                return (false, start, null);
            }
        }

        static async Task<T> WithCancellation<T>(Task<T> task, CancellationToken cancellationToken)
        {
            if (task.IsCompleted) return await task.ConfigureAwait(false);
            var canceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (cancellationToken.Register(() => canceled.TrySetResult(true)))
            {
                if (task != await Task.WhenAny(task, canceled.Task).ConfigureAwait(false))
                {
                    throw new OperationCanceledException(cancellationToken);
                }
            }
            return await task.ConfigureAwait(false);
        }

        Dictionary<string, object> BuildEnvelope()
        {
            int configVersion;
            string configContext;
            Dictionary<string, object> attributes;
            lock (_gate)
            {
                configVersion = _core.ConfigStore.Version;
                configContext = _configContext;
                attributes = _attributes;
            }
            var envelope = new Dictionary<string, object>
            {
                ["protocol"] = Protocol.Version,
                ["project"] = _settings.Project,
                ["sdk"] = new Dictionary<string, object>
                {
                    ["name"] = _sdk.Name,
                    ["version"] = _sdk.Version
                },
                ["client"] = new Dictionary<string, object>
                {
                    ["instanceId"] = _instanceId,
                    ["sessionId"] = _sessionId,
                    ["role"] = _settings.Role,
                    ["appVersion"] = _settings.AppVersion,
                    ["environment"] = _settings.Environment,
                    ["platform"] = _sdk.Platform,
                    ["os"] = _sdk.Os,
                    ["attributes"] = attributes
                },
                ["configVersion"] = configVersion,
                ["frames"] = new List<object>()
            };
            if (configContext != null) envelope["configContext"] = configContext;
            return envelope;
        }

        void ApplyResponse(string text, long sentAt, long receivedAt)
        {
            if (string.IsNullOrEmpty(text)) return;
            JsonNode json;
            try { json = Json.Parse(text); }
            catch { return; }
            if (json == null || !json.IsObject) return;
            var ok = json["ok"];
            if (ok == null || !ok.IsBool || !ok.BoolValue) return;
            var serverTime = json["serverTime"];
            if (serverTime == null || serverTime.Type != JsonNode.Kind.Number)
            {
                throw new InvalidOperationException("sync response is missing serverTime");
            }
            _core.AlignClock((long)serverTime.NumberValue, sentAt, receivedAt);
            var versionNode = json["configVersion"];
            if (versionNode != null && versionNode.Type == JsonNode.Kind.Number)
            {
                _core.RecordConfigVersion(versionNode.NumberValue);
            }
            if (ApplyConfig(json) && _settings.ConfigPath != null) ConfigCache.Save(_settings.ConfigPath, text);
        }

        bool ApplyConfig(JsonNode json)
        {
            var versionNode = json["configVersion"];
            var config = json["config"];
            if (config == null || !config.IsObject || versionNode == null || versionNode.Type != JsonNode.Kind.Number) return false;
            var valuesNode = config["values"];
            var values = valuesNode != null && valuesNode.IsObject ? valuesNode.ObjectNative() : new Dictionary<string, object>();
            _core.ApplyConfig((int)versionNode.NumberValue, values, ParseExperiments(config["experiments"]));
            _configContext = json["configContext"]?.StringValue;
            return true;
        }

        void RestoreConfig()
        {
            var cached = ConfigCache.Load(_settings.ConfigPath);
            if (cached == null) return;
            try
            {
                var json = Json.Parse(cached);
                if (json != null && json.IsObject) ApplyConfig(json);
            }
            catch (Exception error) when (error is FormatException || error is InvalidOperationException)
            {
                // A cache the SDK cannot apply is ignored; the next sync replaces it.
            }
        }

        static List<ExperimentDefinition> ParseExperiments(JsonNode node)
        {
            var list = new List<ExperimentDefinition>();
            if (node == null || node.Type != JsonNode.Kind.Array) return list;
            foreach (var item in node.ArrayValue)
            {
                if (item == null || !item.IsObject) continue;
                var experiment = new ExperimentDefinition
                {
                    Id = item["id"] != null ? item["id"].StringValue : null,
                    Enabled = item["enabled"] != null && item["enabled"].BoolValue,
                    Allocation = item["allocation"] != null ? item["allocation"].NumberValue : 0,
                    Salt = item["salt"] != null ? item["salt"].StringValue : null,
                    GoalMetric = item["goalMetric"] != null ? item["goalMetric"].StringValue : null,
                    Variants = ParseVariants(item["variants"])
                };
                if (item.Has("primaryMetric") && item["primaryMetric"].Type == JsonNode.Kind.String)
                {
                    experiment.PrimaryMetric = item["primaryMetric"].StringValue;
                }
                list.Add(experiment);
            }
            return list;
        }

        static List<VariantDefinition> ParseVariants(JsonNode node)
        {
            var list = new List<VariantDefinition>();
            if (node == null || node.Type != JsonNode.Kind.Array) return list;
            foreach (var item in node.ArrayValue)
            {
                if (item == null || !item.IsObject) continue;
                list.Add(new VariantDefinition
                {
                    Key = item["key"] != null ? item["key"].StringValue : null,
                    Weight = item["weight"] != null ? item["weight"].NumberValue : 0,
                    Values = item["values"] != null && item["values"].IsObject
                        ? item["values"].ObjectNative()
                        : new Dictionary<string, object>()
                });
            }
            return list;
        }

        void TraceSync(string phase, int frames, int bytesUncompressed, int bytesCompressed, double ms, bool ok, int? status, bool applied, int? configVersion = null)
        {
            TracerEmit.Sync(_settings.Tracer, new SyncRecord
            {
                Phase = phase,
                Frames = frames,
                BytesUncompressed = bytesUncompressed,
                BytesCompressed = bytesCompressed,
                Ms = ms,
                Ok = ok,
                Status = status,
                ConfigVersion = configVersion,
                AppliedConfig = applied
            });
        }

        internal object ConfigGet(string key, object fallback, string subjectId)
        {
            if (!_enabled) return fallback;
            lock (_gate) return _core.ConfigGet(key, fallback, subjectId);
        }

        internal T ConfigGet<T>(string key, T fallback, string subjectId)
        {
            if (!_enabled) return fallback;
            lock (_gate) return _core.ConfigGet(key, fallback, subjectId);
        }

        internal void Goal(string name, string subjectId, object value)
        {
            if (!_enabled) return;
            lock (_gate) _core.ExperimentGoal(name, subjectId, value);
        }

        internal void WriteLog(string level, string message, IReadOnlyDictionary<string, object> attrs)
        {
            if (!_enabled) return;
            lock (_gate) _core.WriteLog(level, message, attrs);
        }
    }

    sealed class LockedCounter : ICounter
    {
        readonly object _gate;
        readonly ICounter _inner;

        public LockedCounter(object gate, ICounter inner)
        {
            _gate = gate;
            _inner = inner;
        }

        public void Inc()
        {
            lock (_gate) _inner.Inc();
        }

        public void Add(double n)
        {
            lock (_gate) _inner.Add(n);
        }
    }

    sealed class LockedGauge : IGauge
    {
        readonly object _gate;
        readonly IGauge _inner;

        public LockedGauge(object gate, IGauge inner)
        {
            _gate = gate;
            _inner = inner;
        }

        public void Set(double value)
        {
            lock (_gate) _inner.Set(value);
        }
    }

    sealed class LockedHistogram : IHistogram
    {
        readonly object _gate;
        readonly IHistogram _inner;

        public LockedHistogram(object gate, IHistogram inner)
        {
            _gate = gate;
            _inner = inner;
        }

        public void Observe(double value)
        {
            Observe(value, null);
        }

        public void Observe(double value, IReadOnlyDictionary<string, object> attrs)
        {
            lock (_gate) _inner.Observe(value, attrs);
        }
    }

    sealed class LockedDistinct : IDistinct
    {
        readonly object _gate;
        readonly IDistinct _inner;

        public LockedDistinct(object gate, IDistinct inner)
        {
            _gate = gate;
            _inner = inner;
        }

        public void Add(string identifier)
        {
            lock (_gate) _inner.Add(identifier);
        }
    }

    public struct SyncFlags
    {
        public bool Bootstrap;
        public bool Flush;
    }

    public sealed class ConfigApi
    {
        readonly WardxClient _client;

        internal ConfigApi(WardxClient client)
        {
            _client = client;
        }

        public T Get<TKey, T>(TKey key, T fallback, string subjectId = null) where TKey : struct, Enum
        {
            if (!_client.Enabled) return fallback;
            return Get(EnumNames.Resolve(key), fallback, subjectId);
        }

        public T Get<T>(string key, T fallback, string subjectId = null)
        {
            return _client.ConfigGet(key, fallback, subjectId);
        }
    }

    public sealed class ExperimentApi
    {
        readonly WardxClient _client;

        internal ExperimentApi(WardxClient client)
        {
            _client = client;
        }

        public void Goal<TName>(TName name, string subjectId = null, object value = null) where TName : struct, Enum
        {
            if (!_client.Enabled) return;
            Goal(EnumNames.Resolve(name), subjectId, value);
        }

        public void Goal(string name, string subjectId = null, object value = null)
        {
            _client.Goal(name, subjectId, value);
        }
    }

    public sealed class LogApi
    {
        readonly WardxClient _client;

        internal LogApi(WardxClient client)
        {
            _client = client;
        }

        public void Debug<TName>(TName message, IReadOnlyDictionary<string, object> attrs = null) where TName : struct, Enum
        {
            if (!_client.Enabled) return;
            Debug(EnumNames.Resolve(message), attrs);
        }

        public void Debug(string message, IReadOnlyDictionary<string, object> attrs = null)
        {
            _client.WriteLog("debug", message, attrs);
        }

        public void Info<TName>(TName message, IReadOnlyDictionary<string, object> attrs = null) where TName : struct, Enum
        {
            if (!_client.Enabled) return;
            Info(EnumNames.Resolve(message), attrs);
        }

        public void Info(string message, IReadOnlyDictionary<string, object> attrs = null)
        {
            _client.WriteLog("info", message, attrs);
        }

        public void Warn<TName>(TName message, IReadOnlyDictionary<string, object> attrs = null) where TName : struct, Enum
        {
            if (!_client.Enabled) return;
            Warn(EnumNames.Resolve(message), attrs);
        }

        public void Warn(string message, IReadOnlyDictionary<string, object> attrs = null)
        {
            _client.WriteLog("warn", message, attrs);
        }

        public void Error<TName>(TName message, IReadOnlyDictionary<string, object> attrs = null) where TName : struct, Enum
        {
            if (!_client.Enabled) return;
            Error(EnumNames.Resolve(message), attrs);
        }

        public void Error(string message, IReadOnlyDictionary<string, object> attrs = null)
        {
            _client.WriteLog("error", message, attrs);
        }
    }
}
