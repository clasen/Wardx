import assert from 'node:assert/strict';
import { test } from 'node:test';
import { FrameAggregator, rankOutcomes } from '../src/aggregation/FrameAggregator.js';
import { HyperLogLog } from '@wardx/core';
import { sampleEnvelope } from './helpers.js';

function aggregator(max = 2) {
  return new FrameAggregator({
    aggregateRetentionMinutes: 60,
    aggregateMaxSeriesPerMetric: max,
    aggregateInstanceTtlMs: 120000
  });
}

test('bounded rankings preserve full-sort order including ties and do not mutate inputs', () => {
  const rows = Array.from({ length: 127 }, (_, index) => ({
    name: `metric.${index % 9}`, value: (index * 37) % 19, count: index % 7, max: (index * 13) % 17,
    role: `role.${index % 3}`, index
  }));
  const comparators = {
    counter: (a, b) => b.value - a.value,
    event: (a, b) => b.count - a.count,
    histogram: (a, b) => b.max - a.max || b.count - a.count,
    log: (a, b) => b.count - a.count || a.name.localeCompare(b.name)
  };
  const original = structuredClone(rows);
  for (const [kind, compare] of Object.entries(comparators)) {
    for (const limit of [0, 1, 3, 17, 126, 127, 200, undefined]) {
      const expected = rows.slice().sort(compare);
      assert.deepEqual(rankOutcomes(rows, kind, limit), limit === undefined ? expected : expected.slice(0, limit));
    }
  }
  assert.deepEqual(rows, original);
});

function distinctBody(ids, salt = 'test-salt') {
  const hll = new HyperLogLog('shot.traffic.hids', null, salt);
  for (const id of ids) hll.add(id);
  return hll.snapshot();
}

test('role totals exclude activity from other roles in an empty window for the requested role', () => {
  const agg = aggregator();
  agg.ingest(sampleEnvelope());
  const [all] = agg.snapshot();
  assert.deepEqual([all.frames, all.events, all.logs], [1, 1, 1]);
  const [other] = agg.snapshot({ role: 'worker' });
  assert.deepEqual([other.frames, other.events, other.logs], [0, 0, 0]);
});

test('aggregate series keys preserve dimension types and embedded separators across workers', () => {
  const agg = aggregator(4);
  const now = Date.now();
  const dims = [{ build: 1 }, { build: '1' }, { a: 'x\nb=y' }, { a: 'x', b: 'y' }];
  for (const value of dims) agg.ingest(envelopeWithCounters([['requests', value, 1]], now));
  agg.ingest(envelopeWithCounters([['requests', { b: 'y', a: 'x' }, 1]], now));
  assert.deepEqual(agg.snapshot()[0].counters.map((row) => row.value), [1, 1, 1, 2]);
});

test('FrameAggregator merges overlapping HLL sketches across workers', () => {
  const agg = aggregator();
  const now = Date.now();
  for (const ids of [['hid-a', 'hid-b'], ['hid-b', 'hid-c']]) {
    const envelope = envelopeWithCounters([], now);
    envelope.frames[0].metrics.distincts = [
      ['shot.traffic.hids', { result: 'violating' }, distinctBody(ids)]
    ];
    agg.ingest(envelope);
  }
  const row = agg.snapshot()[0].distincts[0];
  assert.equal(row.name, 'shot.traffic.hids');
  assert.deepEqual(row.dims, { result: 'violating' });
  assert.ok(row.estimate >= 2 && row.estimate <= 4, String(row.estimate));
  assert.equal('body' in row, false);
  assert.doesNotMatch(JSON.stringify(agg.windowsSnapshot()), /hid-a|hid-b|hid-c/);
});

function syncSeconds(agg, role, instanceId, minute, fromSecond, toSecond) {
  const frames = [];
  for (let second = fromSecond; second < toSecond; second++) {
    const from = minute + second * 1000;
    frames.push({
      seq: second + 1,
      from,
      to: from + 1000,
      metrics: { counters: [], gauges: [], histograms: [] },
      events: [],
      logs: []
    });
  }
  agg.ingest(sampleEnvelope({ client: { role, instanceId }, frames }));
}

test('a role still delivering a minute reads as incomplete, not as an outage', (t) => {
  const minute = Date.UTC(2026, 9, 29, 11, 35);
  let now = minute + 70_000;
  t.mock.method(Date, 'now', () => now);
  const agg = aggregator();
  syncSeconds(agg, 'shot', 'shot-a', minute, 0, 70);
  syncSeconds(agg, 'shot', 'shot-b', minute, 0, 30);
  syncSeconds(agg, 'app', 'app-a', minute, 0, 70);

  let [first, second] = agg.snapshot();
  assert.equal(first.complete, false);
  assert.deepEqual(first.roles.shot, { frames: 90, events: 0, logs: 0, complete: false });
  assert.equal(first.roles.app.complete, true);
  assert.equal(second.complete, false);
  assert.deepEqual(second.roles.shot, { frames: 10, events: 0, logs: 0, complete: false });
  assert.equal(second.roles.app.complete, false);

  syncSeconds(agg, 'shot', 'shot-b', minute, 30, 70);
  [first, second] = agg.snapshot();
  assert.equal(first.complete, true);
  assert.deepEqual(first.roles.shot, { frames: 120, events: 0, logs: 0, complete: true });
  assert.equal(second.complete, false);
});

test('a live role without frames yet in a window is listed as pending', (t) => {
  const minute = Date.UTC(2026, 9, 29, 11, 35);
  let now = minute + 125_000;
  t.mock.method(Date, 'now', () => now);
  const agg = aggregator();
  syncSeconds(agg, 'shot', 'shot-a', minute, 0, 50);
  syncSeconds(agg, 'app', 'app-a', minute, 0, 125);

  const windows = agg.snapshot();
  assert.deepEqual(windows.map((window) => window.complete), [false, false, false]);
  assert.deepEqual(windows[1].roles.shot, { frames: 0, events: 0, logs: 0, complete: false });
  assert.equal(windows[1].roles.app.complete, true);
  assert.deepEqual(agg.snapshot({ role: 'app' }).map((window) => window.complete), [true, true, false]);
  assert.deepEqual(agg.snapshot({ role: 'shot' }).map((window) => window.complete), [false, false, false]);
});

test('an instance that stops syncing stops holding its role back after the TTL', (t) => {
  const minute = Date.UTC(2026, 9, 29, 11, 35);
  let now = minute + 60_000;
  t.mock.method(Date, 'now', () => now);
  const agg = aggregator();
  syncSeconds(agg, 'shot', 'shot-a', minute, 0, 30);
  syncSeconds(agg, 'app', 'app-a', minute, 0, 60);
  now += 120_001;
  syncSeconds(agg, 'app', 'app-a', minute, 60, 120);

  const windows = agg.snapshot();
  assert.deepEqual(windows.map((window) => window.complete), [true, true]);
  assert.deepEqual(windows[0].roles.shot, { frames: 30, events: 0, logs: 0, complete: true });
  assert.equal('shot' in windows[1].roles, false);
});

function envelopeWithCounters(rows, now = Date.now()) {
  return sampleEnvelope({
    frames: [
      {
        seq: 1,
        from: now,
        to: now + 1,
        metrics: { counters: rows, gauges: [], histograms: [] },
        events: [],
        logs: []
      }
    ]
  });
}

test('FrameAggregator rejects a missing series cap', () => {
  assert.throws(
    () => new FrameAggregator({ aggregateRetentionMinutes: 60, aggregateInstanceTtlMs: 120000 }),
    /aggregateMaxSeriesPerMetric must be an integer >= 1/
  );
});

test('FrameAggregator caps new series per metric name and still merges existing ones', () => {
  const agg = aggregator(2);
  const now = Date.now();
  agg.ingest(
    envelopeWithCounters(
      [
        ['by.user', { userId: 'a' }, 1],
        ['by.user', { userId: 'b' }, 1],
        ['by.user', { userId: 'c' }, 9],
        ['http.ok', { route: '/x' }, 3]
      ],
      now
    )
  );
  agg.ingest(envelopeWithCounters([['by.user', { userId: 'a' }, 4]], now));
  const windows = agg.snapshot();
  assert.equal(windows.length, 1);
  const users = windows[0].counters.filter((row) => row.name === 'by.user');
  assert.equal(users.length, 2);
  const a = users.find((row) => row.dims.userId === 'a');
  const b = users.find((row) => row.dims.userId === 'b');
  assert.equal(a.value, 5);
  assert.equal(b.value, 1);
  assert.equal(users.some((row) => row.dims.userId === 'c'), false);
  assert.equal(windows[0].cardinalityDropped, 1);
  const http = windows[0].counters.find((row) => row.name === 'http.ok');
  assert.equal(http.value, 3);
});

test('FrameAggregator caps gauges and histograms independently of counters', () => {
  const agg = aggregator(1);
  const now = Date.now();
  agg.ingest(
    sampleEnvelope({
      frames: [
        {
          seq: 1,
          from: now,
          to: now + 1,
          metrics: {
            counters: [['n', { k: '1' }, 1], ['n', { k: '2' }, 1]],
            gauges: [
              ['g', { k: '1' }, 10, now],
              ['g', { k: '2' }, 20, now]
            ],
            histograms: [
              [
                'h',
                { k: '1' },
                { count: 1, sum: 2, min: 2, max: 2, buckets: [[10, 1]] }
              ],
              [
                'h',
                { k: '2' },
                { count: 1, sum: 3, min: 3, max: 3, buckets: [[10, 1]] }
              ]
            ]
          },
          events: [],
          logs: []
        }
      ]
    })
  );
  const window = agg.snapshot()[0];
  assert.equal(window.counters.length, 1);
  assert.equal(window.gauges.length, 1);
  assert.equal(window.histograms.length, 1);
  assert.equal(window.cardinalityDropped, 3);
});

function envelopeWithHistograms(rows, now = Date.now()) {
  return sampleEnvelope({
    frames: [
      {
        seq: 1,
        from: now,
        to: now + 1,
        metrics: { counters: [], gauges: [], histograms: rows },
        events: [],
        logs: []
      }
    ]
  });
}

test('FrameAggregator keeps the histogram exemplar of the higher max', () => {
  const agg = aggregator(2);
  const now = Date.now();
  agg.ingest(
    envelopeWithHistograms(
      [
        [
          'coins.award_size',
          { source: 'match' },
          {
            count: 2,
            sum: 30,
            min: 10,
            max: 20,
            buckets: [[50, 2]],
            exemplar: { value: 20, attrs: { grantId: 'g-20' } }
          }
        ]
      ],
      now
    )
  );
  agg.ingest(
    envelopeWithHistograms(
      [
        [
          'coins.award_size',
          { source: 'match' },
          {
            count: 1,
            sum: 80,
            min: 80,
            max: 80,
            buckets: [[50, 0]],
            exemplar: { value: 80, attrs: { grantId: 'g-80' } }
          }
        ]
      ],
      now
    )
  );
  const body = agg.snapshot()[0].histograms[0].body;
  assert.equal(body.count, 3);
  assert.equal(body.max, 80);
  assert.deepEqual(body.exemplar, { value: 80, attrs: { grantId: 'g-80' } });
});

test('FrameAggregator drops a stale exemplar when a higher max has none', () => {
  const agg = aggregator(2);
  const now = Date.now();
  agg.ingest(
    envelopeWithHistograms(
      [
        [
          'h',
          null,
          {
            count: 1,
            sum: 10,
            min: 10,
            max: 10,
            buckets: [[10, 1]],
            exemplar: { value: 10, attrs: { grantId: 'old' } }
          }
        ]
      ],
      now
    )
  );
  agg.ingest(
    envelopeWithHistograms(
      [['h', null, { count: 1, sum: 50, min: 50, max: 50, buckets: [[10, 0]] }]],
      now
    )
  );
  const body = agg.snapshot()[0].histograms[0].body;
  assert.equal(body.max, 50);
  assert.equal(body.exemplar, undefined);
});

test('topHistograms ranks by max and keeps the exemplar of that max', () => {
  const agg = aggregator(4);
  const now = Date.now();
  agg.ingest(
    envelopeWithHistograms(
      [
        [
          'coins.award_size',
          { source: 'match' },
          {
            count: 2,
            sum: 30,
            min: 10,
            max: 20,
            buckets: [[50, 2]],
            exemplar: { value: 20, attrs: { grantId: 'g-20' } }
          }
        ],
        [
          'coins.award_size',
          { source: 'daily' },
          {
            count: 4,
            sum: 40,
            min: 10,
            max: 10,
            buckets: [[50, 4]]
          }
        ]
      ],
      now
    )
  );
  agg.ingest(
    envelopeWithHistograms(
      [
        [
          'coins.award_size',
          { source: 'match' },
          {
            count: 1,
            sum: 80,
            min: 80,
            max: 80,
            buckets: [[50, 0]],
            exemplar: { value: 80, attrs: { grantId: 'g-80', reason: 'bonus' } }
          }
        ]
      ],
      now + 60000
    )
  );
  const peaks = agg.topHistograms();
  assert.equal(peaks.length, 2);
  assert.equal(peaks[0].name, 'coins.award_size');
  assert.deepEqual(peaks[0].dims, { source: 'match' });
  assert.equal(peaks[0].count, 3);
  assert.equal(peaks[0].sum, 110);
  assert.equal(peaks[0].min, 10);
  assert.equal(peaks[0].max, 80);
  assert.deepEqual(peaks[0].exemplar, { value: 80, attrs: { grantId: 'g-80', reason: 'bonus' } });
  assert.equal(peaks[1].max, 10);
  assert.equal(peaks[1].exemplar, undefined);
  assert.equal(agg.topHistograms(1).length, 1);
  assert.equal(agg.topHistograms(1)[0].max, 80);
});

test('experiment.goal value rolls up to goalSum and goalMean per variant', () => {
  const agg = aggregator();
  const now = Date.now();
  agg.ingest(
    sampleEnvelope({
      frames: [
        {
          seq: 1,
          from: now,
          to: now + 1,
          metrics: { counters: [['session.time_ms', null, 180000]], gauges: [], histograms: [] },
          events: [
            [
              now,
              'experiment.goal',
              {
                metric: 'session.duration',
                subject: 'abcd1234',
                experiments: [{ experiment: 'difficulty-v1', variant: 'easy' }],
                value: 120000
              }
            ],
            [
              now + 1,
              'experiment.goal',
              {
                metric: 'session.duration',
                subject: 'efgh5678',
                experiments: [{ experiment: 'difficulty-v1', variant: 'easy' }],
                value: 60000
              }
            ]
          ],
          logs: []
        }
      ]
    })
  );
  const easy = agg.experimentStats('difficulty-v1').find((row) => row.key === 'easy');
  assert.equal(easy.goals, 2);
  assert.equal(easy.goalSum, 180000);
  assert.equal(easy.goalSumSq, 120000 * 120000 + 60000 * 60000);
  assert.equal(easy.goalMean, 90000);
  assert.equal(easy.rate, 0);
  const window = agg.snapshot()[0].experiments.find((row) => row.id === 'difficulty-v1');
  assert.equal(window.variants[0].goalMean, 90000);
});

test('experiment.goal ignores ambiguous assignment lists', () => {
  const agg = aggregator();
  const now = Date.now();
  agg.ingest(
    sampleEnvelope({
      frames: [
        {
          seq: 1,
          from: now,
          to: now + 1,
          metrics: { counters: [], gauges: [], histograms: [] },
          events: [
            [
              now,
              'experiment.goal',
              {
                metric: 'purchase.completed',
                subject: 'subject-hash',
                experiments: [
                  { experiment: 'checkout-v1', variant: 'short' },
                  { experiment: 'pricing-v1', variant: 'low' }
                ]
              }
            ]
          ],
          logs: []
        }
      ]
    })
  );
  assert.deepEqual(agg.experimentStats('checkout-v1'), []);
  assert.deepEqual(agg.experimentStats('pricing-v1'), []);
});

test('experiment lifetime stats survive window prune', () => {
  const agg = new FrameAggregator({
    aggregateRetentionMinutes: 1,
    aggregateMaxSeriesPerMetric: 10,
    aggregateInstanceTtlMs: 120000
  });
  const now = Date.now() - 120000;
  agg.ingest(
    sampleEnvelope({
      frames: [
        {
          seq: 1,
          from: now,
          to: now + 1,
          metrics: { counters: [], gauges: [], histograms: [] },
          events: [
            [now, 'experiment.exposure', { experiment: 'delay', variant: 'fast', subject: 'subject-hash' }],
            [
              now,
              'experiment.goal',
              {
                metric: 'message.sent',
                subject: 'subject-hash',
                experiments: [{ experiment: 'delay', variant: 'fast' }],
                value: 1
              }
            ]
          ],
          logs: []
        }
      ]
    })
  );
  assert.equal(agg.snapshot().length, 0);
  const fast = agg.experimentStats('delay').find((row) => row.key === 'fast');
  assert.equal(fast.exposures, 1);
  assert.equal(fast.goals, 1);
  assert.equal(fast.goalSum, 1);
});

test('FrameAggregator rolls up allowlisted logs and ignores other messages', () => {
  const agg = aggregator();
  const now = Date.now();
  const changed = agg.ingest(
    sampleEnvelope({
      client: { instanceId: 'inst-1' },
      frames: [
        {
          seq: 1,
          from: now,
          to: now + 1,
          metrics: { counters: [], gauges: [], histograms: [] },
          events: [],
          logs: [
            [now - 20, 'error', 'payment_failed', { code: 'timeout' }],
            [now - 10, 'error', 'payment_failed', { code: 'card' }],
            [now, 'info', 'match_started', { mode: 'ranked' }]
          ]
        }
      ]
    }),
    ['payment_failed']
  );
  assert.equal(changed.persistLogs, true);
  assert.equal(changed.experiments, false);
  assert.equal(changed.windows, true);
  const window = agg.snapshot()[0];
  assert.equal(window.logs, 3);
  assert.equal(window.logNames.length, 1);
  const row = window.logNames[0];
  assert.equal(row.name, 'payment_failed');
  assert.equal(row.level, 'error');
  assert.equal(row.role, 'client');
  assert.equal(row.count, 2);
  assert.equal(row.persist, true);
  assert.equal(row.exemplar.ts, now - 10);
  assert.equal(row.exemplar.attrs.code, 'card');
  assert.equal(row.exemplar.instanceId, 'inst-1');
  assert.equal(agg.topPersistLogs()[0].count, 2);
});

test('FrameAggregator without persistLogs leaves logNames empty', () => {
  const agg = aggregator();
  agg.ingest(sampleEnvelope());
  const window = agg.snapshot()[0];
  assert.equal(window.logs, 1);
  assert.deepEqual(window.logNames, []);
  assert.deepEqual(agg.topPersistLogs(), []);
});

test('FrameAggregator window snapshot round-trips through replaceWindows', () => {
  const agg = aggregator();
  const now = Date.now();
  agg.ingest(
    sampleEnvelope({
      frames: [
        {
          seq: 1,
          from: now,
          to: now + 1,
          metrics: {
            counters: [['match.completed', { mode: 'ranked' }, 4]],
            gauges: [['players.online', null, 9, now]],
            histograms: [
              [
                'coins.award_size',
                { source: 'match' },
                {
                  count: 1,
                  sum: 80,
                  min: 80,
                  max: 80,
                  buckets: [[50, 1]],
                  exemplar: { value: 80, attrs: { grantId: 'g-80' } }
                }
              ]
            ]
          },
          events: [[now, 'purchase', { product: 'premium' }]],
          logs: [[now, 'error', 'payment_failed', { code: 'timeout' }]]
        }
      ]
    }),
    ['payment_failed']
  );
  const restored = aggregator();
  restored.replaceWindows(agg.windowsSnapshot());
  restored.replacePersistLogs(agg.persistLogSnapshot());
  const withoutCompleteness = (windows) => windows.map(({ complete: _, roles, ...window }) => ({
    ...window,
    roles: Object.fromEntries(Object.entries(roles).map(([name, { complete: __, ...row }]) => [name, row]))
  }));
  assert.deepEqual(withoutCompleteness(restored.snapshot()), withoutCompleteness(agg.snapshot()));
  assert.equal(restored.topHistograms()[0].max, 80);
  assert.equal(restored.topPersistLogs()[0].count, 1);
});
