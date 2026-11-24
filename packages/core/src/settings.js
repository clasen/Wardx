import { readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { REQUIRED_CREATE_KEYS, REQUIRED_SDK_DEFAULT_KEYS } from './protocol.js';

const DEFAULTS_PATH = join(dirname(fileURLToPath(import.meta.url)), '..', 'defaults.json');

export function requireKeys(object, keys, label) {
  const missing = [];
  for (const key of keys) {
    if (object[key] === undefined || object[key] === null) missing.push(key);
  }
  if (missing.length > 0) {
    throw new Error(`${label} missing required keys: ${missing.join(', ')}`);
  }
}

export function loadSdkDefaults() {
  let raw;
  try {
    raw = readFileSync(DEFAULTS_PATH, 'utf8');
  } catch {
    throw new Error(`Wardx SDK defaults file is missing at ${DEFAULTS_PATH}`);
  }
  const parsed = JSON.parse(raw);
  requireKeys(parsed, REQUIRED_SDK_DEFAULT_KEYS, 'SDK defaults');
  if (!Array.isArray(parsed.histogramBuckets) || parsed.histogramBuckets.length === 0) {
    throw new Error('SDK defaults histogramBuckets must be a non-empty array');
  }
  return parsed;
}

function assertPositiveNumber(settings, key) {
  const value = settings[key];
  if (typeof value !== 'number' || !Number.isFinite(value) || value <= 0) {
    throw new Error(`${key} must be a finite number > 0`);
  }
}

function assertNumberInRange(settings, key, min, max) {
  const value = settings[key];
  if (typeof value !== 'number' || !Number.isFinite(value) || value < min || value > max) {
    throw new Error(`${key} must be a finite number in [${min}, ${max}]`);
  }
}

export function resolveSettings(options) {
  if (options === null || typeof options !== 'object') {
    throw new Error('createWardx requires an options object');
  }
  requireKeys(options, REQUIRED_CREATE_KEYS, 'createWardx');
  const defaults = loadSdkDefaults();
  const settings = { ...defaults, ...options };
  if (typeof settings.role !== 'string' || settings.role.length === 0) {
    throw new Error('role must be a non-empty string');
  }
  if (settings.role === '*') {
    throw new Error('role cannot be *');
  }
  if (typeof settings.privacySalt !== 'string' || settings.privacySalt.length === 0) {
    throw new Error('privacySalt must be a non-empty string');
  }
  if (settings.configPath !== undefined && (typeof settings.configPath !== 'string' || settings.configPath.length === 0)) {
    throw new Error('configPath must be a non-empty string');
  }
  assertPositiveNumber(settings, 'aggregateIntervalMs');
  assertPositiveNumber(settings, 'syncIntervalMs');
  assertPositiveNumber(settings, 'maxBufferedEvents');
  assertPositiveNumber(settings, 'maxBufferedLogs');
  assertPositiveNumber(settings, 'maxFrameBytes');
  assertPositiveNumber(settings, 'maxPendingFrames');
  if (!Number.isSafeInteger(settings.maxPendingFrames)) {
    throw new Error('maxPendingFrames must be a safe integer');
  }
  assertPositiveNumber(settings, 'maxSeriesPerMetric');
  assertPositiveNumber(settings, 'maxDimensionKeys');
  assertPositiveNumber(settings, 'maxDimensionValueLength');
  assertPositiveNumber(settings, 'experimentStateMaxSubjects');
  if (!Number.isInteger(settings.experimentStateMaxSubjects)) {
    throw new Error('experimentStateMaxSubjects must be an integer');
  }
  if (settings.maxFrameBytes < 1024) {
    throw new Error('maxFrameBytes must be at least 1024');
  }
  for (const key of ['maxEnvelopeItems', 'maxEnvelopeBytes']) {
    assertPositiveNumber(settings, key);
    if (!Number.isSafeInteger(settings[key])) throw new Error(`${key} must be a safe integer`);
  }
  if (settings.maxFrameBytes >= settings.maxEnvelopeBytes) {
    throw new Error('maxFrameBytes must be less than maxEnvelopeBytes');
  }
  assertPositiveNumber(settings, 'httpTimeoutMs');
  assertNumberInRange(settings, 'syncJitterMin', 0, 1);
  assertNumberInRange(settings, 'syncJitterMax', 1, 2);
  if (settings.syncJitterMin > settings.syncJitterMax) {
    throw new Error('syncJitterMin must be <= syncJitterMax');
  }
  if (settings.tracer != null && (typeof settings.tracer !== 'object' || Array.isArray(settings.tracer))) {
    throw new Error('tracer must be an object');
  }
  if (!Array.isArray(settings.histogramBuckets) || settings.histogramBuckets.length === 0) {
    throw new Error('histogramBuckets must be a non-empty array');
  }
  let prev = -Infinity;
  for (const bound of settings.histogramBuckets) {
    if (typeof bound !== 'number' || !Number.isFinite(bound) || bound <= prev) {
      throw new Error('histogramBuckets must be strictly increasing finite numbers');
    }
    prev = bound;
  }
  return settings;
}

export function nextSyncDelayMs(settings) {
  const span = settings.syncJitterMax - settings.syncJitterMin;
  const factor = settings.syncJitterMin + Math.random() * span;
  return settings.syncIntervalMs * factor;
}
