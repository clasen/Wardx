import { mkdirSync, readFileSync, renameSync, writeFileSync } from 'node:fs';
import { dirname } from 'node:path';

// The last sync response that carried a Remote Config snapshot, kept on disk so
// a start without network resolves the same values and experiments as the
// previous run.

export function loadConfigCache(path) {
  try {
    return JSON.parse(readFileSync(path, 'utf8'));
  } catch {
    // A missing or unreadable cache is ignored; the next sync replaces it.
    return null;
  }
}

export function saveConfigCache(path, response) {
  const temp = `${path}.tmp`;
  try {
    mkdirSync(dirname(path), { recursive: true });
    writeFileSync(temp, JSON.stringify(response));
    renameSync(temp, path);
  } catch {
    // The snapshot stays applied in memory; the next one the server sends is saved again.
  }
}
