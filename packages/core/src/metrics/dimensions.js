export function dimKey(dims) {
  if (dims == null) return '';
  const keys = Object.keys(dims);
  if (keys.length === 0) return '';
  return JSON.stringify(keys.sort().map((key) => [key, dims[key]]));
}

export function validateDimensions(dims, maxDimensionKeys, maxDimensionValueLength) {
  if (dims == null) return { ok: true, dims: null };
  if (typeof dims !== 'object' || Array.isArray(dims)) {
    throw new Error('dimensions must be a plain object');
  }
  const keys = Object.keys(dims);
  if (keys.length === 0) return { ok: true, dims: null };
  if (keys.length > maxDimensionKeys) {
    return { ok: false, reason: 'maxDimensionKeys' };
  }
  for (let i = 0; i < keys.length; i++) {
    const value = dims[keys[i]];
    const type = typeof value;
    if (type !== 'string' && !Number.isFinite(value) && type !== 'boolean') {
      throw new Error(`dimension ${keys[i]} must be string, finite number, or boolean`);
    }
    if (String(value).length > maxDimensionValueLength) {
      return { ok: false, reason: 'maxDimensionValueLength' };
    }
  }
  return { ok: true, dims };
}

export function assertMetricName(name) {
  if (typeof name !== 'string' || name.length === 0) {
    throw new Error('metric name must be a non-empty string');
  }
}
