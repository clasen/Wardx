import { setImmediate } from 'node:timers/promises';
import { MetricsRegistry } from './metrics/MetricsRegistry.js';
import { EventBuffer } from './buffers/EventBuffer.js';
import { LogBuffer } from './buffers/LogBuffer.js';
import { ConfigStore } from './config/ConfigStore.js';
import { ExperimentResolver } from './config/ExperimentResolver.js';
import { subjectHash } from './config/hash.js';
import { FrameBuilder } from './frame/FrameBuilder.js';
import { InternalMetrics } from './internal/InternalMetrics.js';
import { NOOP_COUNTER } from './metrics/Counter.js';
import { NOOP_GAUGE } from './metrics/Gauge.js';
import { NOOP_HISTOGRAM } from './metrics/Histogram.js';
import { NOOP_DISTINCT } from './metrics/HyperLogLog.js';
import { startTimer } from './metrics/Timer.js';
import { emit } from './trace/emit.js';
import { PROTOCOL_VERSION, RETENTION_LABEL, isRetentionLabel } from './protocol.js';
import { wrapCounter, wrapDistinct, wrapGauge, wrapHistogram } from './trace/wrap.js';

export class WardxCore {
  constructor(settings) {
    this.settings = settings;
    this.stopped = false;
    this._tracer = settings.tracer ?? null;
    this._wrappers = this._tracer ? new WeakMap() : null;
    this.internal = new InternalMetrics();
    // A cached rejected handle still signals loss in each window where it is used.
    const internal = this.internal;
    const dropped = () => { internal.cardinalityDropped ||= 1; };
    this._rejected = { inc: dropped, add: dropped, set: dropped, observe: dropped };
    this.metrics = new MetricsRegistry({
      maxSeriesPerMetric: settings.maxSeriesPerMetric,
      maxDimensionKeys: settings.maxDimensionKeys,
      maxDimensionValueLength: settings.maxDimensionValueLength,
      defaultHistogramBuckets: settings.histogramBuckets,
      privacySalt: settings.privacySalt,
      onCardinalityDropped: () => {
        this.internal.cardinalityDropped += 1;
      }
    });
    this.events = new EventBuffer(settings.maxBufferedEvents);
    this.logs = new LogBuffer(settings.maxBufferedLogs);
    this.configStore = new ConfigStore();
    this._assignments = new WeakMap();
    this._snapshotEvents = [];
    this.experiments = new ExperimentResolver({
      privacySalt: settings.privacySalt,
      stateMaxSubjects: settings.experimentStateMaxSubjects,
      onExposure: (payload) => this._pushEvent(
        'experiment.exposure', payload, this.experiments._assignmentForExposure(payload)
      )
    });
    this.seq = 0;
    // Snapshots can finish while the previous batch is still in flight.
    this._pendingLoss = false;
    this._deliveryLost = false;
    this._sealedDrops = 0;
    this.pendingFrames = [];
    this._frameJsons = new WeakMap();
    this._frameExperiments = new WeakMap();
    this.windowStart = Date.now();
    this._clockOffsetMs = null;
    this._subjectId = null;
    this.configContext = undefined;
    this.log = {
      debug: (message, attrs) => this._log('debug', message, attrs),
      info: (message, attrs) => this._log('info', message, attrs),
      warn: (message, attrs) => this._log('warn', message, attrs),
      error: (message, attrs) => this._log('error', message, attrs)
    };
  }

  counter(name, dims) {
    return this._wrap(this.metrics.counter(name, dims), NOOP_COUNTER, (series, noop) =>
      wrapCounter(this._tracer, series, noop, name, dims)
    );
  }

  gauge(name, dims) {
    return this._wrap(this.metrics.gauge(name, dims), NOOP_GAUGE, (series, noop) =>
      wrapGauge(this._tracer, series, noop, name, dims)
    );
  }

  histogram(name, a, b) {
    return this._wrap(this.metrics.histogram(name, a, b), NOOP_HISTOGRAM, (series, noop) =>
      wrapHistogram(this._tracer, series, noop, name)
    );
  }

  distinct(name, dims) {
    return this._wrap(this.metrics.distinct(name, dims), NOOP_DISTINCT, (series, noop) =>
      wrapDistinct(this._tracer, series, noop, name, dims)
    );
  }

  timer(name, dims) {
    const histogram = this._tracer === null ? this.histogram(name, dims) : null;
    return startTimer((duration, endDims) => {
      if (histogram && !endDims) return histogram.observe(duration);
      const merged = endDims ? { ...(dims || {}), ...endDims } : dims;
      this.histogram(name, merged).observe(duration);
    });
  }

  event(name, attrs) {
    this._pushEvent(name, attrs);
  }

  _pushEvent(name, attrs, assignment) {
    const dropped = !this.events.push(name, attrs);
    if (dropped) this.internal.eventsDropped += 1;
    else if (assignment) this._assignments.set(this.events.buf.at(-1)[2], assignment);
    emit(this._tracer, 'event', { name, attrs: attrs ?? null, dropped });
    return !dropped;
  }

  _log(level, message, attrs) {
    const dropped = !this.logs.push(level, message, attrs);
    if (dropped) this.internal.logsDropped += 1;
    emit(this._tracer, 'log', { level, message, attrs: attrs ?? null, dropped });
  }

  _wrap(series, noopSentinel, factory) {
    if (series === noopSentinel) return this._tracer === null ? this._rejected : factory(this._rejected, true);
    if (this._tracer === null) return series;
    let wrapped = this._wrappers.get(series);
    if (wrapped) return wrapped;
    wrapped = factory(series, false);
    this._wrappers.set(series, wrapped);
    return wrapped;
  }

  retentionActivity(userId, options) {
    const attrs = this._retentionIdentity('retentionActivity', userId);
    if (options !== undefined && (options === null || typeof options !== 'object' || Array.isArray(options))) {
      throw new Error('retentionActivity options must be an object');
    }
    for (const key of Object.keys(options ?? {})) {
      if (key !== 'channel') throw new Error(`retentionActivity unknown option: ${key}`);
    }
    const channel = options?.channel;
    if (channel !== undefined) {
      if (!isRetentionLabel(channel)) throw new Error(`retentionActivity channel must match ${RETENTION_LABEL}`);
      attrs.channel = channel;
    }
    this.event('retention.activity', attrs);
  }

  conversion(userId, goal) {
    const attrs = this._retentionIdentity('conversion', userId);
    if (!isRetentionLabel(goal)) throw new Error(`conversion goal must match ${RETENTION_LABEL}`);
    this.event('retention.conversion', { ...attrs, goal });
  }

  _retentionIdentity(method, userId) {
    if (typeof userId !== 'string' || userId.trim().length === 0) {
      throw new Error(`${method} requires a non-empty userId`);
    }
    const salt = this.settings.privacySalt;
    if (typeof salt !== 'string' || salt.trim().length === 0) {
      throw new Error(`${method} requires a non-empty privacySalt`);
    }
    return {
      subject: subjectHash(salt, userId),
      salt: subjectHash(salt, 'wardx.retention.identity')
    };
  }

  identify(subjectId) {
    if (subjectId === undefined || subjectId === null) {
      this._subjectId = null;
      return;
    }
    if (typeof subjectId !== 'string' || subjectId.length === 0) {
      throw new Error('identify requires a non-empty subjectId');
    }
    this._subjectId = subjectId;
  }

  _subjectIdFrom(context) {
    if (context && context.subjectId !== undefined && context.subjectId !== null) {
      return context.subjectId;
    }
    return this._subjectId;
  }

  configGet(key, fallback, context) {
    if (!this.configStore.has(key)) return fallback;
    const remote = this.configStore.getRaw(key);
    const subjectId = this._subjectIdFrom(context);
    if (subjectId === undefined || subjectId === null) return remote;
    return this.experiments.resolve(
      key,
      remote,
      subjectId,
      this.configStore.experimentsByKey
    );
  }

  experimentGoal(name, context) {
    const subjectId = this._subjectIdFrom(context);
    if (subjectId === undefined || subjectId === null) {
      throw new Error('experiment.goal requires subjectId');
    }
    if (typeof name !== 'string' || name.length === 0) {
      throw new Error('experiment.goal requires a metric name');
    }
    const subject = this.experiments.hashSubject(subjectId);
    const assignment = this.experiments.exposedAssignmentForGoal(subjectId, name);
    if (assignment === null) return;
    const payload = {
      metric: name,
      subject,
      experiments: [{ experiment: assignment.experiment, variant: assignment.variant }]
    };
    if (context && context.value !== undefined) payload.value = context.value;
    this._pushEvent('experiment.goal', payload, assignment);
  }

  applyConfig(version, config) {
    this.configStore.applySnapshot({
      version,
      values: config.values,
      experiments: config.experiments
    });
    const previous = this.experiments.activeFingerprints;
    this.experiments.applySnapshot(this.configStore.experiments);
    // A cached assignment can become obsolete before the first frame is captured.
    if (previous.size && this.events.length) {
      const before = this.events.length;
      this.events.buf = this._currentEvents(this.events.buf, previous);
      this.internal.eventsDropped += before - this.events.length;
    }
    this.internal.configVersion = version;
  }

  _currentEvents(events, previous) {
    const active = this.experiments.activeFingerprints;
    return events.filter(([, name, attrs]) => {
      if (name === 'experiment.goal' && this._assignments.get(attrs)?.exposed === false) return false;
      const id = name === 'experiment.exposure' ? attrs?.experiment
        : name === 'experiment.goal' ? attrs?.experiments?.[0]?.experiment : undefined;
      return !previous.has(id) || previous.get(id) === active.get(id);
    });
  }

  _hasUnsentData() {
    return this.pendingFrames.length > 0 || this._pendingLoss || this.events.length > 0 ||
      this.logs.length > 0 || this.metrics.isDirty() || this.internal.eventsDropped > 0 ||
      this.internal.logsDropped > 0 || this.internal.cardinalityDropped > 0;
  }

  _hasActivity() {
    return this.metrics.isDirty() || this.events.length > 0 ||
      this.logs.length > 0 || this.internal.hasCounterActivity();
  }

  snapshotIfDirty() {
    return this._hasActivity() ? this.snapshotFrame() : null;
  }

  snapshotFrame() {
    const experiments = this.experiments.activeFingerprints;
    const frame = this._captureFrame();
    const batch = FrameBuilder.splitToMaxBytes(frame, this.settings.maxFrameBytes, this.settings.maxEnvelopeItems);
    this._acceptFrameBatch(batch, experiments);
    return batch;
  }

  async _snapshotIfDirtyAsync(envelopeBytes = 0) {
    if (!this._hasActivity()) return null;
    const experiments = this.experiments.activeFingerprints;
    const frame = this._captureFrame();
    const steps = FrameBuilder._splitToMaxBytesSteps(
      frame,
      this.settings.maxFrameBytes,
      this.settings.maxEnvelopeItems,
      this.settings.maxEnvelopeBytes - envelopeBytes
    );
    let result;
    do {
      await setImmediate();
      result = steps.next();
    } while (!result.done);
    this._acceptFrameBatch(result.value, experiments);
    return result.value;
  }

  get _clockAligned() {
    return this._clockOffsetMs !== null;
  }

  _alignClock(serverTime, sentAt, receivedAt) {
    this._clockOffsetMs = serverTime - Math.floor((sentAt + receivedAt) / 2);
  }

  _captureFrame() {
    const to = Date.now();
    const from = this.windowStart;
    this.windowStart = to;
    this.internal.eventsBuffered = this.events.length;
    this.internal.logsBuffered = this.logs.length;
    const metrics = this.metrics.snapshotAndReset();
    const events = this.events.swap();
    this._snapshotEvents = events;
    const logs = this.logs.swap();
    const internal = this.internal.snapshotAndReset();
    this._pendingLoss ||= internal.eventsDropped > 0 || internal.logsDropped > 0 || internal.cardinalityDropped > 0;
    // The sending flush already reported these drops.
    internal.eventsDropped += this._sealedDrops;
    this._sealedDrops = 0;
    const frame = FrameBuilder.build({
      seq: this.seq + 1,
      from,
      to,
      metrics,
      events,
      logs,
      internal
    });
    FrameBuilder.shiftTime(frame, this._clockOffsetMs ?? 0);
    return frame;
  }

  _invalidateExposures(events) {
    for (const [, name, attrs] of events) {
      if (name !== 'experiment.exposure') continue;
      const assignment = this._assignments.get(attrs);
      if (assignment) assignment.exposed = false;
    }
  }

  _loseFrames(frames, start, end = frames.length) {
    for (let i = start; i < end; i++) this._invalidateExposures(frames[i].events);
  }

  _acceptFrameBatch(batch, experiments) {
    if (batch.frames[0].seq !== this.seq + 1) {
      throw new Error('snapshots must be completed in sequence');
    }
    if (batch.droppedEvents) {
      const kept = new Set(batch.frames.flatMap((frame) => frame.events));
      this._invalidateExposures(this._snapshotEvents.filter((row) => !kept.has(row)));
    }
    this._snapshotEvents = [];
    this.seq = batch.frames.at(-1).seq;
    const capacity = this.settings.maxPendingFrames;
    const overflow = Math.max(0, this.pendingFrames.length + batch.frames.length - capacity);
    if (overflow > 0) {
      this._loseFrames(this.pendingFrames.splice(0, overflow), 0);
      if (batch.frames.length > capacity) this._loseFrames(batch.frames, 0, batch.frames.length - capacity);
      this.internal.framesFailed += overflow;
    }
    this._pendingLoss ||= overflow > 0 || batch.droppedRows > 0;
    for (let i = Math.max(0, batch.frames.length - capacity); i < batch.frames.length; i++) {
      this.pendingFrames.push(batch.frames[i]);
      this._frameJsons.set(batch.frames[i], batch.jsons[i]);
      if (experiments.size && batch.frames[i].events.length) this._frameExperiments.set(batch.frames[i], experiments);
    }
    for (let i = 0; i < batch.frames.length; i++) {
      const physical = batch.frames[i];
      emit(this._tracer, 'frame', {
        seq: physical.seq,
        from: physical.from,
        to: physical.to,
        counters: physical.metrics.counters.length,
        gauges: physical.metrics.gauges.length,
        histograms: physical.metrics.histograms.length,
        distincts: physical.metrics.distincts?.length || 0,
        events: physical.events.length,
        logs: physical.logs.length,
        droppedLogs: i === 0 ? batch.droppedLogs : 0,
        droppedEvents: i === 0 ? batch.droppedEvents : 0,
        droppedRows: i === 0 ? batch.droppedRows : 0
      });
    }
  }

  _takePendingBatch() {
    this._deliveryLost ||= this._pendingLoss;
    this._pendingLoss = false;
    const frames = this.takePendingFrames();
    const jsons = frames.map((frame) => {
      const json = this._frameJsons.get(frame);
      if (typeof json !== 'string') throw new Error('pending frame has no serialized snapshot');
      return json;
    });
    return { frames, jsons };
  }

  // Each response can invalidate evidence in the remaining envelopes. Only edit the
  // sealed JSON so user payloads are never evaluated a second time.
  _currentFrameJson(frame, json) {
    const previous = this._frameExperiments.get(frame);
    if (!previous) return json;
    const events = this._currentEvents(frame.events, previous);
    const dropped = frame.events.length - events.length;
    if (!dropped) return json;
    this._sealedDrops += dropped;
    this._deliveryLost = true;
    const kept = new Set(events);
    const sealed = JSON.parse(json);
    sealed.events = sealed.events.filter((_, i) => kept.has(frame.events[i]));
    return JSON.stringify(sealed);
  }

  _envelopeEnd(batch, start, baseBytes) {
    let end = start;
    let items = 0;
    let bytes = baseBytes;
    while (end < batch.frames.length) {
      const nextItems = items + FrameBuilder.rowCount(batch.frames[end]);
      const nextBytes = bytes + Buffer.byteLength(batch.jsons[end], 'utf8') + (end > start ? 1 : 0);
      if (nextItems > this.settings.maxEnvelopeItems || nextBytes > this.settings.maxEnvelopeBytes) {
        break;
      }
      items = nextItems;
      bytes = nextBytes;
      end += 1;
    }
    return end;
  }

  takePendingFrames() {
    const frames = this.pendingFrames;
    this.pendingFrames = [];
    return frames;
  }

  get configVersion() {
    return this.configStore.version;
  }

  syncEnvelope({ project, sdk, client }, frames) {
    return {
      protocol: PROTOCOL_VERSION,
      project,
      sdk,
      client,
      configVersion: this.configStore.version,
      configContext: this.configContext,
      frames
    };
  }

  recordProcessRss(bytes) {
    this.internal.processRssBytes = bytes;
  }

  recordSyncBytes(uncompressed, compressed) {
    this.internal.bytesUncompressed += uncompressed;
    this.internal.bytesCompressed += compressed;
  }

  recordSyncResult({ ok, frames, ms }) {
    this.internal.lastSyncMs = ms;
    if (ok) {
      this.internal.framesSent += frames;
      return;
    }
    // An envelope without frames, like the one that learns the server clock,
    // still counts as a failed sync but lost no data.
    this.internal.framesFailed += Math.max(frames, 1);
    this._deliveryLost ||= frames > 0;
  }

  _recordSnapshotError() {
    this._invalidateExposures(this._snapshotEvents);
    this._snapshotEvents = [];
    this.internal.framesFailed += 1;
    this._pendingLoss = true;
  }

  recordSyncError() {
    this.internal.framesFailed += 1;
    this._deliveryLost = true;
  }

  _takeDeliveryLoss(preserve = false) {
    const lost = this._deliveryLost;
    if (!preserve) this._deliveryLost = false;
    return lost;
  }

  applySyncResponse(response) {
    if (!response || response.ok !== true) return;
    if (typeof response.configVersion === 'number') {
      this.internal.configVersion = response.configVersion;
    }
    if (response.config) {
      this.applyConfig(response.configVersion, response.config);
      this.configContext = response.configContext;
    }
  }
}
