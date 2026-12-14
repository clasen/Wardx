using System;
using System.Collections.Generic;

namespace Wardx
{
    public sealed class WardxCore
    {
        readonly Settings _settings;
        readonly ITracer _tracer;
        readonly RejectedMetric _rejected;
        readonly Dictionary<object, object> _wrappers;
        readonly MetricsRegistry _metrics;
        readonly EventBuffer _events;
        readonly LogBuffer _logs;
        readonly ExperimentResolver _experiments;
        readonly RetainedMetrics _retained;
        int _seq;
        Dictionary<string, string> _snapshotExperiments;
        int _sealedDrops;
        List<EventSample> _snapshotEvents;
        // A snapshot can finish while an older batch is still being sent.
        bool _pendingLoss;
        bool _deliveryLost;

        List<Frame> _pendingFrames = new List<Frame>();
        long _windowStart;
        long? _suspendedAt;
        long? _resumedAt;
        bool _suspended;
        long? _clockOffsetMs;
        string _subjectId;

        public readonly InternalMetrics Internal = new InternalMetrics();
        public readonly ConfigStore ConfigStore = new ConfigStore();
        public readonly CoreLogApi Log;

        internal ExperimentResolver ExperimentResolver => _experiments;

        public WardxCore(Settings settings) : this(settings, settings.Tracer) { }

        internal WardxCore(Settings settings, ITracer tracer)
        {
            _settings = settings;
            _tracer = tracer;
            _rejected = new RejectedMetric(Internal);
            _wrappers = _tracer != null ? new Dictionary<object, object>() : null;
            _metrics = new MetricsRegistry(
                settings.MaxSeriesPerMetric,
                settings.MaxDimensionKeys,
                settings.MaxDimensionValueLength,
                settings.HistogramBuckets,
                () => { Internal.CardinalityDropped += 1; },
                settings.PrivacySalt
            );
            _events = new EventBuffer(settings.MaxBufferedEvents);
            _logs = new LogBuffer(settings.MaxBufferedLogs);
            _experiments = new ExperimentResolver(settings.PrivacySalt, settings.ExperimentStateMaxSubjects, (payload, assignment) =>
                PushOwnedEvent("experiment.exposure", payload, assignment));
            if (settings.RetainedPath != null)
            {
                _retained = new RetainedMetrics(settings, () => { Internal.CardinalityDropped += 1; });
            }
            _windowStart = Clock.UnixMs();
            Log = new CoreLogApi(this);
        }

        public ICounter Counter<TName>(TName name, IReadOnlyDictionary<string, object> dims = null) where TName : struct, Enum
        {
            return Counter(EnumNames.Resolve(name), dims);
        }

        public ICounter Counter(string name, IReadOnlyDictionary<string, object> dims = null)
        {
            return Wrap(_metrics.Counter(name, dims), NoopCounter.Instance, name, dims,
                (series, noop) => new TracedCounter(series, _tracer, name, dims, noop));
        }

        public IGauge Gauge<TName>(TName name, IReadOnlyDictionary<string, object> dims = null) where TName : struct, Enum
        {
            return Gauge(EnumNames.Resolve(name), dims);
        }

        public IGauge Gauge(string name, IReadOnlyDictionary<string, object> dims = null)
        {
            return Wrap(_metrics.Gauge(name, dims), NoopGauge.Instance, name, dims,
                (series, noop) => new TracedGauge(series, _tracer, name, dims, noop));
        }

        public IHistogram Histogram<TName>(TName name, IReadOnlyDictionary<string, object> dims = null, double[] buckets = null) where TName : struct, Enum
        {
            return Histogram(EnumNames.Resolve(name), dims, buckets);
        }

        public IHistogram Histogram(string name, IReadOnlyDictionary<string, object> dims = null, double[] buckets = null)
        {
            return Wrap(_metrics.Histogram(name, dims, buckets), NoopHistogram.Instance, name, dims,
                (series, noop) => new TracedHistogram(series, _tracer, name, dims, noop));
        }

        public IDistinct Distinct<TName>(TName name, IReadOnlyDictionary<string, object> dims = null) where TName : struct, Enum
        {
            return Distinct(EnumNames.Resolve(name), dims);
        }

        public IDistinct Distinct(string name, IReadOnlyDictionary<string, object> dims = null)
        {
            return Wrap(_metrics.Distinct(name, dims), NoopDistinct.Instance, name, dims,
                (series, noop) => new TracedDistinct(series, _tracer, name, dims, noop));
        }

        public ICounter RetainedCounter<TName>(TName name, IReadOnlyDictionary<string, object> dims = null) where TName : struct, Enum
        {
            return RetainedCounter(EnumNames.Resolve(name), dims);
        }

        public ICounter RetainedCounter(string name, IReadOnlyDictionary<string, object> dims = null)
        {
            var series = Retained().Counter(name, dims);
            return ReferenceEquals(series, NoopCounter.Instance) ? _rejected : series;
        }

        public IDistinct RetainedDistinct<TName>(TName name, IReadOnlyDictionary<string, object> dims = null) where TName : struct, Enum
        {
            return RetainedDistinct(EnumNames.Resolve(name), dims);
        }

        public IDistinct RetainedDistinct(string name, IReadOnlyDictionary<string, object> dims = null)
        {
            var series = Retained().Distinct(name, dims);
            return ReferenceEquals(series, NoopDistinct.Instance) ? _rejected : series;
        }

        RetainedMetrics Retained()
        {
            return _retained ?? throw new InvalidOperationException("retained metrics require retainedPath");
        }

        public TimerToken Timer<TName>(TName name, IReadOnlyDictionary<string, object> dims = null) where TName : struct, Enum
        {
            return Timer(EnumNames.Resolve(name), dims);
        }

        public TimerToken Timer(string name, IReadOnlyDictionary<string, object> dims = null)
        {
            var histogram = _tracer == null ? Histogram(name, dims) : null;
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            return new TimerToken(endDims =>
            {
                var duration = (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                if (histogram != null && endDims == null) histogram.Observe(duration);
                else Histogram(name, Dimensions.Merge(dims, endDims)).Observe(duration);
            });
        }

        public void Event<TName>(TName name, IReadOnlyDictionary<string, object> attrs = null) where TName : struct, Enum
        {
            Event(EnumNames.Resolve(name), attrs);
        }

        public void Event(string name, IReadOnlyDictionary<string, object> attrs = null)
        {
            PushOwnedEvent(name, BufferedAttributes.Copy(attrs));
        }

        internal bool PushOwnedEvent(string name, IReadOnlyDictionary<string, object> attrs, ExperimentAssignment assignment = null)
        {
            var dropped = !_events.PushOwned(name, attrs, assignment);
            if (dropped) Internal.EventsDropped += 1;
            if (_tracer != null)
                TracerEmit.Event(_tracer, new EventRecord { Name = name, Attrs = BufferedAttributes.Copy(attrs), Dropped = dropped });
            return !dropped;
        }

        internal void WriteLog(string level, string message, IReadOnlyDictionary<string, object> attrs)
        {
            WriteOwnedLog(level, message, BufferedAttributes.Copy(attrs));
        }

        internal void WriteOwnedLog(string level, string message, IReadOnlyDictionary<string, object> attrs)
        {
            var dropped = !_logs.PushOwned(level, message, attrs);
            if (dropped) Internal.LogsDropped += 1;
            if (_tracer != null)
                TracerEmit.Log(_tracer, new LogRecord { Level = level, Message = message, Attrs = BufferedAttributes.Copy(attrs), Dropped = dropped });
        }

        // Retention channels and conversion goals are low-cardinality labels.
        public const string RetentionLabelPattern = "^[a-z0-9][a-z0-9._-]{0,63}$";

        public void RetentionActivity(string userId, string channel = null)
        {
            var attrs = RetentionIdentity("retentionActivity", userId);
            if (channel != null)
            {
                if (!IsRetentionLabel(channel))
                    throw new ArgumentException("retentionActivity channel must match " + RetentionLabelPattern);
                attrs["channel"] = channel;
            }
            PushOwnedEvent("retention.activity", attrs);
        }

        public void Conversion(string userId, string goal)
        {
            var attrs = RetentionIdentity("conversion", userId);
            if (!IsRetentionLabel(goal))
                throw new ArgumentException("conversion goal must match " + RetentionLabelPattern);
            attrs["goal"] = goal;
            PushOwnedEvent("retention.conversion", attrs);
        }

        Dictionary<string, object> RetentionIdentity(string method, string userId)
        {
            if (string.IsNullOrWhiteSpace(userId))
                throw new ArgumentException(method + " requires a non-empty userId");
            if (string.IsNullOrWhiteSpace(_settings.PrivacySalt))
                throw new ArgumentException(method + " requires a non-empty privacySalt");
            return new Dictionary<string, object>
            {
                ["subject"] = Hash.SubjectHash(_settings.PrivacySalt, userId),
                ["salt"] = Hash.SubjectHash(_settings.PrivacySalt, "wardx.retention.identity")
            };
        }

        public static bool IsRetentionLabel(string value)
        {
            if (value == null || value.Length == 0 || value.Length > 64) return false;
            for (var i = 0; i < value.Length; i++)
            {
                var c = value[i];
                var alphanumeric = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9');
                if (!alphanumeric && (i == 0 || (c != '.' && c != '_' && c != '-'))) return false;
            }
            return true;
        }

        public void Identify(string subjectId)
        {
            if (subjectId != null && subjectId.Length == 0)
            {
                throw new ArgumentException("identify requires a non-empty subjectId");
            }
            _subjectId = subjectId;
        }

        string ResolveSubjectId(string subjectId)
        {
            return subjectId ?? _subjectId;
        }

        public object ConfigGet(string key, object fallback, string subjectId = null)
        {
            if (!ConfigStore.Has(key)) return fallback;
            var remote = ConfigStore.GetRaw(key);
            var resolved = ResolveSubjectId(subjectId);
            if (resolved == null) return remote;
            return _experiments.Resolve(key, remote, resolved, ConfigStore.ExperimentsByKey);
        }

        public T ConfigGet<TKey, T>(TKey key, T fallback, string subjectId = null) where TKey : struct, Enum
        {
            return ConfigGet(EnumNames.Resolve(key), fallback, subjectId);
        }

        public T ConfigGet<T>(string key, T fallback, string subjectId = null)
        {
            var value = ConfigGet(key, (object)fallback, subjectId);
            if (value is T typed) return typed;
            if (value == null) return fallback;
            return (T)Convert.ChangeType(value, typeof(T), System.Globalization.CultureInfo.InvariantCulture);
        }

        public void ExperimentGoal<TName>(TName name, string subjectId = null, object value = null) where TName : struct, Enum
        {
            ExperimentGoal(EnumNames.Resolve(name), subjectId, value);
        }

        public void ExperimentGoal(string name, string subjectId = null, object value = null)
        {
            subjectId = ResolveSubjectId(subjectId);
            if (subjectId == null)
            {
                throw new ArgumentException("experiment.goal requires subjectId");
            }
            if (string.IsNullOrEmpty(name))
            {
                throw new ArgumentException("experiment.goal requires a metric name");
            }
            var assignment = _experiments.ExposedAssignmentForGoal(subjectId, name);
            if (assignment == null) return;
            var subject = _experiments.HashSubject(subjectId);
            var payload = new Dictionary<string, object>
            {
                ["metric"] = name,
                ["subject"] = subject,
                ["experiments"] = AssignmentWire(assignment)
            };
            if (value != null) payload["value"] = value;
            PushOwnedEvent("experiment.goal", BufferedAttributes.Copy(payload), assignment);
        }

        public void ApplyConfig(int version, Dictionary<string, object> values, List<ExperimentDefinition> experiments)
        {
            ConfigStore.ApplySnapshot(version, values, experiments);
            var previous = _experiments.ActiveFingerprints;
            _experiments.ApplySnapshot(ConfigStore.Experiments);
            if (previous.Count > 0 && _events.Length > 0)
            {
                Internal.EventsDropped += _events.RemoveWhere(row => IsObsolete(row, previous));
            }
            Internal.ConfigVersion = version;
        }

        bool IsObsolete(EventSample row, Dictionary<string, string> previous)
        {
            if (row.Assignment?.Exposed == false) return true;
            var attrs = row.Attrs;
            if (attrs == null) return false;
            if (row.Name == "experiment.goal" && attrs.TryGetValue("experiments", out var assignments)
                && assignments is List<object> list && list.Count == 1
                && list[0] is IReadOnlyDictionary<string, object> assignment) attrs = assignment;
            else if (row.Name != "experiment.exposure") return false;
            return attrs.TryGetValue("experiment", out var value) && value is string id
                && previous.TryGetValue(id, out var fingerprint)
                && (!_experiments.ActiveFingerprints.TryGetValue(id, out var current) || current != fingerprint);
        }

        internal void FilterSealedEvents(Frame frame)
        {
            var previous = frame.ExperimentFingerprints;
            if (previous == null) return;
            var dropped = frame.Events.RemoveAll(row => IsObsolete(row, previous));
            _sealedDrops += dropped;
            _deliveryLost |= dropped > 0;
        }

        internal bool HasPendingRetained => _retained?.HasPending == true;

        internal bool HasUnsentData => _pendingFrames.Count > 0 || _pendingLoss || _events.Length > 0
            || _logs.Length > 0 || _metrics.IsDirty() || Internal.EventsDropped > 0 || Internal.LogsDropped > 0
            || Internal.CardinalityDropped > 0 || HasPendingRetained;

        bool HasActivity() => _metrics.IsDirty() || _events.Length > 0 || _logs.Length > 0 || Internal.HasCounterActivity();

        public FrameBatch SnapshotIfDirty()
        {
            return HasActivity() ? SnapshotFrame() : null;
        }

        public FrameBatch SnapshotFrame()
        {
            var frame = CaptureFrame();
            var batch = FrameBuilder.SplitToMaxBytes(frame, _settings.MaxFrameBytes, _settings.MaxEnvelopeItems);
            CommitSnapshot(batch);
            TraceSnapshot(batch);
            return batch;
        }

        internal Frame CaptureFrameIfDirty() => ClockAligned && HasActivity() ? CaptureFrame() : null;

        internal bool ClockAligned => _clockOffsetMs.HasValue;

        internal void AlignClock(long serverTime, long sentAt, long receivedAt)
        {
            _clockOffsetMs = serverTime - (sentAt + receivedAt) / 2;
        }

        internal void Suspend()
        {
            if (_suspended) return;
            _suspended = true;
            _suspendedAt = Clock.UnixMs();
        }

        internal void Resume()
        {
            if (!_suspended) return;
            _suspended = false;
            var now = Clock.UnixMs();
            if (_suspendedAt.HasValue && HasActivity())
            {
                _resumedAt = now;
                return;
            }
            _suspendedAt = null;
            _windowStart = now;
        }

        Frame CaptureFrame()
        {
            var to = _suspendedAt ?? Clock.UnixMs();
            var from = _windowStart;
            _windowStart = _resumedAt ?? to;
            _suspendedAt = null;
            _resumedAt = null;
            Internal.EventsBuffered = _events.Length;
            Internal.LogsBuffered = _logs.Length;
            var metrics = _metrics.SnapshotAndReset();
            var events = _events.Swap();
            var logs = _logs.Swap();
            var internalSnap = Internal.SnapshotAndReset();
            _pendingLoss |= internalSnap.EventsDropped > 0 || internalSnap.LogsDropped > 0 || internalSnap.CardinalityDropped > 0;
            // The sending flush already reported these drops.
            internalSnap.EventsDropped += _sealedDrops;
            _sealedDrops = 0;
            var frame = FrameBuilder.Build(_seq + 1, from, to, metrics, events, logs, internalSnap);
            FrameBuilder.ShiftTime(frame, _clockOffsetMs ?? 0);
            _snapshotExperiments = _experiments.ActiveFingerprints;
            _snapshotEvents = frame.Events;
            return frame;
        }

        static void LoseExposures(List<EventSample> rows)
        {
            foreach (var row in rows)
                if (row.Name == "experiment.exposure" && row.Assignment != null) row.Assignment.Exposed = false;
        }

        internal static void LoseFrames(List<Frame> frames, int start, int end)
        {
            for (var i = start; i < end; i++) LoseExposures(frames[i].Events);
        }

        internal void AbandonSnapshot()
        {
            if (_snapshotEvents != null) LoseExposures(_snapshotEvents);
            _snapshotEvents = null;
            _snapshotExperiments = null;
            _pendingLoss = true;
        }

        internal void CommitSnapshot(FrameBatch batch)
        {
            if (batch.Frames[0].Seq != _seq + 1) throw new InvalidOperationException("snapshots must be completed in sequence");
            if (batch.DroppedEvents > 0)
            {
                LoseExposures(_snapshotEvents);
                foreach (var frame in batch.Frames)
                    foreach (var row in frame.Events)
                        if (row.Name == "experiment.exposure" && row.Assignment != null) row.Assignment.Exposed = true;
            }
            _snapshotEvents = null;
            var experiments = _snapshotExperiments;
            _snapshotExperiments = null;
            _seq = batch.Frames[batch.Frames.Count - 1].Seq;
            var capacity = _settings.MaxPendingFrames;
            var overflow = Math.Max(0, _pendingFrames.Count + batch.Frames.Count - capacity);
            _pendingLoss |= overflow > 0 || batch.DroppedRows > 0;
            if (overflow > 0)
            {
                var removed = Math.Min(overflow, _pendingFrames.Count);
                LoseFrames(_pendingFrames, 0, removed);
                LoseFrames(batch.Frames, 0, overflow - removed);
                _pendingFrames.RemoveRange(0, removed);
                Internal.FramesFailed += overflow;
            }
            for (var i = Math.Max(0, batch.Frames.Count - capacity); i < batch.Frames.Count; i++)
            {
                var frame = batch.Frames[i];
                if (frame.Events.Count > 0 && experiments.Count > 0) frame.ExperimentFingerprints = experiments;
                _pendingFrames.Add(frame);
            }
        }

        /// <summary>
        /// Opens a retained flight stamped at the current aligned time. The caller must end it with
        /// CommitRetained or AbortRetained once the frames are delivered or lost. A snapshot that is
        /// still being split owns the next seq, so the flight waits for a later sync.
        /// </summary>
        internal FrameBatch CaptureRetainedFrames(int envelopeBytes = 0)
        {
            if (_retained == null || !ClockAligned || _snapshotExperiments != null) return null;
            var metrics = _retained.BeginFlight();
            if (metrics == null) return null;
            var now = Clock.UnixMs() + _clockOffsetMs.Value;
            var frame = new Frame
            {
                Seq = _seq + 1,
                From = now,
                To = now,
                Counters = metrics.Counters,
                Distincts = metrics.Distincts
            };
            try
            {
                var batch = FrameBuilder.SplitToMaxBytes(frame, _settings.MaxFrameBytes, _settings.MaxEnvelopeItems,
                    _settings.MaxEnvelopeBytes - envelopeBytes);
                _deliveryLost |= batch.DroppedRows > 0;
                _seq = batch.Frames[batch.Frames.Count - 1].Seq;
                return batch;
            }
            catch
            {
                _retained.AbortFlight();
                throw;
            }
        }

        internal void CloseRetained() => _retained?.Close();

        internal void SaveRetained() => _retained?.SaveIfDirty();

        internal void SaveRemainingRetained(List<Frame> frames, int start) => _retained.SaveRemaining(frames, start);

        internal void CommitRetained() => _retained.CommitFlight();

        internal void AbortRetained() => _retained.AbortFlight();

        internal void TraceSnapshot(FrameBatch batch)
        {
            for (int i = 0; i < batch.Frames.Count; i++)
            {
                var physical = batch.Frames[i];
                TracerEmit.Frame(_tracer, new FrameRecord
                {
                    Seq = physical.Seq,
                    From = physical.From,
                    To = physical.To,
                    Counters = physical.Counters.Count,
                    Gauges = physical.Gauges.Count,
                    Histograms = physical.Histograms.Count,
                    Distincts = physical.Distincts.Count,
                    Events = physical.Events.Count,
                    Logs = physical.Logs.Count,
                    DroppedLogs = i == 0 ? batch.DroppedLogs : 0,
                    DroppedEvents = i == 0 ? batch.DroppedEvents : 0,
                    DroppedRows = i == 0 ? batch.DroppedRows : 0
                });
            }
        }

        public List<Frame> TakePendingFrames()
        {
            _deliveryLost |= _pendingLoss;
            _pendingLoss = false;
            var frames = _pendingFrames;
            _pendingFrames = new List<Frame>();
            return frames;
        }

        internal int EnvelopeEnd(List<Frame> frames, int start, int baseBytes)
        {
            var end = start;
            long items = 0;
            long bytes = baseBytes;
            while (end < frames.Count)
            {
                var frame = frames[end];
                if (frame.WireBytes <= 0) throw new InvalidOperationException("pending frame has no measured size");
                var nextItems = items + frame.RowCount;
                var nextBytes = bytes + frame.WireBytes + (end > start ? 1 : 0);
                if (nextItems > _settings.MaxEnvelopeItems || nextBytes > _settings.MaxEnvelopeBytes) break;
                items = nextItems;
                bytes = nextBytes;
                end++;
            }
            return end;
        }

        public void RecordProcessRss(double bytes)
        {
            Internal.ProcessRssBytes = bytes;
        }

        public void RecordSyncBytes(double uncompressed, double compressed)
        {
            Internal.BytesUncompressed += uncompressed;
            Internal.BytesCompressed += compressed;
        }

        internal bool TakeDeliveryLoss(bool preserve = false)
        {
            var lost = _deliveryLost;
            if (!preserve) _deliveryLost = false;
            return lost;
        }

        public void RecordSyncResult(bool ok, int frames, double ms)
        {
            Internal.LastSyncMs = ms;
            _deliveryLost |= !ok && frames > 0;
            if (ok) Internal.FramesSent += frames;
            else Internal.FramesFailed += Math.Max(frames, 1);
        }

        public void RecordSyncError()
        {
            Internal.FramesFailed += 1;
        }

        public void RecordConfigVersion(double version)
        {
            Internal.ConfigVersion = version;
        }

        T Wrap<T>(T series, T noopSentinel, string name, IReadOnlyDictionary<string, object> dims, Func<T, bool, T> factory)
            where T : class
        {
            if (ReferenceEquals(series, noopSentinel))
            {
                var rejected = (T)(object)_rejected;
                return _tracer == null ? rejected : factory(rejected, true);
            }
            if (_tracer == null) return series;
            if (_wrappers.TryGetValue(series, out var cached)) return (T)cached;
            var wrapped = factory(series, false);
            _wrappers[series] = wrapped;
            return wrapped;
        }

        // A cached rejected handle must still signal loss in each window where it is used.
        sealed class RejectedMetric : ICounter, IGauge, IHistogram, IDistinct
        {
            readonly InternalMetrics _metrics;
            public RejectedMetric(InternalMetrics metrics) { _metrics = metrics; }
            void Drop()
            {
                if (_metrics.CardinalityDropped == 0) _metrics.CardinalityDropped = 1;
            }
            public void Inc() => Drop();
            public void Add(double n) => Drop();
            public void Set(double value) => Drop();
            public void Observe(double value) => Drop();
            public void Observe(double value, IReadOnlyDictionary<string, object> attrs) => Drop();
            public void Add(string identifier) => Drop();
        }

        static List<object> AssignmentWire(ExperimentAssignment assignment)
        {
            return new List<object>
            {
                new Dictionary<string, object>
                {
                    ["experiment"] = assignment.Experiment,
                    ["variant"] = assignment.Variant
                }
            };
        }
    }

    public sealed class CoreLogApi
    {
        readonly WardxCore _core;

        internal CoreLogApi(WardxCore core)
        {
            _core = core;
        }

        public void Debug<TName>(TName message, IReadOnlyDictionary<string, object> attrs = null) where TName : struct, Enum
        {
            Debug(EnumNames.Resolve(message), attrs);
        }

        public void Debug(string message, IReadOnlyDictionary<string, object> attrs = null)
        {
            _core.WriteLog("debug", message, attrs);
        }

        public void Info<TName>(TName message, IReadOnlyDictionary<string, object> attrs = null) where TName : struct, Enum
        {
            Info(EnumNames.Resolve(message), attrs);
        }

        public void Info(string message, IReadOnlyDictionary<string, object> attrs = null)
        {
            _core.WriteLog("info", message, attrs);
        }

        public void Warn<TName>(TName message, IReadOnlyDictionary<string, object> attrs = null) where TName : struct, Enum
        {
            Warn(EnumNames.Resolve(message), attrs);
        }

        public void Warn(string message, IReadOnlyDictionary<string, object> attrs = null)
        {
            _core.WriteLog("warn", message, attrs);
        }

        public void Error<TName>(TName message, IReadOnlyDictionary<string, object> attrs = null) where TName : struct, Enum
        {
            Error(EnumNames.Resolve(message), attrs);
        }

        public void Error(string message, IReadOnlyDictionary<string, object> attrs = null)
        {
            _core.WriteLog("error", message, attrs);
        }
    }
}
