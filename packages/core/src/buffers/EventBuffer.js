export function copyAttrs(attrs) {
  if (attrs == null) return null;
  // Capture the wire representation while prototype serializers are still available.
  try {
    const json = JSON.stringify(attrs);
    return json === undefined ? null : JSON.parse(json);
  } catch {
    return undefined;
  }
}

export class EventBuffer {
  constructor(maxBufferedEvents) {
    if (!Number.isFinite(maxBufferedEvents) || maxBufferedEvents < 1) {
      throw new Error('maxBufferedEvents must be >= 1');
    }
    this.max = maxBufferedEvents;
    this.buf = [];
  }

  get length() {
    return this.buf.length;
  }

  push(name, attrs) {
    if (typeof name !== 'string' || name.length === 0) {
      throw new Error('event name must be a non-empty string');
    }
    if (this.buf.length >= this.max) return false;
    const copy = copyAttrs(attrs);
    if (copy === undefined) return false;
    this.buf.push([Date.now(), name, copy]);
    return true;
  }

  swap() {
    const sealed = this.buf;
    this.buf = [];
    return sealed;
  }
}
