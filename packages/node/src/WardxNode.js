import {
  PLATFORM,
  SDK_NAME,
  WardxCore,
  nextSyncDelayMs,
  ulid
} from '@wardx/core';
import { disabledCore } from './disabled.js';
import { readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { gzipEnvelope } from './compression/gzip.js';
import { loadConfigCache, saveConfigCache } from './config/configCache.js';
import { createHttpTransport } from './transport/HttpTransport.js';
import { readProcessRssBytes } from './runtime/processMetrics.js';

const pkg = JSON.parse(
  readFileSync(join(dirname(fileURLToPath(import.meta.url)), '..', 'package.json'), 'utf8')
);

const OS_FAMILIES = { darwin: 'macos', win32: 'windows' };
const OS = OS_FAMILIES[process.platform] ?? process.platform;

function validConfigSnapshot({ configVersion, configContext, config }) {
  return Number.isInteger(configVersion) && configVersion >= 0 &&
    typeof configContext === 'string' && /^[0-9a-f]{16}$/.test(configContext) &&
    config?.values !== null && typeof config?.values === 'object' && !Array.isArray(config.values) &&
    Array.isArray(config.experiments);
}

function copyAttributes(attributes) {
  if (!attributes || typeof attributes !== 'object' || Array.isArray(attributes)) {
    throw new Error('attributes must be an object');
  }
  for (const [key, value] of Object.entries(attributes)) {
    if (key.length === 0) throw new Error('attributes keys must be non-empty strings');
    if (typeof value !== 'string' && typeof value !== 'boolean' && !(typeof value === 'number' && Number.isFinite(value))) {
      throw new Error(`attributes.${key} must be a string, finite number, or boolean`);
    }
  }
  return Object.fromEntries(Object.entries(attributes));
}

export class WardxNode {
  constructor(settings) {
    this.settings = settings;
    this._disabled = settings.enabled === false;
    this._core = this._disabled ? disabledCore : new WardxCore(settings);
    this.log = this._core.log;
    this.config = {
      get: (key, fallback, context) => this._core.configGet(key, fallback, context)
    };
    this.experiment = {
      goal: (name, context) => this._core.experimentGoal(name, context)
    };
    if (this._disabled) return;
    this._attributes = copyAttributes(settings.attributes === undefined ? {} : settings.attributes);
    if (settings.configPath !== undefined) this._restoreConfig();
    this._transport = createHttpTransport(settings);
    this._stopped = false;
    this._shutdownPromise = null;
    this._syncChain = Promise.resolve();
    this._queuedSync = null;
    this._snapshotChain = Promise.resolve();
    this._queuedSnapshot = null;
    this._shutdownDelivered = false;
    this._instanceId = ulid();
    this._sessionId = ulid();
    this._aggregateTimer = setInterval(() => {
      this._enqueueSnapshot();
    }, settings.aggregateIntervalMs);
    this._aggregateTimer.unref();
    this._scheduleSync();
    this._enqueueSync({ bootstrap: true });
  }

  _restoreConfig() {
    const cached = loadConfigCache(this.settings.configPath);
    if (cached?.ok !== true || !validConfigSnapshot(cached)) return;
    try {
      this._core.applyConfig(cached.configVersion, cached.config);
      this._core.configContext = cached.configContext;
    } catch {
      // A cache the SDK cannot apply is ignored; the next sync replaces it.
    }
  }

  retentionActivity(userId, options) {
    this._core.retentionActivity(userId, options);
  }

  conversion(userId, goal) {
    this._core.conversion(userId, goal);
  }

  identify(subjectId) {
    this._core.identify(subjectId);
  }

  setAttributes(attributes) {
    if (this._disabled) return;
    this._attributes = copyAttributes(attributes);
  }

  counter(name, dims) {
    return this._core.counter(name, dims);
  }

  gauge(name, dims) {
    return this._core.gauge(name, dims);
  }

  histogram(name, a, b) {
    return this._core.histogram(name, a, b);
  }

  distinct(name, dims) {
    return this._core.distinct(name, dims);
  }

  timer(name, dims) {
    return this._core.timer(name, dims);
  }

  event(name, attrs) {
    this._core.event(name, attrs);
  }

  // Resolves { ok: false } when anything recorded after the previous flush()
  // call may not have reached the server: this flush's own sync failed, or
  // data was dropped since then. A caller that records evidence right before
  // flushing can retry; repeating a conversion is idempotent.
  async flush() {
    if (this._disabled) return { ok: true };
    if (this._shutdownPromise !== null) {
      await this._shutdownPromise;
      return { ok: this._shutdownDelivered && !this._core._hasUnsentData() };
    }
    return { ok: await this._enqueueSync({ flush: true }) };
  }

  shutdown() {
    if (this._disabled) return Promise.resolve();
    if (this._shutdownPromise === null) this._shutdownPromise = this._shutdown();
    return this._shutdownPromise;
  }

  async _shutdown() {
    this._stopped = true;
    clearInterval(this._aggregateTimer);
    if (this._syncTimer) clearTimeout(this._syncTimer);
    this._shutdownDelivered = await this._enqueueSync({ flush: true });
    // Bound the drain even if producers keep writing while closing.
    if (this._core._hasUnsentData()) {
      const drained = await this._enqueueSync({ flush: true });
      this._shutdownDelivered &&= drained;
    }
    this._transport.close();
  }

  _scheduleSync() {
    if (this._stopped) return;
    const delay = nextSyncDelayMs(this.settings);
    this._syncTimer = setTimeout(() => {
      this._enqueueSync({}).finally(() => this._scheduleSync());
    }, delay);
    this._syncTimer.unref();
  }

  _enqueueSnapshot() {
    if (this._queuedSnapshot) return this._snapshotChain;
    const queued = {};
    this._queuedSnapshot = queued;
    const run = async () => {
      if (this._queuedSnapshot === queued) this._queuedSnapshot = null;
      try {
        this._core.recordProcessRss(readProcessRssBytes());
        if (this._core._clockAligned) {
          const envelope = this._core.syncEnvelope(this._metadata(), []);
          await this._core._snapshotIfDirtyAsync(Buffer.byteLength(JSON.stringify(envelope)));
        }
      } catch {
        this._core._recordSnapshotError();
      }
    };
    this._snapshotChain = this._snapshotChain.then(run, run);
    return this._snapshotChain;
  }

  _enqueueSync(flags) {
    if (this._queuedSync && !this._queuedSync.bootstrap) {
      this._queuedSync.flush ||= flags.flush;
      return this._syncChain;
    }
    this._queuedSync = flags;
    const run = () => {
      if (this._queuedSync === flags) this._queuedSync = null;
      return this._syncOnce(flags);
    };
    this._syncChain = this._syncChain.then(run, run);
    return this._syncChain;
  }

  // Resolves whether everything this sync took reached the server.
  async _syncOnce(flags) {
    if (this._stopped && !flags.flush) return true;
    let delivered;
    try {
      delivered = await this._syncOnceInner(flags);
    } catch {
      this._core.recordSyncError();
      delivered = false;
    }
    if (!flags.flush) return delivered;
    const earlierLoss = this._queuedSync?.lossBeforeSharedBatch;
    const lost = this._core._takeDeliveryLoss(earlierLoss !== undefined);
    return delivered && !earlierLoss && !lost;
  }

  async _syncOnceInner(flags) {
    const aligned = this._core._clockAligned;
    const forced = Boolean(flags.flush || flags.bootstrap);
    if (!(await this._sendPending(flags, !aligned || forced))) return false;
    if (aligned || !forced) return true;
    if (!this._core._clockAligned) return false;
    return this._sendPending(flags, false);
  }

  _metadata() {
    return {
      project: this.settings.project,
      sdk: {
        name: SDK_NAME,
        version: pkg.version
      },
      client: {
        instanceId: this._instanceId,
        sessionId: this._sessionId,
        role: this.settings.role,
        appVersion: this.settings.appVersion,
        environment: this.settings.environment,
        platform: PLATFORM,
        os: OS,
        attributes: this._attributes
      }
    };
  }

  async _sendPending(flags, sendEmpty) {
    if (flags.flush || flags.bootstrap) await this._enqueueSnapshot();
    else await this._snapshotChain;
    // A second pass after clock alignment can take data covered by a queued flush.
    if (flags.flush && this._queuedSync?.flush) {
      this._queuedSync.lossBeforeSharedBatch ??= this._core._takeDeliveryLoss();
    }
    const batch = this._core._takePendingBatch();
    if (!sendEmpty && batch.frames.length === 0) return true;
    const phase = flags.bootstrap ? 'bootstrap' : flags.flush ? 'flush' : 'tick';
    const metadata = this._metadata();
    let start = 0;
    let delivered = true;
    do {
      const envelope = this._core.syncEnvelope(metadata, []);
      const baseBytes = Buffer.byteLength(JSON.stringify(envelope));
      const end = this._core._envelopeEnd(batch, start, baseBytes);
      const unsentFrames = batch.frames.length - start;
      if (baseBytes > this.settings.maxEnvelopeBytes) {
        this._core._loseFrames(batch.frames, start);
        this._core.recordSyncResult({ ok: false, frames: unsentFrames, ms: 0 });
        return false;
      }
      // Attributes or config metadata may have grown since the snapshot was sealed.
      if (end === start && unsentFrames > 0) {
        this._core._loseFrames(batch.frames, start, start + 1);
        this._core.recordSyncResult({ ok: false, frames: 1, ms: 0 });
        delivered = false;
        start++;
        continue;
      }
      const jsons = batch.jsons.slice(start, end).map((json, i) =>
        this._core._currentFrameJson(batch.frames[start + i], json));
      if (!(await this._postEnvelope(phase, envelope, jsons, unsentFrames))) {
        this._core._loseFrames(batch.frames, start);
        return false;
      }
      start = end;
    } while (start < batch.frames.length);
    return delivered;
  }

  async _postEnvelope(phase, envelope, jsons, unsentFrames) {
    let bytesUncompressed = 0;
    let bytesCompressed = 0;
    let started = performance.now();
    const trace = () => ({ phase, frames: jsons.length, bytesUncompressed, bytesCompressed });
    try {
      const encoded = await gzipEnvelope(envelope, jsons);
      const compressed = encoded.compressed;
      bytesUncompressed = encoded.bytesUncompressed;
      bytesCompressed = compressed.length;
      this._core.recordSyncBytes(bytesUncompressed, bytesCompressed);
      started = performance.now();
      const sentAt = Date.now();
      const result = await this._transport.post(compressed);
      const receivedAt = Date.now();
      const ms = performance.now() - started;
      if (!result.ok || result.json?.ok !== true ||
          (result.json.config !== undefined && !validConfigSnapshot(result.json))) {
        this._core.recordSyncResult({ ok: false, frames: unsentFrames, ms });
        this._traceSync({ ...trace(), ms, ok: false, status: result.status });
        return false;
      }
      if (!Number.isFinite(result.json.serverTime)) throw new Error('sync response is missing serverTime');
      this._core._alignClock(result.json.serverTime, sentAt, receivedAt);
      this._core.applySyncResponse(result.json);
      if (result.json.config && this.settings.configPath !== undefined) {
        saveConfigCache(this.settings.configPath, result.json);
      }
      this._core.recordSyncResult({ ok: true, frames: jsons.length, ms });
      this._traceSync({
        ...trace(),
        ms,
        ok: true,
        status: result.status,
        configVersion: this._core.configVersion,
        appliedConfig: Boolean(result.json && result.json.config)
      });
      return true;
    } catch {
      const ms = performance.now() - started;
      this._core.recordSyncResult({ ok: false, frames: unsentFrames, ms });
      this._traceSync({ ...trace(), ms, ok: false });
      return false;
    }
  }

  _traceSync(record) {
    const tracer = this.settings.tracer;
    if (tracer == null) return;
    try {
      const fn = tracer.sync;
      if (typeof fn === 'function') {
        const result = fn.call(tracer, record);
        if (result instanceof Promise) result.catch(() => {});
      }
    } catch {
      // Diagnostics cannot change the acknowledgement or cancel later envelopes.
    }
  }
}
