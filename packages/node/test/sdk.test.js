import assert from 'node:assert/strict';
import { test } from 'node:test';
import { gunzipSync } from 'node:zlib';
import { createServer } from 'node:net';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { createConsoleTracer, createWardx } from '../src/index.js';
import { FrameBuilder } from '@wardx/core';
import { createIngestServer, listen } from '../../server/src/server.js';
import { testServerConfig } from '../../server/test/helpers.js';

function alignClock(wardx) {
  const now = Date.now();
  wardx._core._alignClock(now, now, now);
}

async function withServer(fn) {
  const config = testServerConfig();
  const server = createIngestServer(config);
  const address = await listen(server, 0, '127.0.0.1');
  const endpoint = `http://127.0.0.1:${address.port}`;
  try {
    return await fn(server, endpoint);
  } finally {
    await new Promise((resolve, reject) => server.close((err) => (err ? reject(err) : resolve())));
  }
}

test('conditional config refreshes attributes while preserving role-scoped experiments and exposures', async () => {
  await withServer(async (server, endpoint) => {
    const control = server.wardx.control;
    const options = () => ({ expectedVersion: control.getConfig('demo').version, reason: 'test contextual config' });
    const rules = [{ when: [{ field: 'attributes.tier', op: 'lt', value: 2 }], value: 200 }];
    control.setValue('demo', 'message.delayMs', 1000, ['client'], options(), rules);
    control.upsertExperiment('demo', {
      id: 'context-test', enabled: true, allocation: 1, salt: 'stable', roles: ['client'],
      primaryMetric: 'message.sent', goalMetric: 'message.sent', assignmentUnitKind: 'subject',
      terminalRetentionMs: 604800000,
      variants: [{ key: 'a', weight: 1, values: { 'message.delayMs': 500 } }]
    }, options());
    const attributes = { tier: 1, region: 'eu', enabled: false };
    const settings = { endpoint, projectKey: 'test-key', project: 'demo', role: 'client',
      appVersion: '1.0.0', environment: 'test', privacySalt: 'test-salt', attributes,
      aggregateIntervalMs: 60_000, syncIntervalMs: 60_000 };
    const wardx = createWardx(settings);
    const other = createWardx({ ...settings, role: 'backend' });
    try {
      attributes.tier = 9;
      await Promise.all([wardx.flush(), other.flush()]);
      assert.equal(wardx.config.get('message.delayMs', -1), 200);
      assert.equal(other.config.get('message.delayMs', -1, { subjectId: 'user-1' }), -1);
      assert.deepEqual(other._core.configStore.experiments, []);
      assert.equal(wardx.config.get('message.delayMs', -1, { subjectId: 'user-1' }), 500);
      const version = wardx._core.configStore.version;
      const replacement = { tier: 3 };
      wardx.setAttributes(replacement);
      replacement.tier = 1;
      await wardx.flush();
      assert.equal(wardx._core.configStore.version, version);
      assert.equal(wardx.config.get('message.delayMs', -1), 1000);
      assert.equal(wardx.config.get('message.delayMs', -1, { subjectId: 'user-1' }), 500);
      wardx.experiment.goal('message.sent', { subjectId: 'user-1', value: 1 });
      await wardx.flush();
      const envelopes = server.wardx.sink.envelopes.filter((envelope) => envelope.client.role === 'client');
      const events = envelopes.flatMap((envelope) => envelope.frames.flatMap((frame) => frame.events));
      assert.equal(events.filter((event) => event[1] === 'experiment.exposure').length, 1);
      assert.equal(events.filter((event) => event[1] === 'experiment.goal').length, 1);
      assert.deepEqual(envelopes.at(-1).client.attributes, { tier: 3 });
      assert.ok(['macos', 'windows', 'linux'].includes(envelopes.at(-1).client.os));
      assert.match(envelopes.at(-1).configContext, /^[0-9a-f]{16}$/);
      wardx.setAttributes({});
      await wardx.flush();
      assert.equal(wardx.config.get('message.delayMs', -1), 1000);
      control.setValue('demo', 'message.delayMs', 700, ['client'], options());
      wardx.setAttributes({ tier: 1 });
      await wardx.flush();
      assert.equal(wardx.config.get('message.delayMs', -1), 200);
      control.setValue('demo', 'message.delayMs', 700, ['client'], options(), []);
      await wardx.flush();
      assert.equal(wardx.config.get('message.delayMs', -1), 700);
      for (const invalid of [null, [], { x: {} }, { x: Infinity }, { '': 1 }]) {
        assert.throws(() => wardx.setAttributes(invalid), /attributes/);
      }
    } finally {
      await Promise.all([wardx.shutdown(), other.shutdown()]);
    }
  });
});

test('createWardx does not require connectivity', () => {
  const wardx = createWardx({
    endpoint: 'http://127.0.0.1:1',
    projectKey: 'test-key',
    project: 'demo',
    role: 'client',
    appVersion: '1.0.0',
    environment: 'test',
    privacySalt: 'test-salt'
  });
  wardx.counter('x').inc();
  return wardx.shutdown();
});

test('sdk syncs frames and receives remote config', async () => {
  await withServer(async (server, endpoint) => {
    const wardx = createWardx({
      endpoint,
      projectKey: 'test-key',
      project: 'demo',
      role: 'client',
      appVersion: '2.4.1',
      environment: 'test',
      privacySalt: 'test-salt',
      aggregateIntervalMs: 60_000,
      syncIntervalMs: 60_000
    });
    try {
      for (let i = 0; i < 20; i++) {
        if (wardx._core.configStore.version === 12) break;
        await new Promise((resolve) => setTimeout(resolve, 25));
      }
      assert.equal(wardx._core.configStore.version, 12);
      assert.equal(wardx.config.get('message.delayMs', 3), 1000);
      wardx.counter('match.completed', { mode: 'ranked' }).inc();
      wardx.event('match.started', { mode: 'ranked' });
      wardx.log.info('match_started', { players: 4 });
      await wardx.flush();
      assert.ok(server.wardx.sink.frameCount >= 1);
      const last = server.wardx.sink.envelopes.at(-1);
      const counters = last.frames.flatMap((frame) => frame.metrics.counters);
      assert.ok(counters.some((row) => row[0] === 'match.completed' && row[2] === 1));
    } finally {
      await wardx.shutdown();
    }
  });
});

test('remote config survives a restart without connectivity', async () => {
  const dir = mkdtempSync(join(tmpdir(), 'wardx-config-'));
  const configPath = join(dir, 'nested', 'config.json');
  const settings = { projectKey: 'test-key', project: 'demo', role: 'client', appVersion: '1.0.0',
    environment: 'test', privacySalt: 'test-salt', aggregateIntervalMs: 60_000, syncIntervalMs: 60_000,
    httpTimeoutMs: 250, configPath };
  try {
    let context;
    await withServer(async (server, endpoint) => {
      const first = createWardx({ ...settings, endpoint });
      assert.equal(first.config.get('message.delayMs', 3), 3);
      await first.flush();
      await first.shutdown();
      context = server.wardx.sink.envelopes.at(-1).configContext;
      assert.match(context, /^[0-9a-f]{16}$/);
    });

    const offline = createWardx({ ...settings, endpoint: 'http://127.0.0.1:9' });
    try {
      assert.equal(offline.config.get('message.delayMs', 3), 1000);
      assert.deepEqual(await offline.flush(), { ok: false });
      assert.equal(offline.config.get('message.delayMs', 3), 1000);
    } finally {
      await offline.shutdown();
    }

    await withServer(async (server, endpoint) => {
      const online = createWardx({ ...settings, endpoint });
      await online.flush();
      await online.shutdown();
      const bootstrap = server.wardx.sink.envelopes[0];
      assert.equal(bootstrap.configVersion, 12);
      assert.equal(bootstrap.configContext, context);
    });

    writeFileSync(configPath, '{"configVersion":12,"config":');
    const corrupt = createWardx({ ...settings, endpoint: 'http://127.0.0.1:9' });
    try {
      assert.equal(corrupt.config.get('message.delayMs', 3), 3);
    } finally {
      await corrupt.shutdown();
    }
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

test('invalid cached config cannot block a fresh sync or leave partially applied values', async () => {
  const dir = mkdtempSync(join(tmpdir(), 'wardx-config-'));
  const configPath = join(dir, 'config.json');
  try {
    await withServer(async (server, endpoint) => {
      const config = { values: { stale: true }, experiments: [] };
      const cached = { ok: true, configVersion: 12, configContext: '0123456789abcdef', config };
      for (const invalid of [
        { configContext: 'bad' }, { configVersion: -1 }, { ok: false },
        { config: { ...config, experiments: [{ enabled: true, goalMetric: 'win' }] } }
      ]) {
        writeFileSync(configPath, JSON.stringify({ ...cached, ...invalid }));
        const wardx = createWardx({ endpoint, configPath, projectKey: 'test-key', project: 'demo',
          role: 'client', appVersion: '1', environment: 'test', privacySalt: 'test-salt' });
        try {
          assert.equal(wardx.config.get('stale', false), false);
          assert.deepEqual(await wardx.flush(), { ok: true });
          assert.equal(wardx.config.get('message.delayMs', 0), 1000);
        } finally { await wardx.shutdown(); }
      }
    });
  } finally { rmSync(dir, { recursive: true, force: true }); }
});

test('a disabled cached experiment cannot discard a conversion recorded before bootstrap', async () => {
  const dir = mkdtempSync(join(tmpdir(), 'wardx-config-'));
  try {
    await withServer(async (server, endpoint) => {
      const control = server.wardx.control;
      const options = () => ({ expectedVersion: control.getConfig('demo').version, reason: 'test restart' });
      control.upsertExperiment('demo', {
        id: 'restart', enabled: true, allocation: 1, salt: 'stable', roles: ['client'],
        goalMetric: 'win', assignmentUnitKind: 'subject', terminalRetentionMs: 604800000,
        variants: [{ key: 'a', weight: 1, values: { 'message.delayMs': 500 } }]
      }, options());
      const settings = { endpoint, configPath: join(dir, 'config.json'), projectKey: 'test-key',
        project: 'demo', role: 'client', appVersion: '1', environment: 'test', privacySalt: 'test-salt' };
      const first = createWardx(settings);
      await first.shutdown();
      control.setExperimentEnabled('demo', 'restart', false, options());
      const wardx = createWardx(settings);
      try {
        wardx.identify('subject');
        assert.equal(wardx.config.get('message.delayMs', 0), 500);
        wardx.experiment.goal('win');
        wardx.conversion('subject', 'purchase');
        assert.deepEqual(await wardx.flush(), { ok: false });
        const frames = server.wardx.sink.envelopes.flatMap((envelope) => envelope.frames);
        assert.deepEqual(frames.flatMap((frame) => frame.events.map((row) => row[1])), ['retention.conversion']);
        assert.ok(frames.some((frame) => frame.metrics.counters.some(
          ([name, , count]) => name === 'wardx.internal.events_dropped' && count === 2
        )));
      } finally { await wardx.shutdown(); }
    });
  } finally { rmSync(dir, { recursive: true, force: true }); }
});

test('independent SDK workers merge overlapping distinct sketches at one server', async () => {
  await withServer(async (server, endpoint) => {
    const workerSubjects = [
      ['hid-a', 'hid-b', 'hid-c'],
      ['hid-b', 'hid-c', 'hid-d'],
      ['hid-a', 'hid-e']
    ];
    const workers = workerSubjects.map(() => createWardx({
      endpoint,
      projectKey: 'test-key',
      project: 'demo',
      role: 'game-server',
      appVersion: '2.4.1',
      environment: 'test',
      privacySalt: 'shared-cluster-privacy-salt',
      aggregateIntervalMs: 60_000,
      syncIntervalMs: 60_000
    }));
    try {
      for (let index = 0; index < workers.length; index += 1) {
        const distinct = workers[index].distinct('cluster.active_hids', { result: 'violating' });
        for (const subject of workerSubjects[index]) distinct.add(subject);
      }
      await Promise.all(workers.map((worker) => worker.flush()));

      const windows = server.wardx.registry.get('demo').aggregator.snapshot({
        role: 'game-server',
        names: ['cluster.active_hids']
      });
      const rows = windows.flatMap((window) => window.distincts);
      assert.equal(rows.length, 1);
      assert.equal(rows[0].precision, 9);
      assert.ok(rows[0].estimate >= 4 && rows[0].estimate <= 6, String(rows[0].estimate));

      const envelopes = server.wardx.sink.envelopes.filter(
        (envelope) => envelope.client.role === 'game-server'
      );
      assert.equal(new Set(envelopes.map((envelope) => envelope.client.instanceId)).size, 3);
      assert.doesNotMatch(JSON.stringify(envelopes), /hid-a|hid-b|hid-c|hid-d|hid-e/);
    } finally {
      await Promise.all(workers.map((worker) => worker.shutdown()));
    }
  });
});

test('tracer receives measure records and a sync record on flush', async () => {
  await withServer(async (_server, endpoint) => {
    const records = [];
    const wardx = createWardx({
      endpoint,
      projectKey: 'test-key',
      project: 'demo',
      role: 'client',
      appVersion: '1.0.0',
      environment: 'test',
      privacySalt: 'test-salt',
      aggregateIntervalMs: 60_000,
      syncIntervalMs: 60_000,
      tracer: {
        measure: (record) => records.push({ hook: 'measure', ...record }),
        sync: (record) => records.push({ hook: 'sync', ...record })
      }
    });
    try {
      wardx.counter('match.completed', { mode: 'ranked' }).inc();
      await wardx.flush();
      const measures = records.filter((row) => row.hook === 'measure');
      const syncs = records.filter((row) => row.hook === 'sync' && row.phase === 'flush');
      assert.equal(measures.length, 1);
      assert.equal(measures[0].name, 'match.completed');
      assert.ok(syncs.length >= 1);
      assert.equal(syncs[0].ok, true);
      assert.ok(syncs[0].frames >= 1);
    } finally {
      await wardx.shutdown();
    }
  });
});

test('createConsoleTracer writes one line per measure', () => {
  const lines = [];
  const tracer = createConsoleTracer({
    stream: { write: (chunk) => lines.push(String(chunk)) }
  });
  tracer.measure({
    type: 'counter',
    name: 'match.completed',
    dims: { mode: 'ranked' },
    op: 'inc',
    value: 1,
    noop: false
  });
  tracer.sync({
    phase: 'flush',
    frames: 1,
    bytesCompressed: 120,
    ms: 3.25,
    ok: true,
    configVersion: 12
  });
  assert.equal(lines.length, 2);
  assert.match(lines[0], /counter\s+match\.completed mode=ranked {2}inc 1/);
  assert.match(lines[1], /sync\s+flush frames=1 gzip=120B 3\.3ms ok config=12/);
});

test('flush storms share one pending sync behind a slow destination without losing counts', async () => {
  let releaseBootstrap;
  let bootstrapStarted;
  const blocked = new Promise((resolve) => { releaseBootstrap = resolve; });
  const started = new Promise((resolve) => { bootstrapStarted = resolve; });
  const envelopes = [];
  let active = 0;
  let maxActive = 0;
  const wardx = createWardx({
    endpoint: 'http://127.0.0.1:1',
    projectKey: 'test-key',
    project: 'demo',
    role: 'client',
    appVersion: '1.0.0',
    environment: 'test',
    privacySalt: 'test-salt',
    aggregateIntervalMs: 60_000,
    syncIntervalMs: 60_000
  });
  alignClock(wardx);
  wardx._transport = {
    post: async (body) => {
      active += 1;
      maxActive = Math.max(maxActive, active);
      envelopes.push(JSON.parse(gunzipSync(body).toString('utf8')));
      if (envelopes.length === 1) {
        bootstrapStarted();
        await blocked;
      }
      active -= 1;
      return { ok: true, status: 200, json: { ok: true, serverTime: Date.now(), configVersion: 0 } };
    },
    close() {}
  };
  try {
    await started;
    const counter = wardx.counter('operations');
    const pending = wardx._enqueueSync({});
    const flushes = [];
    for (let i = 0; i < 10000; i++) {
      counter.inc();
      flushes.push(wardx.flush());
      assert.equal(wardx._syncChain, pending);
    }
    assert.equal(envelopes.length, 1);
    releaseBootstrap();
    await pending;
    assert.equal(envelopes.length, 2);
    assert.ok((await Promise.all(flushes)).every((result) => result.ok));
    assert.equal(maxActive, 1);
    const operations = envelopes[1].frames.flatMap((frame) => frame.metrics.counters)
      .find((row) => row[0] === 'operations');
    assert.equal(operations[2], 10000);
    assert.equal(wardx._queuedSync, null);
    assert.deepEqual(wardx._core.takePendingFrames(), []);
  } finally {
    releaseBootstrap();
    await wardx.shutdown();
  }
});

test('a flush above the server item limit is delivered in accepted envelopes', async () => {
  await withServer(async (server, endpoint) => {
    const syncs = [];
    const wardx = createWardx({
      endpoint, projectKey: 'test-key', project: 'demo', role: 'client',
      appVersion: '1.0.0', environment: 'test', privacySalt: 'test-salt',
      aggregateIntervalMs: 60_000, syncIntervalMs: 60_000,
      tracer: { sync: (record) => syncs.push(record) }
    });
    try {
      await wardx._syncChain;
      syncs.length = 0;
      for (let metric = 0; metric < 12; metric++) {
        for (let series = 0; series < 1000; series++) wardx.counter(`bulk.${metric}`, { series: String(series) }).inc();
      }
      await wardx.flush();
      assert.ok(syncs.length > 1);
      assert.ok(syncs.every((record) => record.ok && record.status === 200), JSON.stringify(syncs));
      const envelopes = server.wardx.sink.envelopes.slice(-syncs.length);
      for (const envelope of envelopes) {
        const items = envelope.frames.reduce((sum, frame) => sum + FrameBuilder.rowCount(frame), 0);
        assert.ok(items <= 10000, `envelope carried ${items} items`);
      }
      const bulk = envelopes
        .flatMap((envelope) => envelope.frames)
        .flatMap((frame) => frame.metrics.counters)
        .filter((row) => row[0].startsWith('bulk.'));
      assert.equal(bulk.length, 12000);
    } finally {
      await wardx.shutdown();
    }
  });
});

test('envelopes respect maxEnvelopeBytes and a failed envelope discards the rest of the sync', async () => {
  const envelopes = [];
  const sizes = [];
  let failAt = 0;
  const wardx = createWardx({
    endpoint: 'http://127.0.0.1:1', projectKey: 'test-key', project: 'demo', role: 'client',
    appVersion: '1.0.0', environment: 'test', privacySalt: 'test-salt',
    aggregateIntervalMs: 60_000, syncIntervalMs: 60_000,
    maxFrameBytes: 2048, maxEnvelopeBytes: 8192
  });
  wardx._transport = {
    post: async (body) => {
      const json = gunzipSync(body);
      sizes.push(json.length);
      envelopes.push(JSON.parse(json.toString('utf8')));
      if (envelopes.length === failAt) return { ok: false, status: 503, json: null };
      return { ok: true, status: 200, json: { ok: true, serverTime: Date.now(), configVersion: 0 } };
    },
    close() {}
  };
  try {
    await wardx._syncChain;
    envelopes.length = 0;
    sizes.length = 0;
    for (let i = 0; i < 200; i++) wardx.event('sized', { i, text: 'x'.repeat(100) });
    await wardx.flush();
    assert.ok(envelopes.length > 1);
    assert.ok(sizes.every((size) => size <= 8192), JSON.stringify(sizes));
    const seqs = envelopes.flatMap((envelope) => envelope.frames.map((frame) => frame.seq));
    assert.deepEqual(seqs, seqs.map((_, i) => seqs[0] + i));
    const sent = envelopes.flatMap((envelope) => envelope.frames).flatMap((frame) => frame.events);
    assert.deepEqual(sent.map((row) => row[2].i), Array.from({ length: 200 }, (_, i) => i));

    for (let i = 0; i < 200; i++) wardx.event('sized', { i, text: 'x'.repeat(100) });
    await wardx._enqueueSnapshot();
    const pending = wardx._core.pendingFrames.length;
    envelopes.length = 0;
    failAt = 2;
    await wardx.flush();
    assert.equal(envelopes.length, 2);
    const delivered = envelopes[0].frames.length;
    assert.equal(wardx._core.pendingFrames.length, 0);
    await wardx._enqueueSnapshot();
    const failed = wardx._core.pendingFrames
      .flatMap((frame) => frame.metrics.counters)
      .find((row) => row[0] === 'wardx.internal.frames_failed');
    assert.equal(failed[2], pending - delivered);
  } finally {
    await wardx.shutdown();
  }
});

async function capturedClient(options = {}) {
  const recorded = { envelopes: [], closes: 0 };
  const wardx = createWardx({
    endpoint: 'http://127.0.0.1:1', projectKey: 'test-key', project: 'demo', role: 'client',
    appVersion: '1.0.0', environment: 'test', privacySalt: 'test-salt',
    aggregateIntervalMs: 60_000, syncIntervalMs: 60_000, ...options
  });
  alignClock(wardx);
  wardx._transport = {
    post: async (body) => {
      recorded.envelopes.push(JSON.parse(gunzipSync(body).toString('utf8')));
      return { ok: true, status: 200, json: { ok: true, serverTime: Date.now(), configVersion: 0 } };
    },
    close() { recorded.closes++; }
  };
  await wardx._syncChain;
  return { wardx, recorded };
}

function blockNextPost(wardx) {
  const started = Promise.withResolvers();
  const release = Promise.withResolvers();
  const post = wardx._transport.post;
  wardx._transport.post = async (body) => {
    wardx._transport.post = post;
    started.resolve();
    const response = await release.promise;
    return response ?? post(body);
  };
  return { started: started.promise, release: release.resolve };
}

test('lost exposures can be recorded again and stale sealed evidence cannot discard conversions', async () => {
  await withServer(async (server, endpoint) => {
    const control = server.wardx.control;
    const edit = () => ({ expectedVersion: control.getConfig('demo').version, reason: 'test delivery' });
    control.upsertExperiment('demo', {
      id: 'delay', enabled: true, allocation: 1, salt: 'stable', roles: ['client'],
      goalMetric: 'win', assignmentUnitKind: 'subject', terminalRetentionMs: 604800000,
      variants: [{ key: 'a', weight: 1, values: { 'message.delayMs': 500 } }]
    }, edit());
    const wardx = createWardx({ endpoint, projectKey: 'test-key', project: 'demo', role: 'client',
      appVersion: '1', environment: 'test', privacySalt: 'test-salt', maxBufferedEvents: 3 });
    const names = () => server.wardx.sink.envelopes.flatMap((e) => e.frames.flatMap((f) => f.events.map((row) => row[1])));
    try {
      await wardx._syncChain;
      wardx.identify('one');
      for (let i = 0; i < 3; i++) wardx.event('fill');
      wardx.config.get('message.delayMs', 0);
      assert.deepEqual(await wardx.flush(), { ok: false });
      wardx.config.get('message.delayMs', 0);
      wardx.experiment.goal('win');
      wardx.conversion('one', 'purchase');
      assert.deepEqual(await wardx.flush(), { ok: true });
      assert.deepEqual(names().slice(3), ['experiment.exposure', 'experiment.goal', 'retention.conversion']);

      const { started, release } = blockNextPost(wardx);
      const refresh = wardx.flush();
      await started;
      try {
        wardx.identify('two');
        wardx.config.get('message.delayMs', 0);
        wardx.experiment.goal('win');
        wardx.conversion('two', 'purchase');
        await wardx._enqueueSnapshot();
        control.setExperimentEnabled('demo', 'delay', false, edit());
      } finally { release(); }
      assert.deepEqual(await refresh, { ok: true });
      assert.deepEqual(await wardx.flush(), { ok: false });
      assert.deepEqual(names().slice(6), ['retention.conversion']);
      assert.deepEqual(await wardx.flush(), { ok: true });
    } finally { await wardx.shutdown(); }
  });
});

test('failed or evicted exposures invalidate queued goals and allow a new exposure', async () => {
  for (const evict of [false, true]) {
    const { wardx, recorded } = await capturedClient({ maxPendingFrames: evict ? 1 : 10 });
    try {
      wardx._core.applyConfig(1, { values: { flag: 0 }, experiments: [{
        id: 'test', enabled: true, allocation: 1, salt: 'stable', goalMetric: 'win',
        variants: [{ key: 'a', weight: 1, values: { flag: 1 } }]
      }] });
      wardx.identify('user');
      wardx.config.get('flag', 0);
      await wardx._enqueueSnapshot();
      const block = evict ? null : blockNextPost(wardx);
      const first = block && wardx.flush();
      if (block) await block.started;
      wardx.experiment.goal('win');
      wardx.conversion('user', 'purchase');
      if (block) {
        await wardx._enqueueSnapshot();
        block.release({ ok: false, status: 503 });
        assert.deepEqual(await first, { ok: false });
      }
      assert.deepEqual(await wardx.flush(), { ok: false });
      const events = () => recorded.envelopes.flatMap((e) => e.frames.flatMap((f) => f.events.map((r) => r[1])));
      assert.deepEqual(events(), ['retention.conversion']);
      wardx.config.get('flag', 0);
      wardx.experiment.goal('win');
      assert.deepEqual(await wardx.flush(), { ok: true });
      assert.deepEqual(events().slice(1), ['experiment.exposure', 'experiment.goal']);
    } finally { await wardx.shutdown(); }
  }
});

test('events and logs capture nested attributes when recorded', async () => {
  const { wardx, recorded } = await capturedClient();
  try {
    const attrs = { n: 1, items: [{ value: 'original' }] };
    wardx.event('one', attrs);
    wardx.log.info('one', attrs);
    attrs.n = 2;
    attrs.items[0].value = 'changed';
    assert.deepEqual(await wardx.flush(), { ok: true });
    const frames = recorded.envelopes.flatMap((e) => e.frames);
    const original = { n: 1, items: [{ value: 'original' }] };
    assert.deepEqual(frames.flatMap((f) => f.events)[0][2], original);
    assert.deepEqual(frames.flatMap((f) => f.logs)[0][3], original);
  } finally { await wardx.shutdown(); }
});

test('buffered attributes preserve JSON serializers and Buffer contents for events and logs', async () => {
  class Item {
    raw = 'internal';
    toJSON() { return { value: 'visible' }; }
  }
  const { wardx, recorded } = await capturedClient();
  try {
    const attrs = { item: new Item(), bytes: Buffer.from([2, 3]) };
    wardx.event('saved', attrs);
    wardx.log.info('saved', attrs);
    attrs.bytes[0] = 9;
    assert.deepEqual(await wardx.flush(), { ok: true });
    const frames = recorded.envelopes.flatMap((e) => e.frames);
    const expected = { item: { value: 'visible' }, bytes: { type: 'Buffer', data: [2, 3] } };
    assert.deepEqual(frames.flatMap((f) => f.events)[0][2], expected);
    assert.deepEqual(frames.flatMap((f) => f.logs)[0][3], expected);
  } finally { await wardx.shutdown(); }
});

test('throwing sync tracer cannot discard subsequent envelopes', async () => {
  let calls = 0;
  const { wardx, recorded } = await capturedClient({
    maxEnvelopeItems: 1,
    tracer: { sync(record) {
      if (record.phase !== 'flush' || !record.ok) return;
      if (++calls === 1) throw new Error('trace failed');
      if (calls === 2) return Promise.reject(new Error('async trace failed'));
    } }
  });
  try {
    wardx.event('early');
    wardx.conversion('buyer', 'purchase');
    assert.deepEqual(await wardx.flush(), { ok: true });
    assert.ok(calls > 1);
    const events = recorded.envelopes.flatMap((e) => e.frames.flatMap((f) => f.events));
    assert.deepEqual(events.map((row) => row[1]), ['early', 'retention.conversion']);
  } finally { await wardx.shutdown(); }
});

test('a config update between envelopes filters only changed experiments without revisiting payloads', async () => {
  const { wardx, recorded } = await capturedClient({ maxEnvelopeItems: 8 });
  try {
    const experiment = (id, value) => ({
      id, enabled: true, allocation: 1, salt: 'stable', goalMetric: id,
      variants: [{ key: 'a', weight: 1, values: { [id]: value } }]
    });
    const values = { changed: 0, kept: 0 };
    wardx._core.applyConfig(1, { values, experiments: [experiment('changed', 1), experiment('kept', 1)] });
    wardx.identify('user');
    wardx.event('before');
    await wardx._enqueueSnapshot();
    wardx.config.get('changed', 0);
    wardx.config.get('kept', 0);
    let visits = 0;
    wardx.event('sealed', { toJSON() { visits++; return { value: visits }; } });
    await wardx._enqueueSnapshot();
    const sealedVisits = visits;
    const post = wardx._transport.post;
    wardx._transport.post = async (body) => {
      wardx._transport.post = post;
      const response = await post(body);
      response.json.configVersion = 2;
      response.json.configContext = 'a'.repeat(16);
      response.json.config = { values, experiments: [experiment('changed', 2), experiment('kept', 1)] };
      return response;
    };
    assert.deepEqual(await wardx.flush(), { ok: false });
    const events = recorded.envelopes.flatMap((e) => e.frames.flatMap((f) => f.events));
    assert.deepEqual(events.map((row) => row[1]), ['before', 'experiment.exposure', 'sealed']);
    assert.equal(events[1][2].experiment, 'kept');
    assert.equal(visits, sealedVisits);
    assert.deepEqual(await wardx.flush(), { ok: true });
  } finally { await wardx.shutdown(); }
});

test('shutdown drains concurrent conversions and does not confirm writes after close', async () => {
  const { wardx, recorded } = await capturedClient();
  const { started, release } = blockNextPost(wardx);
  wardx.event('first');
  const closing = wardx.shutdown();
  await started;
  wardx.conversion('one', 'purchase');
  const late = wardx.flush();
  release();
  await closing;
  assert.deepEqual(await late, { ok: true });
  assert.deepEqual(recorded.envelopes.flatMap((e) => e.frames.flatMap((f) => f.events.map((row) => row[1]))),
    ['first', 'retention.conversion']);
  wardx.conversion('two', 'purchase');
  assert.deepEqual(await wardx.flush(), { ok: false });
  assert.equal(recorded.closes, 1);
});

test('flush reports a cardinality drop once and delivers the admitted series', async () => {
  const { wardx, recorded } = await capturedClient({ maxSeriesPerMetric: 1 });
  try {
    wardx.counter('purchase', { region: 'a' }).inc();
    const rejected = wardx.counter('purchase', { region: 'b' });
    rejected.inc();
    assert.deepEqual(await wardx.flush(), { ok: false });
    const rows = recorded.envelopes.flatMap((e) => e.frames.flatMap((f) => f.metrics.counters));
    assert.deepEqual(rows.filter(([name]) => name === 'purchase'), [['purchase', { region: 'a' }, 1]]);
    wardx.counter('purchase', { region: 'b' }).inc();
    assert.deepEqual(await wardx.flush(), { ok: false });
    rejected.add(2);
    assert.deepEqual(await wardx.flush(), { ok: false });
    assert.deepEqual(await wardx.flush(), { ok: true });
  } finally { await wardx.shutdown(); }
});

test('queued flush sees a conversion lost during initial clock alignment', async () => {
  const { wardx } = await capturedClient();
  wardx._core._clockOffsetMs = null;
  const { started, release } = blockNextPost(wardx);
  try {
    const first = wardx.flush();
    await started;
    wardx.conversion('buyer', 'purchase');
    const next = wardx.flush();
    const post = wardx._transport.post;
    let rejected = 0;
    wardx._transport.post = async (body) => {
      const { frames } = JSON.parse(gunzipSync(body).toString());
      if (frames.some((f) => f.events.some((e) => e[1] === 'retention.conversion'))) {
        rejected++;
        return { ok: false, status: 503, json: null };
      }
      return post(body);
    };
    release();
    assert.deepEqual(await Promise.all([first, next]), [{ ok: false }, { ok: false }]);
    assert.equal(rejected, 1);
    assert.deepEqual(await wardx.flush(), { ok: true });
  } finally {
    release();
    await wardx.shutdown();
  }
});

test('queued flushes share later snapshot losses without failing the in-flight flush', async () => {
  const { wardx, recorded } = await capturedClient({ maxBufferedEvents: 1 });
  const { started, release } = blockNextPost(wardx);
  try {
    wardx.event('first');
    const first = wardx.flush();
    await started;
    wardx.event('next');
    wardx.event('overflow');
    await wardx._enqueueSnapshot();
    const next = wardx.flush();
    const joined = wardx.flush();
    release();
    const results = await Promise.all([first, next, joined]);
    assert.deepEqual(results, [{ ok: true }, { ok: false }, { ok: false }]);
    assert.deepEqual(recorded.envelopes.slice(1).map((envelope) =>
      envelope.frames.flatMap((frame) => frame.events.map((row) => row[1]))), [['first'], ['next']]);
    assert.deepEqual(await wardx.flush(), { ok: true });
  } finally {
    release();
    await wardx.shutdown();
  }
});

test('a failed in-flight flush does not fail the next successful batch', async () => {
  const { wardx } = await capturedClient();
  const { started, release } = blockNextPost(wardx);
  try {
    wardx.event('lost');
    const first = wardx.flush();
    await started;
    wardx.event('delivered');
    const next = wardx.flush();
    release({ ok: false, status: 503, json: null });
    assert.deepEqual(await Promise.all([first, next]), [{ ok: false }, { ok: true }]);
  } finally {
    release();
    await wardx.shutdown();
  }
});

test('a failed background batch is reported once by the queued flush', async () => {
  const { wardx } = await capturedClient();
  const { started, release } = blockNextPost(wardx);
  try {
    wardx.event('lost');
    await wardx._enqueueSnapshot();
    const tick = wardx._enqueueSync({});
    await started;
    const next = wardx.flush();
    release({ ok: false, status: 503, json: null });
    assert.equal(await tick, false);
    assert.deepEqual(await next, { ok: false });
    assert.deepEqual(await wardx.flush(), { ok: true });
  } finally {
    release();
    await wardx.shutdown();
  }
});

test('flush requires an affirmative sync response even after clock alignment', async () => {
  const { wardx } = await capturedClient();
  try {
    for (const json of [{ ok: false }, {}, null]) {
      wardx._transport.post = async () => ({ ok: true, status: 200, json });
      wardx.conversion('subject', 'purchase');
      assert.deepEqual(await wardx.flush(), { ok: false });
    }
  } finally { await wardx.shutdown(); }
});

test('invalid sync config cannot poison the context sent on subsequent requests', async () => {
  const { wardx, recorded } = await capturedClient();
  const post = wardx._transport.post;
  try {
    wardx._transport.post = async () => ({
      ok: true, status: 200,
      json: { ok: true, serverTime: Date.now(), configVersion: 1, configContext: 'bad',
        config: { values: { stale: true }, experiments: [] } }
    });
    assert.deepEqual(await wardx.flush(), { ok: false });
    assert.equal(wardx.config.get('stale', false), false);
    wardx._transport.post = post;
    await wardx.flush();
    assert.equal(recorded.envelopes.at(-1).configContext, undefined);
  } finally { await wardx.shutdown(); }
});

test('flush reports log overflow and oversized metric rows', async () => {
  const { wardx } = await capturedClient({ maxBufferedLogs: 1, maxFrameBytes: 1024 });
  try {
    wardx.log.info('first');
    wardx.log.error('replacement');
    assert.deepEqual(await wardx.flush(), { ok: false });
    assert.deepEqual(await wardx.flush(), { ok: true });
    wardx.histogram('large', { buckets: Array.from({ length: 400 }, (_, i) => i) }).observe(1);
    assert.deepEqual(await wardx.flush(), { ok: false });
  } finally { await wardx.shutdown(); }
});

test('tight envelope budgets split rows around metadata and report only unsendable rows', async () => {
  const { wardx, recorded } = await capturedClient({ maxFrameBytes: 1024, maxEnvelopeBytes: 1100 });
  try {
    for (let i = 0; i < 4; i++) wardx.event('fits', { i, text: 'é'.repeat(150) });
    assert.deepEqual(await wardx.flush(), { ok: true });
    wardx.event('too.large', { text: 'x'.repeat(800) });
    wardx.event('still.fits');
    const result = await wardx.flush();
    assert.ok(recorded.envelopes.every((e) => Buffer.byteLength(JSON.stringify(e)) <= 1100));
    assert.deepEqual(result, { ok: false });
    const events = recorded.envelopes.flatMap((e) => e.frames.flatMap((frame) => frame.events));
    assert.deepEqual(events.map((row) => row[1]), ['fits', 'fits', 'fits', 'fits', 'still.fits']);
  } finally { await wardx.shutdown(); }
});

test('growing attributes cannot push sealed frames over the envelope limit or block later frames', async () => {
  const { wardx, recorded } = await capturedClient({ maxFrameBytes: 1024, maxEnvelopeBytes: 1100 });
  try {
    wardx.event('large', { text: 'x'.repeat(500) });
    await wardx._enqueueSnapshot();
    wardx.setAttributes({ text: 'x'.repeat(300) });
    wardx.event('small');
    assert.deepEqual(await wardx.flush(), { ok: false });
    assert.ok(recorded.envelopes.every((e) => Buffer.byteLength(JSON.stringify(e)) <= 1100));
    const events = recorded.envelopes.flatMap((e) => e.frames.flatMap((frame) => frame.events));
    assert.deepEqual(events.map((row) => row[1]), ['small']);
  } finally { await wardx.shutdown(); }
});

test('oversized metadata is never sent even with no pending frames', async () => {
  const { wardx, recorded } = await capturedClient({ maxFrameBytes: 1024, maxEnvelopeBytes: 1100 });
  try {
    wardx.setAttributes({ text: 'x'.repeat(1000) });
    assert.deepEqual(await wardx.flush(), { ok: false });
    assert.equal(recorded.envelopes.length, 1);
    wardx.setAttributes({});
    await wardx.flush();
    assert.ok(recorded.envelopes.length > 1);
  } finally { await wardx.shutdown(); }
});

test('sending uses sealed snapshot JSON without revisiting event payloads', async () => {
  const { wardx, recorded } = await capturedClient();
  try {
    let visits = 0;
    const attrs = { toJSON() { visits++; return { text: '東京 🧪' }; } };
    wardx.event('sealed', attrs);
    await wardx._enqueueSnapshot();
    const snapshotVisits = visits;
    assert.ok(snapshotVisits > 0);
    attrs.toJSON = () => { throw new Error('sealed payload serialized again'); };
    await wardx.flush();
    assert.equal(visits, snapshotVisits);
    const events = recorded.envelopes.at(-1).frames.flatMap((frame) => frame.events);
    assert.equal(events.find((row) => row[1] === 'sealed')[2].text, '東京 🧪');
  } finally { await wardx.shutdown(); }
});

test('snapshot storms stay bounded and shutdown waits for late measurements', async (t) => {
  const { wardx, recorded } = await capturedClient();
  let release;
  let notify;
  const blocked = new Promise((resolve) => { release = resolve; });
  const entered = new Promise((resolve) => { notify = resolve; });
  const snapshot = wardx._core._snapshotIfDirtyAsync.bind(wardx._core);
  let calls = 0;
  let active = 0;
  let maxActive = 0;
  t.mock.method(wardx._core, '_snapshotIfDirtyAsync', async () => {
    calls++;
    active++;
    maxActive = Math.max(maxActive, active);
    try {
      const batch = await snapshot();
      if (calls === 1) {
        notify();
        await blocked;
      }
      return batch;
    } finally { active--; }
  });
  try {
    const counter = wardx.counter('snapshot.operations');
    counter.inc();
    const first = wardx._enqueueSnapshot();
    await entered;
    counter.add(9);
    wardx.event('during-snapshot');
    const pending = wardx._enqueueSnapshot();
    for (let i = 0; i < 10000; i++) assert.equal(wardx._enqueueSnapshot(), pending);
    const flush = wardx.flush();
    const shutdown = wardx.shutdown();
    await new Promise((resolve) => setImmediate(resolve));
    assert.equal(calls, 1);
    assert.equal(recorded.envelopes.length, 1);
    assert.equal(recorded.closes, 0);
    release();
    await Promise.all([first, pending, flush, shutdown]);
    assert.equal(calls, 2);
    assert.equal(maxActive, 1);
    assert.equal(recorded.closes, 1);
    const frames = recorded.envelopes.flatMap((envelope) => envelope.frames);
    assert.deepEqual(frames.map((frame) => frame.seq), frames.map((_, i) => i + 1));
    assert.equal(frames.flatMap((frame) => frame.metrics.counters)
      .filter((row) => row[0] === 'snapshot.operations').reduce((sum, row) => sum + row[2], 0), 10);
    assert.equal(frames.flatMap((frame) => frame.events).filter((row) => row[1] === 'during-snapshot').length, 1);
    assert.equal(wardx._core.pendingFrames.length, 0);
    assert.equal(wardx._queuedSnapshot, null);
    assert.deepEqual(await wardx.flush(), { ok: true });
    assert.equal(recorded.envelopes.length, 2, 'late flushes do not restart work after shutdown');
    assert.equal(wardx._queuedSync, null);
  } finally {
    release();
    await wardx.shutdown();
  }
});

test('invalid attributes are reported without losing other rows', async () => {
  const { wardx, recorded } = await capturedClient();
  try {
    wardx.event('invalid', { value: 1n });
    wardx.log.info('invalid', { toJSON() { throw new Error('invalid log'); } });
    wardx.conversion('buyer', 'purchase');
    assert.deepEqual(await wardx.flush(), { ok: false });
    const frames = recorded.envelopes.flatMap((e) => e.frames);
    assert.deepEqual(frames.flatMap((f) => f.events.map((e) => e[1])), ['retention.conversion']);
    assert.deepEqual(frames.flatMap((f) => f.logs), []);
    const counters = frames.flatMap((f) => f.metrics.counters);
    for (const name of ['wardx.internal.events_dropped', 'wardx.internal.logs_dropped']) {
      assert.equal(counters.find((row) => row[0] === name)[2], 1);
    }
    assert.deepEqual(await wardx.flush(), { ok: true });
  } finally { await wardx.shutdown(); }
});

test('failed async snapshots are discarded, counted and do not poison later flushes', async () => {
  const { wardx, recorded } = await capturedClient();
  try {
    wardx.event('invalid-snapshot', {});
    // Inject an encoding failure after the buffer has validated the attributes.
    wardx._core.events.buf[0][2].value = 1n;
    assert.deepEqual(await wardx.flush(), { ok: false });
    wardx.counter('recovered').inc();
    assert.deepEqual(await wardx.flush(), { ok: true });
    const frames = recorded.envelopes.at(-1).frames;
    const counters = frames.flatMap((frame) => frame.metrics.counters);
    assert.equal(counters.find((row) => row[0] === 'wardx.internal.frames_failed')[2], 1);
    assert.equal(counters.find((row) => row[0] === 'recovered')[2], 1);
    assert.ok(recorded.envelopes.every((envelope) => envelope.frames.every((frame) => frame.events.length === 0)));
  } finally { await wardx.shutdown(); }
});

test('concurrent shutdown callers share final flush and close once', async () => {
  let releaseBootstrap;
  let posts = 0;
  let closes = 0;
  const bootstrap = new Promise((resolve) => {
    releaseBootstrap = resolve;
  });
  const wardx = createWardx({
    endpoint: 'http://127.0.0.1:1',
    projectKey: 'test-key',
    project: 'demo',
    role: 'client',
    appVersion: '1.0.0',
    environment: 'test',
    privacySalt: 'test-salt',
    aggregateIntervalMs: 60_000,
    syncIntervalMs: 60_000
  });
  alignClock(wardx);
  wardx._transport = {
    post: async () => {
      posts += 1;
      if (posts === 1) await bootstrap;
      return { ok: true, status: 200, json: { ok: true, serverTime: Date.now(), configVersion: 0 } };
    },
    close: () => {
      closes += 1;
    }
  };
  await new Promise((resolve) => setImmediate(resolve));
  wardx.event('pending-at-shutdown');
  const first = wardx.shutdown();
  const second = wardx.shutdown();
  assert.equal(first, second);
  releaseBootstrap();
  await Promise.all([first, second]);
  assert.equal(posts, 2);
  assert.equal(closes, 1);
});

test('failed frames stay at-most-once and frames_failed is sent on the next flush', async () => {
  const envelopes = [];
  let posts = 0;
  const wardx = createWardx({
    endpoint: 'http://127.0.0.1:1',
    projectKey: 'test-key',
    project: 'demo',
    role: 'client',
    appVersion: '1.0.0',
    environment: 'test',
    privacySalt: 'test-salt',
    aggregateIntervalMs: 60_000,
    syncIntervalMs: 60_000
  });
  wardx._transport = {
    post: async (body) => {
      posts += 1;
      envelopes.push(JSON.parse(gunzipSync(body).toString('utf8')));
      if (posts === 2) return { ok: false, status: 503, json: null };
      return { ok: true, status: 200, json: { ok: true, serverTime: Date.now(), configVersion: 0 } };
    },
    close() {}
  };
  await new Promise((resolve) => setImmediate(resolve));
  wardx.counter('lost-on-failure').inc();
  await wardx.flush();
  await wardx.flush();
  const failedMetric = envelopes[2].frames
    .flatMap((frame) => frame.metrics.counters)
    .find((row) => row[0] === 'wardx.internal.frames_failed');
  const lostCounterAttempts = envelopes
    .flatMap((envelope) => envelope.frames)
    .flatMap((frame) => frame.metrics.counters)
    .filter((row) => row[0] === 'lost-on-failure');
  assert.equal(failedMetric[2], 1);
  assert.equal(lostCounterAttempts.length, 1);
  await wardx.shutdown();
});

test('real connection failure is at-most-once and reports frames_failed after recovery', async () => {
  const probe = createServer();
  const reserved = await listen(probe, 0, '127.0.0.1');
  const port = reserved.port;
  await new Promise((resolve, reject) => probe.close((error) => (error ? reject(error) : resolve())));

  const endpoint = `http://127.0.0.1:${port}`;
  const wardx = createWardx({
    endpoint,
    projectKey: 'test-key',
    project: 'demo',
    role: 'client',
    appVersion: '1.0.0',
    environment: 'test',
    privacySalt: 'test-salt',
    aggregateIntervalMs: 60_000,
    syncIntervalMs: 60_000,
    httpTimeoutMs: 1000
  });
  alignClock(wardx);
  await wardx._syncChain;
  wardx.counter('discarded-on-failure').inc();
  await wardx.flush();

  const server = createIngestServer(testServerConfig());
  await listen(server, port, '127.0.0.1');
  try {
    await wardx.flush();
    const receivedCounters = server.wardx.sink.envelopes
      .flatMap((envelope) => envelope.frames)
      .flatMap((frame) => frame.metrics.counters);
    assert.equal(receivedCounters.some((row) => row[0] === 'discarded-on-failure'), false);
    const failed = receivedCounters.find((row) => row[0] === 'wardx.internal.frames_failed');
    assert.ok(failed);
    assert.ok(failed[2] >= 1);
  } finally {
    await wardx.shutdown();
    await new Promise((resolve, reject) => server.close((error) => (error ? reject(error) : resolve())));
  }
});


test('disabled SDK leaves telemetry inert without connections or scheduling', async (t) => {
  const unexpected = () => { throw new Error('disabled client performed work'); };
  t.mock.method(globalThis, 'setInterval', unexpected);
  t.mock.method(globalThis, 'setTimeout', unexpected);
  const unreadable = new Proxy({}, { get: unexpected, ownKeys: unexpected });
  const options = { enabled: false, tracer: unreadable };
  const wardx = createWardx(options);
  const counter = wardx.counter('requests', unreadable);
  const gauge = wardx.gauge('load', unreadable);
  const histogram = wardx.histogram('latency', unreadable);
  const distinct = wardx.distinct('users', unreadable);
  const stop = wardx.timer('duration', unreadable);
  const fallback = { value: 7 };
  options.enabled = true;
  wardx.settings.enabled = true;
  for (let i = 0; i < 2; i++) {
    counter.inc();
    counter.add(3);
    gauge.set(5);
    histogram.observe(12, unreadable);
    distinct.add(unreadable);
    stop(unreadable);
    wardx.event('event', unreadable);
    wardx.identify(unreadable);
    wardx.retentionActivity(unreadable);
    wardx.retentionActivity(unreadable, unreadable);
    wardx.conversion(unreadable, unreadable);
    for (const level of ['debug', 'info', 'warn', 'error']) wardx.log[level]('message', unreadable);
    wardx.experiment.goal('goal', unreadable);
    assert.equal(wardx.config.get('key', fallback, unreadable), fallback);
    await wardx.flush();
    await wardx.shutdown();
  }
  assert.equal(wardx._transport, undefined);
  assert.equal(wardx._aggregateTimer, undefined);
  assert.equal(wardx._syncTimer, undefined);
  assert.equal(wardx._core.metrics, undefined);
  assert.equal(wardx._core.events, undefined);
  assert.equal(wardx._core.logs, undefined);
});

test('only boolean false disables SDK validation', () => {
  for (const enabled of [true, undefined]) {
    assert.throws(() => createWardx({ enabled }), /missing required keys/);
  }
  for (const enabled of [null, 0, 'false']) {
    assert.throws(() => createWardx({ enabled }), /enabled must be a boolean/);
  }
});

function skewedClient(respond) {
  const envelopes = [];
  const wardx = createWardx({
    endpoint: 'http://127.0.0.1:1', projectKey: 'test-key', project: 'demo', role: 'client',
    appVersion: '1.0.0', environment: 'test', privacySalt: 'test-salt',
    aggregateIntervalMs: 60_000, syncIntervalMs: 60_000
  });
  wardx._transport = {
    post: async (body) => {
      envelopes.push(JSON.parse(gunzipSync(body).toString('utf8')));
      return respond(envelopes.length);
    },
    close() {}
  };
  return { wardx, envelopes };
}

test('frames follow the server clock when the device clock is ahead', async () => {
  const deviceAheadMs = 600_000;
  const { wardx, envelopes } = skewedClient(() => ({
    ok: true, status: 200, json: { ok: true, serverTime: Date.now() - deviceAheadMs, configVersion: 0 }
  }));
  try {
    wardx.counter('before.alignment').inc();
    wardx.event('before.alignment');
    const before = Date.now();
    await wardx._syncChain;
    const after = Date.now();
    assert.equal(envelopes.length, 2, 'unaligned bootstrap learns the clock, then sends frames');
    assert.equal(envelopes[0].frames.length, 0, 'first envelope carries no frames');
    const [frame] = envelopes[1].frames;
    const [eventTime, eventName] = frame.events[0];
    assert.equal(eventName, 'before.alignment');
    assert.ok(frame.from <= eventTime && eventTime <= frame.to, 'shifted window still contains its events');
    // The offset comes from a request midpoint, so it can be off by half a round trip within [before, after].
    const estimateError = Math.ceil((after - before) / 2);
    assert.ok(
      frame.to >= before - deviceAheadMs && frame.to <= after - deviceAheadMs + estimateError,
      'frame end is in server time'
    );

    wardx.gauge('after.alignment').set(1);
    await wardx.flush();
    assert.equal(envelopes.length, 3, 'aligned flush sends once');
    const gauge = envelopes[2].frames[0].metrics.gauges.find((row) => row[0] === 'after.alignment');
    assert.ok(gauge[3] <= Date.now() - deviceAheadMs + estimateError, 'gauge timestamp is in server time');
  } finally {
    await wardx.shutdown();
  }
});

test('frames wait until a sync learns the server clock', async () => {
  const { wardx, envelopes } = skewedClient((count) => (count === 1
    ? { ok: false, status: 503, json: null }
    : { ok: true, status: 200, json: { ok: true, serverTime: Date.now(), configVersion: 0 } }));
  try {
    await wardx._syncChain;
    wardx.counter('startup').inc();
    await wardx._enqueueSnapshot();
    assert.equal(wardx._core.pendingFrames.length, 0, 'no frame is captured before the server clock is known');
    await wardx._enqueueSync({});
    assert.equal(envelopes.length, 2, 'unaligned tick sends an envelope to learn the clock');
    assert.equal(envelopes[1].frames.length, 0, 'tick envelope carries no frames');
    await wardx.flush();
    assert.equal(envelopes.length, 3, 'aligned flush sends once');
    assert.ok(envelopes[2].frames[0].metrics.counters.some((row) => row[0] === 'startup'), 'startup data follows alignment');
  } finally {
    await wardx.shutdown();
  }
});

test('a sync response without serverTime fails the sync', async () => {
  const { wardx, envelopes } = skewedClient(() => ({ ok: true, status: 200, json: { ok: true, configVersion: 0 } }));
  try {
    wardx.counter('never.aligned').inc();
    await wardx._syncChain;
    assert.equal(envelopes.length, 1, 'no frames follow a response without serverTime');
    assert.equal(wardx._core._clockAligned, false);
    assert.ok(wardx._core.internal.framesFailed >= 1, 'contract violation is counted');
  } finally {
    await wardx.shutdown();
  }
});

test('a failed sync that carried no frames does not fail the next flush', async () => {
  let posts = 0;
  const wardx = createWardx({
    endpoint: 'http://127.0.0.1:1', projectKey: 'test-key', project: 'demo', role: 'client', appVersion: '1.0.0',
    environment: 'test', privacySalt: 'test-salt', aggregateIntervalMs: 60_000, syncIntervalMs: 60_000
  });
  wardx._transport = {
    post: async () => {
      posts += 1;
      if (posts === 1) return { ok: false, status: 503, json: null };
      return { ok: true, status: 200, json: { ok: true, serverTime: Date.now(), configVersion: 0 } };
    },
    close() {}
  };
  try {
    await wardx._syncChain;
    assert.equal(posts, 1, 'the bootstrap sync, before the server answers, failed');
    wardx.conversion('buyer', 'purchase');
    assert.deepEqual(await wardx.flush(), { ok: true });
  } finally {
    await wardx.shutdown();
  }
});

test('flush reports whether everything recorded since the previous flush reached the server', async () => {
  const settings = {
    projectKey: 'test-key', project: 'demo', role: 'client', appVersion: '1.0.0', environment: 'test',
    privacySalt: 'test-salt', aggregateIntervalMs: 60_000, syncIntervalMs: 60_000, maxBufferedEvents: 2
  };
  await withServer(async (server, endpoint) => {
    const wardx = createWardx({ ...settings, endpoint });
    try {
      wardx.conversion('buyer', 'purchase');
      assert.deepEqual(await wardx.flush(), { ok: true });
      for (let i = 0; i < 3; i++) wardx.conversion(`buyer-${i}`, 'purchase');
      assert.deepEqual(await wardx.flush(), { ok: false }, 'the buffer dropped the third conversion');
      assert.deepEqual(await wardx.flush(), { ok: true }, 'only losses after the previous flush call count');
      const events = server.wardx.sink.envelopes.flatMap((envelope) => envelope.frames.flatMap((frame) => frame.events));
      assert.equal(events.filter((row) => row[1] === 'retention.conversion').length, 3);
    } finally {
      await wardx.shutdown();
    }
  });
  const down = createWardx({ ...settings, endpoint: 'http://127.0.0.1:1' });
  try {
    down.conversion('buyer', 'purchase');
    assert.deepEqual(await down.flush(), { ok: false });
    assert.deepEqual(await down.flush(), { ok: false });
  } finally {
    await down.shutdown();
  }
  assert.deepEqual(await createWardx({ enabled: false }).flush(), { ok: true });
});
