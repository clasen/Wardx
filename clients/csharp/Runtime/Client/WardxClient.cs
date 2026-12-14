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
        readonly InstrumentationGate _gate;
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
            public bool? LossBeforeSharedBatch;
            public readonly TaskCompletionSource<bool> Completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        readonly string _instanceId;
        readonly string _sessionId;
        Action _stopScheduler;
        bool _stopped;
        Task<bool> _shutdownTask;
        bool _shutdownFinished;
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
            _gate = new InstrumentationGate(settings.Tracer);
            _core = new WardxCore(settings, settings.Tracer == null ? null : _gate);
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
                using (_gate.Enter())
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
            var copy = BufferedAttributes.Copy(attrs);
            using (_gate.Enter()) _core.PushOwnedEvent(name, copy);
        }

        public void RetentionActivity(string userId, string channel = null)
        {
            if (!_enabled) return;
            using (_gate.Enter()) _core.RetentionActivity(userId, channel);
        }

        public void Conversion(string userId, string goal)
        {
            if (!_enabled) return;
            using (_gate.Enter()) _core.Conversion(userId, goal);
        }

        public void Identify(string subjectId)
        {
            if (!_enabled) return;
            lock (_gate) _core.Identify(subjectId);
        }

        /// <summary>Returns false if the sync fails or local telemetry was lost since the previous flush.</summary>
        public Task<bool> FlushAsync()
        {
            var flush = EnqueueSync(new SyncFlags { Flush = true });
            if (ReferenceEquals(flush, _shutdownTask))
            {
                lock (_gate)
                {
                    if (_shutdownFinished && _core.HasUnsentData) return Task.FromResult(false);
                }
            }
            return flush;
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

        async Task<bool> ShutdownCoreAsync()
        {
            _stopped = true;
            _stopScheduler?.Invoke();
            await SettleCurrentSync().ConfigureAwait(false);
            using (var finalFlush = new CancellationTokenSource(_settings.HttpTimeoutMs))
            {
                bool delivered;
                try
                {
                    var flags = new SyncFlags { Flush = true };
                    delivered = await RunSync(flags, finalFlush.Token).ConfigureAwait(false);
                    // Bound late writes to one extra drain within the original shutdown deadline.
                    bool drain;
                    lock (_gate) drain = _core.HasUnsentData;
                    if (drain) delivered &= await RunSync(flags, finalFlush.Token).ConfigureAwait(false);
                }
                finally
                {
                    lock (_gate) _core.CloseRetained();
                    _transport.Close();
                }
                lock (_gate)
                {
                    _shutdownFinished = true;
                    return delivered && !_core.HasUnsentData;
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
            lock (_gate) _core.CloseRetained();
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
                    var batch = FrameBuilder.SplitToMaxBytes(frame, _settings.MaxFrameBytes, _settings.MaxEnvelopeItems,
                        _settings.MaxEnvelopeBytes - Json.Utf8ByteLength(BuildEnvelope()));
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

        internal Task<bool> EnqueueSync(SyncFlags flags)
        {
            if (!_enabled) return Task.FromResult(true);
            PendingSync pending;
            Task previous;
            lock (_lifecycleGate)
            {
                if (_stopped) return _shutdownTask ?? Task.FromResult(false);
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
            var delivered = false;
            try
            {
                await previous.ConfigureAwait(false);
                SyncFlags flags;
                lock (_syncQueueGate)
                {
                    _queuedSync = null;
                    flags = pending.Flags;
                }
                delivered = await RunBoundedSync(flags).ConfigureAwait(false);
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
                pending.Completion.TrySetResult(delivered);
            }
        }

        async Task<bool> RunBoundedSync(SyncFlags flags)
        {
            using (var timeout = new CancellationTokenSource(_settings.HttpTimeoutMs))
            {
                return await RunSync(flags, timeout.Token).ConfigureAwait(false);
            }
        }

        async Task<bool> RunSync(SyncFlags flags, CancellationToken transportToken)
        {
            var acquired = false;
            var delivered = false;
            try
            {
                await _syncLock.WaitAsync(transportToken).ConfigureAwait(false);
                acquired = true;
                if (_stopped && !flags.Flush) return false;
                delivered = await SyncOnceInner(flags, transportToken).ConfigureAwait(false);
            }
            catch
            {
                lock (_gate) _core.RecordSyncError();
            }
            finally
            {
                if (acquired) _syncLock.Release();
            }
            if (!flags.Flush) return delivered;
            bool? earlierLoss;
            lock (_syncQueueGate) earlierLoss = _queuedSync?.LossBeforeSharedBatch;
            lock (_gate) return !_core.TakeDeliveryLoss(preserve: earlierLoss.HasValue) && earlierLoss != true && delivered;
        }

        // Only losses from the first shared batch onward belong to both flushes.
        void MarkSharedBatch()
        {
            lock (_syncQueueGate)
            {
                if (_queuedSync?.Flags.Flush == true && !_queuedSync.LossBeforeSharedBatch.HasValue)
                    _queuedSync.LossBeforeSharedBatch = _core.TakeDeliveryLoss();
            }
        }

        async Task<bool> SyncOnceInner(SyncFlags flags, CancellationToken transportToken)
        {
            bool aligned;
            lock (_gate) aligned = _core.ClockAligned;
            var forced = flags.Flush || flags.Bootstrap;
            if (!await SendPending(flags, !aligned || forced, transportToken).ConfigureAwait(false)) return false;
            if (aligned || !forced) return true;
            lock (_gate) aligned = _core.ClockAligned;
            return aligned && await SendPending(flags, false, transportToken).ConfigureAwait(false);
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
            lock (_gate)
            {
                if (flags.Flush) MarkSharedBatch();
                frames = _core.TakePendingFrames();
            }
            var phase = flags.Bootstrap ? "bootstrap" : flags.Flush ? "flush" : "tick";
            if (sendEmpty || frames.Count > 0)
            {
                var sent = await PostFrames(phase, frames, transportToken).ConfigureAwait(false);
                if (!sent.Ok) return false;
            }
            return await SendRetained(phase, flags.Flush, transportToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Retained frames travel in their own envelopes after the regular ones, so they can never
        /// take regular frames down with them. Only a permanently rejected envelope is discarded.
        /// </summary>
        async Task<bool> SendRetained(string phase, bool flush, CancellationToken transportToken)
        {
            FrameBatch retained;
            if (_settings.RetainedPath == null) return true;
            var envelopeBytes = Json.Utf8ByteLength(BuildEnvelope());
            lock (_gate)
            {
                if (flush && _core.HasPendingRetained) MarkSharedBatch();
                retained = _core.CaptureRetainedFrames(envelopeBytes);
                if (retained == null) return !_core.HasPendingRetained;
            }
            var settled = false;
            try
            {
                _core.TraceSnapshot(retained);
                var frames = retained.Frames;
                var start = 0;
                while (start < frames.Count)
                {
                    var sent = await PostEnvelope(phase, frames, start, transportToken).ConfigureAwait(false);
                    if (!sent.Ok && !IsPermanentRejection(sent.Status)) return false;
                    start = sent.End;
                    settled = start == frames.Count;
                    if (!settled)
                    {
                        lock (_gate) _core.SaveRemainingRetained(frames, start);
                    }
                    if (!sent.Ok) return false;
                }
                return true;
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
                if (sent.Oversized)
                {
                    lock (_gate) WardxCore.LoseFrames(frames, start, start + 1);
                    start++;
                    continue;
                }
                if (!sent.Ok)
                {
                    lock (_gate) WardxCore.LoseFrames(frames, start, frames.Count);
                    return (false, sent.Status);
                }
                start = sent.End;
            } while (start < frames.Count);
            return (true, null);
        }

        async Task<(bool Ok, int End, int? Status, bool Oversized)> PostEnvelope(string phase, List<Frame> frames, int start, CancellationToken transportToken)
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
                    var baseBytes = Json.Utf8ByteLength(envelope);
                    var end = _core.EnvelopeEnd(frames, start, baseBytes);
                    if (end == start && unsent > 0) return (null, 0, start);
                    // Each response can invalidate evidence in the remaining envelopes.
                    lock (_gate)
                    {
                        for (var i = start; i < end; i++) _core.FilterSealedEvents(frames[i]);
                    }
                    var wireFrames = new List<object>(end - start);
                    for (var i = start; i < end; i++) wireFrames.Add(frames[i].ToWire());
                    envelope["frames"] = wireFrames;
                    var json = Json.Stringify(envelope);
                    var bytes = Encoding.UTF8.GetBytes(json);
                    if (bytes.Length > _settings.MaxEnvelopeBytes) throw new InvalidOperationException("envelope exceeds maxEnvelopeBytes");
                    return (Gzip.Compress(bytes), bytes.Length, end);
                }
#if UNITY_WEBGL && !UNITY_EDITOR
                var encoded = Encode();
#else
                var encoded = await Task.Run(Encode, transportToken).ConfigureAwait(false);
#endif
                if (encoded.Body == null)
                {
                    lock (_gate) _core.RecordSyncResult(false, 1, 0);
                    return (false, start, null, true);
                }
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
                    return (false, encoded.End, result.Status, false);
                }
                bool applied;
                int version;
                lock (_gate)
                {
                    applied = ApplyResponse(result.Text, sentAt, receivedAt);
                    _core.RecordSyncResult(true, count, ms);
                    version = _core.ConfigStore.Version;
                }
                TraceSync(phase, count, bytesUncompressed, bytesCompressed, ms, true, result.Status, applied, version);
                return (true, encoded.End, result.Status, false);
            }
            catch (OperationCanceledException)
            {
                var ms = (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
                lock (_gate) _core.RecordSyncResult(false, unsent, ms);
                TraceSync(phase, count, bytesUncompressed, bytesCompressed, ms, false, null, false);
                return (false, start, null, false);
            }
            catch
            {
                var ms = (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
                lock (_gate) _core.RecordSyncResult(false, unsent, ms);
                TraceSync(phase, count, bytesUncompressed, bytesCompressed, ms, false, null, false);
                return (false, start, null, false);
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

        bool ApplyResponse(string text, long sentAt, long receivedAt)
        {
            if (string.IsNullOrEmpty(text)) throw new InvalidOperationException("empty sync response");
            var json = Json.Parse(text);
            if (json["ok"]?.BoolValue != true) throw new InvalidOperationException("sync was not acknowledged");
            var serverTime = json["serverTime"];
            if (serverTime == null || serverTime.Type != JsonNode.Kind.Number)
            {
                throw new InvalidOperationException("sync response is missing serverTime");
            }
            var applied = ApplyConfig(json);
            _core.AlignClock((long)serverTime.NumberValue, sentAt, receivedAt);
            var versionNode = json["configVersion"];
            if (versionNode != null && versionNode.Type == JsonNode.Kind.Number)
            {
                _core.RecordConfigVersion(versionNode.NumberValue);
            }
            if (applied && _settings.ConfigPath != null) ConfigCache.Save(_settings.ConfigPath, text);
            return applied;
        }

        bool ApplyConfig(JsonNode json)
        {
            var versionNode = json["configVersion"];
            var config = json["config"];
            if (config == null) return false;
            var context = json["configContext"]?.StringValue;
            if (versionNode?.Type != JsonNode.Kind.Number || versionNode.NumberValue < 0 ||
                versionNode.NumberValue > int.MaxValue || versionNode.NumberValue % 1 != 0 ||
                context == null || context.Length != 16 || !System.Text.RegularExpressions.Regex.IsMatch(context, "^[0-9a-f]{16}$") ||
                config["values"]?.IsObject != true || config["experiments"]?.Type != JsonNode.Kind.Array)
            {
                throw new InvalidOperationException("invalid config snapshot");
            }
            _core.ApplyConfig((int)versionNode.NumberValue, config["values"].ObjectNative(), ParseExperiments(config["experiments"]));
            _configContext = context;
            return true;
        }

        void RestoreConfig()
        {
            var cached = ConfigCache.Load(_settings.ConfigPath);
            if (cached == null) return;
            try
            {
                var json = Json.Parse(cached);
                if (json["ok"]?.BoolValue == true) ApplyConfig(json);
            }
            catch (Exception error) when (error is FormatException || error is InvalidOperationException)
            {
                // A cache the SDK cannot apply is ignored; the next sync replaces it.
            }
        }

        static List<ExperimentDefinition> ParseExperiments(JsonNode node)
        {
            var list = new List<ExperimentDefinition>();
            foreach (var item in node.ArrayValue)
            {
                if (string.IsNullOrEmpty(item["id"]?.StringValue) || item["variants"]?.Type != JsonNode.Kind.Array ||
                    item["variants"].ArrayValue.Count == 0) throw new InvalidOperationException("invalid experiment");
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
            if (_settings.Tracer == null) return;
            TracerEmit.Sync(_gate, new SyncRecord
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
            using (_gate.Enter()) return _core.ConfigGet(key, fallback, subjectId);
        }

        internal T ConfigGet<T>(string key, T fallback, string subjectId)
        {
            if (!_enabled) return fallback;
            using (_gate.Enter()) return _core.ConfigGet(key, fallback, subjectId);
        }

        internal void Goal(string name, string subjectId, object value)
        {
            if (!_enabled) return;
            using (_gate.Enter()) _core.ExperimentGoal(name, subjectId, value);
        }

        internal void WriteLog(string level, string message, IReadOnlyDictionary<string, object> attrs)
        {
            if (!_enabled) return;
            var copy = BufferedAttributes.Copy(attrs);
            using (_gate.Enter()) _core.WriteOwnedLog(level, message, copy);
        }
    }

    // Measurements are serialized, but application callbacks can wait for another
    // thread to flush. Invoke them only after releasing the core lock.
    sealed class InstrumentationGate : TracerBase
    {
        readonly ITracer _tracer;
        List<Action> _pending;
        Task _traceTail = Task.CompletedTask;
        int _depth;

        internal InstrumentationGate(ITracer tracer) { _tracer = tracer; }

        public Scope Enter()
        {
            Monitor.Enter(this);
            _depth++;
            return new Scope(this);
        }

        void Exit()
        {
            var callbacks = --_depth == 0 ? _pending : null;
            if (callbacks != null) _pending = null;
            Monitor.Exit(this);
            if (callbacks != null)
                foreach (var callback in callbacks) callback();
        }

        public readonly struct Scope : IDisposable
        {
            readonly InstrumentationGate _owner;
            internal Scope(InstrumentationGate owner) { _owner = owner; }
            public void Dispose() => _owner.Exit();
        }

        void Enqueue(Action callback)
        {
            if (_pending == null) _pending = new List<Action>();
            _pending.Add(callback);
        }

        public override void Measure(MeasureRecord record) => Enqueue(() => _tracer.Measure(record));
        public override void Event(EventRecord record) => Enqueue(() => _tracer.Event(record));
        public override void Log(LogRecord record) => Enqueue(() => _tracer.Log(record));

        // Frame and sync callbacks can synchronously wait on a new flush. Keep their
        // ordering independent of both work queues, including retained frame traces.
        void Dispatch(Action callback)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            var scheduler = TaskScheduler.FromCurrentSynchronizationContext();
#else
            var scheduler = TaskScheduler.Default;
#endif
            lock (this)
            {
                _traceTail = _traceTail.ContinueWith(_ =>
                {
                    try { callback(); }
                    catch (Exception) { /* Diagnostics cannot change delivery. */ }
                }, CancellationToken.None, TaskContinuationOptions.None, scheduler);
            }
        }

        public override void Frame(FrameRecord record) => Dispatch(() => _tracer.Frame(record));
        public override void Sync(SyncRecord record) => Dispatch(() => _tracer.Sync(record));
    }

    sealed class LockedCounter : ICounter
    {
        readonly InstrumentationGate _gate;
        readonly ICounter _inner;

        public LockedCounter(InstrumentationGate gate, ICounter inner)
        {
            _gate = gate;
            _inner = inner;
        }

        public void Inc()
        {
            using (_gate.Enter()) _inner.Inc();
        }

        public void Add(double n)
        {
            using (_gate.Enter()) _inner.Add(n);
        }
    }

    sealed class LockedGauge : IGauge
    {
        readonly InstrumentationGate _gate;
        readonly IGauge _inner;

        public LockedGauge(InstrumentationGate gate, IGauge inner)
        {
            _gate = gate;
            _inner = inner;
        }

        public void Set(double value)
        {
            using (_gate.Enter()) _inner.Set(value);
        }
    }

    sealed class LockedHistogram : IHistogram
    {
        readonly InstrumentationGate _gate;
        readonly IHistogram _inner;

        public LockedHistogram(InstrumentationGate gate, IHistogram inner)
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
            using (_gate.Enter()) _inner.Observe(value, attrs);
        }
    }

    sealed class LockedDistinct : IDistinct
    {
        readonly InstrumentationGate _gate;
        readonly IDistinct _inner;

        public LockedDistinct(InstrumentationGate gate, IDistinct inner)
        {
            _gate = gate;
            _inner = inner;
        }

        public void Add(string identifier)
        {
            using (_gate.Enter()) _inner.Add(identifier);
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
