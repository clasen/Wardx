import Foundation

struct SyncFlags: Sendable {
    var bootstrap = false
    var flush = false
}

/// The Wardx SDK instance. Measure calls only change local memory; syncs run in the background.
/// All methods are safe to call from any thread.
public final class WardxClient: @unchecked Sendable {
    private let settings: Settings
    let core: WardxCore?
    private let transport: (any SyncTransport)?
    private let readRssBytes: @Sendable () -> Double
    private let sdk: SdkIdentity
    private let instanceId = Ids.ulid()
    private let sessionId = Ids.ulid()

    /// Guards the core, attributes, and config context.
    private let gate: InstrumentationGate
    /// Guards stop state, the shutdown task, and the scheduler. Taken before `queueGate`.
    private let lifecycleGate = NSLock()
    /// Guards the coalescing sync and snapshot queues.
    private let queueGate = NSLock()

    private var attributes: [String: JSONValue] = [:]
    private var configContext: String?
    private var stopped = false
    private var shutdownTask: Task<Bool, Never>?
    private var stopScheduler: (() -> Void)?
    private var lifecycle: LifecycleObserver?
    private var syncTail: Task<Bool, Never>?
    private var queuedSync: PendingSync?
    private var snapshotTail: Task<Void, Never>?
    private var queuedSnapshot: PendingSnapshot?

    private init(settings: Settings, transport: (any SyncTransport)?, readRssBytes: @escaping @Sendable () -> Double, sdk: SdkIdentity) throws {
        self.settings = settings
        gate = InstrumentationGate(settings.tracer)
        self.transport = transport
        self.readRssBytes = readRssBytes
        self.sdk = sdk
        guard settings.enabled else {
            core = nil
            return
        }
        attributes = try Self.validateAttributes(settings.attributes ?? [:])
        var coreSettings = settings
        if settings.tracer != nil { coreSettings.tracer = gate }
        core = WardxCore(settings: coreSettings)
        restoreConfig()
    }

    deinit {
        stopScheduler?()
        lifecycle?.remove()
    }

    /// Creates a client that bootstraps immediately, then syncs every `syncIntervalMs` with jitter.
    /// On macOS, sleep cuts the frame window and flushes, and wake resumes it; on iOS, entering
    /// the background does the same. Termination stops without a final flush.
    public static func create(_ options: WardxOptions) throws -> WardxClient {
        var settings = try Settings.resolve(options)
        guard settings.enabled else { return try WardxClient(settings: settings, transport: nil, readRssBytes: { 0 }, sdk: .current) }
        if settings.retainedPath == nil {
            settings.retainedPath = Platform.defaultRetainedPath(project: settings.project, role: settings.role)
        }
        if settings.configPath == nil {
            settings.configPath = Platform.defaultConfigPath(project: settings.project, role: settings.role)
        }
        let transport = try URLSessionTransport(
            endpoint: settings.endpoint,
            projectKey: settings.projectKey,
            httpTimeoutMs: settings.httpTimeoutMs
        )
        let client = try WardxClient(settings: settings, transport: transport, readRssBytes: Platform.residentBytes, sdk: .current)
        client.stopScheduler = Scheduler.start(client, settings: settings)
        client.lifecycle = LifecycleObserver(client: client)
        client.enqueueSync(SyncFlags(bootstrap: true))
        return client
    }

    /// Creates a client over a custom transport, without a scheduler: the caller drives
    /// `flush()` and `shutdown()`.
    public static func create(_ options: WardxOptions, transport: any SyncTransport) throws -> WardxClient {
        try WardxClient(settings: Settings.resolve(options), transport: transport, readRssBytes: { 0 }, sdk: .current)
    }

    static func create(_ options: WardxOptions, transport: any SyncTransport, sdk: SdkIdentity) throws -> WardxClient {
        try WardxClient(settings: Settings.resolve(options), transport: transport, readRssBytes: { 0 }, sdk: sdk)
    }

    public var log: WardxLog { WardxLog(client: self) }
    public var config: WardxConfig { WardxConfig(client: self) }
    public var experiment: WardxExperiment { WardxExperiment(client: self) }

    public func counter(_ name: String, _ dims: Dims? = nil) -> any Counter {
        withCore(NoopCounter() as any Counter) { LockedCounter(gate, try $0.counter(name, dims)) }
    }

    public func gauge(_ name: String, _ dims: Dims? = nil) -> any Gauge {
        withCore(NoopGauge() as any Gauge) { LockedGauge(gate, try $0.gauge(name, dims)) }
    }

    public func histogram(_ name: String, _ dims: Dims? = nil, buckets: [Double]? = nil) -> any Histogram {
        withCore(NoopHistogram() as any Histogram) { LockedHistogram(gate, try $0.histogram(name, dims, buckets)) }
    }

    public func distinct(_ name: String, _ dims: Dims? = nil) -> any Distinct {
        withCore(NoopDistinct() as any Distinct) { LockedDistinct(gate, try $0.distinct(name, dims)) }
    }

    /// A counter persisted to `retainedPath` until a sync delivers it, reported in that sync's window.
    public func retainedCounter(_ name: String, _ dims: Dims? = nil) -> any Counter {
        withCore(NoopCounter() as any Counter) { LockedCounter(gate, try $0.retainedCounter(name, dims)) }
    }

    /// A distinct persisted to `retainedPath` until a sync delivers it, reported in that sync's window.
    public func retainedDistinct(_ name: String, _ dims: Dims? = nil) -> any Distinct {
        withCore(NoopDistinct() as any Distinct) { LockedDistinct(gate, try $0.retainedDistinct(name, dims)) }
    }

    public func timer(_ name: String, _ dims: Dims? = nil) -> TimerToken {
        guard core != nil else { return TimerToken { _ in } }
        let start = Clock.monotonicMs()
        return TimerToken { [self] endDims in
            let duration = Clock.monotonicMs() - start
            withCore(()) { try $0.histogram(name, Dimensions.merge(dims, endDims), nil).observe(duration) }
        }
    }

    public func event(_ name: String, _ attrs: Dims? = nil) {
        withCore(()) { try $0.event(name, attrs) }
    }

    /// Records activity for an explicit, stable user identity with an optional first-touch channel.
    public func retentionActivity(_ userId: String, channel: String? = nil) {
        withCore(()) { try $0.retentionActivity(userId: userId, channel: channel) }
    }

    /// Records that the user reached a goal such as `purchase`, for cohort conversion.
    public func conversion(_ userId: String, goal: String) {
        withCore(()) { try $0.conversion(userId: userId, goal: goal) }
    }

    /// Sets the default experiment subject; `nil` clears it.
    public func identify(_ subjectId: String?) {
        withCore(()) { try $0.identify(subjectId) }
    }

    /// Replaces the instance attributes sent with every sync for conditional Remote Config.
    public func setAttributes(_ attributes: Dims) {
        guard core != nil else { return }
        do {
            let copy = try Self.validateAttributes(attributes)
            gate.withLock { self.attributes = copy }
        } catch {
            reportMisuse("\(error)")
        }
    }

    /// Returns false if the sync fails or local telemetry was lost since the previous flush.
    @discardableResult
    public func flush() async -> Bool {
        let task = enqueueSync(SyncFlags(flush: true))
        let delivered = await task.value
        guard lifecycleGate.withLock({ task == shutdownTask }) else { return delivered }
        return gate.withLock { delivered && core?.hasUnsentData != true }
    }

    /// Stops scheduling, sends pending frames, and closes the transport.
    public func shutdown() async {
        guard core != nil else { return }
        let task: Task<Bool, Never> = lifecycleGate.withLock {
            if let shutdownTask { return shutdownTask }
            stopped = true
            stopScheduler?()
            let task = Task.detached { [self] in await shutdownCore() }
            shutdownTask = task
            return task
        }
        _ = await task.value
    }

    /// Stops without a final flush; retained values are saved.
    public func stop() {
        guard let core else { return }
        gate.withLock { core.closeRetained() }
        let first: Bool = lifecycleGate.withLock {
            if stopped { return false }
            stopped = true
            stopScheduler?()
            return true
        }
        if first { transport!.close() }
        lifecycle?.remove()
    }

    private func shutdownCore() async -> Bool {
        let current = queueGate.withLock { syncTail }
        _ = await current?.value
        let deadline = Clock.monotonicMs() + Double(settings.httpTimeoutMs)
        let flags = SyncFlags(flush: true)
        var delivered = await runBoundedSync(flags, deadline: deadline)
        // Bound late writes to one extra drain within the original shutdown deadline.
        if gate.withLock({ core!.hasUnsentData }) {
            let drained = await runBoundedSync(flags, deadline: deadline)
            delivered = delivered && drained
        }
        gate.withLock { core!.closeRetained() }
        transport!.close()
        lifecycle?.remove()
        return gate.withLock { delivered && !core!.hasUnsentData }
    }

    func aggregateTick() {
        guard core != nil else { return }
        lifecycleGate.withLock {
            if stopped { return }
            enqueueSnapshot()
        }
    }

    /// Cuts the frame window, saves retained values, and flushes; returns the flush.
    @discardableResult
    func suspend() -> Task<Bool, Never> {
        guard let core else { return Task { true } }
        gate.withLock {
            core.suspend()
            core.saveRetained()
        }
        return enqueueSync(SyncFlags(flush: true))
    }

    func resume() {
        guard let core else { return }
        gate.withLock { core.resume() }
    }

    func configGet<T: ConfigValue>(_ key: String, _ fallback: T, subjectId: String?) -> T {
        let value: JSONValue? = withCore(nil) { try $0.configGet(key, subjectId: subjectId) }
        guard let value else { return fallback }
        return T(configValue: value) ?? fallback
    }

    func goal(_ name: String, subjectId: String?, value: Double?) {
        withCore(()) { try $0.experimentGoal(name, subjectId: subjectId, value: value) }
    }

    func writeLog(_ level: LogLevel, _ message: String, _ attrs: Dims?) {
        withCore(()) { try $0.log(level, message, attrs) }
    }

    /// Runs `body` under the lock; a misuse error is reported and yields `fallback`.
    private func withCore<T>(_ fallback: T, _ body: (WardxCore) throws -> T) -> T {
        guard let core else { return fallback }
        return gate.withLock {
            do {
                return try body(core)
            } catch {
                reportMisuse("\(error)")
                return fallback
            }
        }
    }

    // MARK: - Queues

    @discardableResult
    func enqueueSnapshot() -> Task<Void, Never> {
        guard core != nil else { return Task {} }
        return queueGate.withLock {
            if let queued = queuedSnapshot { return queued.task! }
            let pending = PendingSnapshot()
            let previous = snapshotTail
            let task = Task.detached { [self] in
                await previous?.value
                queueGate.withLock { if queuedSnapshot === pending { queuedSnapshot = nil } }
                buildSnapshot()
            }
            pending.task = task
            queuedSnapshot = pending
            snapshotTail = task
            return task
        }
    }

    private func buildSnapshot() {
        let core = core!
        let rss = readRssBytes()
        let frame: Frame? = gate.withLock {
            core.saveRetained()
            core.recordProcessRss(rss)
            return core.captureFrameIfDirty()
        }
        guard let frame else { return }
        do {
            let available = settings.maxEnvelopeBytes - JSON.byteCount(.object(buildEnvelope()))
            let batch = try FrameBuilder.split(frame, maxFrameBytes: settings.maxFrameBytes, maxFrameRows: settings.maxEnvelopeItems,
                                               availableBytes: available)
            try gate.withLock { try core.commitSnapshot(batch) }
            core.traceSnapshot(batch)
        } catch {
            gate.withLock {
                core.abandonSnapshot()
                core.recordSyncError()
            }
        }
    }

    @discardableResult
    func enqueueSync(_ flags: SyncFlags) -> Task<Bool, Never> {
        guard core != nil else { return Task { true } }
        return lifecycleGate.withLock {
            if stopped { return shutdownTask ?? Task { false } }
            return queueGate.withLock {
                if let queued = queuedSync {
                    queued.flags.flush = queued.flags.flush || flags.flush
                    queued.flags.bootstrap = queued.flags.bootstrap || flags.bootstrap
                    return queued.task!
                }
                let pending = PendingSync(flags: flags)
                let previous = syncTail
                let task = Task.detached { [self] in
                    _ = await previous?.value
                    let flags = queueGate.withLock {
                        if queuedSync === pending { queuedSync = nil }
                        return pending.flags
                    }
                    return await runBoundedSync(flags)
                }
                pending.task = task
                queuedSync = pending
                syncTail = task
                return task
            }
        }
    }

    // MARK: - Sync

    private func runBoundedSync(_ flags: SyncFlags, deadline: Double? = nil) async -> Bool {
        let deadline = deadline ?? (Clock.monotonicMs() + Double(settings.httpTimeoutMs))
        if lifecycleGate.withLock({ stopped }) && !flags.flush { return false }
        let delivered: Bool
        do {
            delivered = try await syncOnce(flags, deadline: deadline)
        } catch {
            gate.withLock { core!.recordSyncError() }
            delivered = false
        }
        guard flags.flush else { return delivered }
        let earlierLoss = queueGate.withLock { queuedSync?.lossBeforeSharedBatch }
        let lost = gate.withLock { core!.takeDeliveryLoss(preserve: earlierLoss != nil) }
        return delivered && earlierLoss != true && !lost
    }

    // Only losses from the first shared batch onward belong to both flushes.
    private func markSharedBatch() {
        queueGate.withLock {
            if let queuedSync, queuedSync.flags.flush, queuedSync.lossBeforeSharedBatch == nil {
                queuedSync.lossBeforeSharedBatch = core!.takeDeliveryLoss()
            }
        }
    }

    private func syncOnce(_ flags: SyncFlags, deadline: Double) async throws -> Bool {
        let core = core!
        let aligned = gate.withLock { core.clockAligned }
        let forced = flags.flush || flags.bootstrap
        guard try await sendPending(flags, sendEmpty: !aligned || forced, deadline: deadline) else { return false }
        if aligned || !forced { return true }
        guard gate.withLock({ core.clockAligned }) else { return false }
        return try await sendPending(flags, sendEmpty: false, deadline: deadline)
    }

    private func sendPending(_ flags: SyncFlags, sendEmpty: Bool, deadline: Double) async throws -> Bool {
        if flags.flush || flags.bootstrap {
            await enqueueSnapshot().value
        } else {
            await queueGate.withLock { snapshotTail }?.value
        }
        let frames = gate.withLock {
            if flags.flush { markSharedBatch() }
            return core!.takePendingFrames()
        }
        let phase = flags.bootstrap ? "bootstrap" : flags.flush ? "flush" : "tick"
        if sendEmpty || !frames.isEmpty {
            let sent = await postFrames(phase, frames, deadline: deadline)
            if !sent.ok { return false }
        }
        return try await sendRetained(phase, flush: flags.flush, deadline: deadline)
    }

    /// Retained frames travel in their own envelopes after the regular ones, so they can never
    /// take regular frames down with them. Only a permanently rejected envelope is discarded.
    private func sendRetained(_ phase: String, flush: Bool, deadline: Double) async throws -> Bool {
        let core = core!
        guard settings.retainedPath != nil else { return true }
        let envelopeBytes = JSON.byteCount(.object(buildEnvelope()))
        let (batch, deferred) = try gate.withLock {
            if flush && core.hasPendingRetained { markSharedBatch() }
            let frames = try core.captureRetainedFrames(envelopeBytes: envelopeBytes)
            return (frames, frames == nil && core.hasPendingRetained)
        }
        guard let retained = batch else { return !deferred }
        core.traceSnapshot(retained)
        var start = 0
        let frames = retained.frames
        while start < frames.count {
            let sent = await postEnvelope(phase, frames, start: start, deadline: deadline)
            gate.withLock {
                if sent.ok || [400, 413, 415].contains(sent.status) {
                    start = sent.end
                    if start == frames.count { core.commitRetained() }
                    else { core.saveRemainingRetained(frames[start...]) }
                }
                if !sent.ok && start < frames.count { core.abortRetained() }
            }
            if !sent.ok { return false }
        }
        return true
    }

    private func postFrames(_ phase: String, _ frames: [Frame], deadline: Double) async -> (ok: Bool, status: Int?) {
        var start = 0
        repeat {
            let sent = await postEnvelope(phase, frames, start: start, deadline: deadline)
            if sent.oversized {
                gate.withLock { core!.loseFrames(frames[start...start]) }
                start += 1
                continue
            }
            if !sent.ok {
                gate.withLock { core!.loseFrames(frames[start...]) }
                return (false, sent.status)
            }
            start = sent.end
        } while start < frames.count
        return (true, nil)
    }

    private func postEnvelope(_ phase: String, _ frames: [Frame], start: Int, deadline: Double) async -> (ok: Bool, end: Int, status: Int?, oversized: Bool) {
        let core = core!
        let transport = transport!
        let unsent = frames.count - start
        var count = unsent
        var bytesUncompressed = 0
        var bytesCompressed = 0
        var started = Clock.monotonicMs()
        do {
            try Self.checkDeadline(deadline)
            var envelope = buildEnvelope()
            let end = core.envelopeEnd(frames, start: start, baseBytes: JSON.byteCount(.object(envelope)))
            if end == start && unsent > 0 {
                gate.withLock { core.recordSyncResult(ok: false, frames: 1, ms: 0) }
                return (false, start, nil, true)
            }
            // Each response can invalidate evidence in the remaining envelopes.
            envelope["frames"] = .array(frames[start..<end].map { frame in
                var current = frame
                if current.experimentFingerprints != nil {
                    gate.withLock { core.filterSealedEvents(&current) }
                }
                return current.wire()
            })
            let json = Data(JSON.stringify(.object(envelope)).utf8)
            guard json.count <= settings.maxEnvelopeBytes else { throw WardxError("envelope exceeds maxEnvelopeBytes") }
            let body = try Gzip.compress(json)
            count = end - start
            bytesUncompressed = json.count
            bytesCompressed = body.count
            gate.withLock { core.recordSyncBytes(uncompressed: bytesUncompressed, compressed: bytesCompressed) }
            try Self.checkDeadline(deadline)
            started = Clock.monotonicMs()
            let sentAt = Clock.unixMs()
            let result = try await Self.withDeadline(deadline) { try await transport.post(body) }
            let receivedAt = Clock.unixMs()
            let ms = Clock.monotonicMs() - started
            guard result.ok else {
                gate.withLock { core.recordSyncResult(ok: false, frames: unsent, ms: ms) }
                traceSync(phase, count, bytesUncompressed, bytesCompressed, ms, ok: false, status: result.status, applied: false)
                return (false, end, result.status, false)
            }
            let (applied, version) = try gate.withLock {
                let applied = try applyResponse(result.text, sentAt: sentAt, receivedAt: receivedAt)
                core.recordSyncResult(ok: true, frames: count, ms: ms)
                return (applied, core.configStore.version)
            }
            traceSync(phase, count, bytesUncompressed, bytesCompressed, ms, ok: true, status: result.status, applied: applied, version: version)
            return (true, end, result.status, false)
        } catch {
            let ms = Clock.monotonicMs() - started
            gate.withLock { core.recordSyncResult(ok: false, frames: unsent, ms: ms) }
            traceSync(phase, count, bytesUncompressed, bytesCompressed, ms, ok: false, status: nil, applied: false)
            return (false, start, nil, false)
        }
    }

    private func buildEnvelope() -> [String: JSONValue] {
        let (configVersion, configContext, attributes) = gate.withLock {
            (core!.configStore.version, self.configContext, self.attributes)
        }
        var envelope: [String: JSONValue] = [
            "protocol": .number(Double(WireProtocol.version)),
            "project": .string(settings.project),
            "sdk": .object(["name": .string(sdk.name), "version": .string(sdk.version)]),
            "client": .object([
                "instanceId": .string(instanceId),
                "sessionId": .string(sessionId),
                "role": .string(settings.role),
                "appVersion": .string(settings.appVersion),
                "environment": .string(settings.environment),
                "platform": .string(sdk.platform),
                "os": .string(sdk.os),
                "attributes": .object(attributes)
            ]),
            "configVersion": .number(Double(configVersion)),
            "frames": .array([])
        ]
        if let configContext { envelope["configContext"] = .string(configContext) }
        return envelope
    }

    /// Applies a successful response under the lock; returns whether it carried a config snapshot.
    private func applyResponse(_ text: String?, sentAt: Int64, receivedAt: Int64) throws -> Bool {
        let core = core!
        guard let text, let json = try? JSON.parse(text), json["ok"] == .bool(true) else {
            throw WardxError("sync was not acknowledged")
        }
        guard let time = json["serverTime"]?.numberValue, let serverTime = Int64(exactly: time) else {
            throw WardxError("sync response is missing serverTime")
        }
        let applied = try applyConfig(json)
        core.alignClock(serverTime: serverTime, sentAt: sentAt, receivedAt: receivedAt)
        if let version = json["configVersion"]?.numberValue { core.recordConfigVersion(version) }
        guard applied else { return false }
        if let path = settings.configPath { ConfigCache.save(text, to: path) }
        return true
    }

    /// Applies the config snapshot of a sync response; returns whether it carried one.
    private func applyConfig(_ json: JSONValue) throws -> Bool {
        guard let config = json["config"] else { return false }
        guard let number = json["configVersion"]?.numberValue, let version = Int(exactly: number), version >= 0,
              let context = json["configContext"]?.stringValue, context.utf8.count == 16,
              context.utf8.allSatisfy({ (48...57).contains($0) || (97...102).contains($0) }),
              let values = config["values"]?.objectValue, let definitions = config["experiments"]?.arrayValue else {
            throw WardxError("invalid config snapshot")
        }
        let experiments = try definitions.map { item in
            guard let wire = item.objectValue, wire["id"]?.stringValue?.isEmpty == false,
                  wire["variants"]?.arrayValue?.isEmpty == false else { throw WardxError("invalid experiment") }
            return ExperimentDefinition(wire: wire)
        }
        try core!.applyConfig(version: version, values: values, experiments: experiments)
        configContext = context
        return true
    }

    private func restoreConfig() {
        guard let path = settings.configPath, let cached = ConfigCache.load(from: path) else { return }
        // A cache the SDK cannot apply is ignored; the next sync replaces it.
        if let json = try? JSON.parse(cached), json["ok"] == .bool(true) { _ = try? applyConfig(json) }
    }

    private func traceSync(
        _ phase: String,
        _ frames: Int,
        _ bytesUncompressed: Int,
        _ bytesCompressed: Int,
        _ ms: Double,
        ok: Bool,
        status: Int?,
        applied: Bool,
        version: Int? = nil
    ) {
        settings.tracer?.sync(SyncRecord(
            phase: phase,
            frames: frames,
            bytesUncompressed: bytesUncompressed,
            bytesCompressed: bytesCompressed,
            ms: ms,
            ok: ok,
            status: status,
            configVersion: version,
            appliedConfig: applied
        ))
    }

    private static func checkDeadline(_ deadline: Double) throws {
        if Clock.monotonicMs() >= deadline { throw WardxError("sync timed out") }
    }

    /// Races `operation` against the deadline. On timeout the operation is cancelled and abandoned,
    /// so a transport that ignores cancellation cannot hold the sync queue.
    private static func withDeadline<T: Sendable>(_ deadline: Double, _ operation: @escaping @Sendable () async throws -> T) async throws -> T {
        let race = Race<T>()
        return try await withCheckedThrowingContinuation { continuation in
            race.start(continuation)
            let timeout = Task {
                let remaining = max(0, deadline - Clock.monotonicMs())
                try? await Task.sleep(nanoseconds: UInt64(remaining * 1_000_000))
                race.finish(.failure(WardxError("sync timed out")))
            }
            let work = Task {
                do { race.finish(.success(try await operation())) } catch { race.finish(.failure(error)) }
            }
            race.attach(work: work, timeout: timeout)
        }
    }

    private static func validateAttributes(_ attributes: Dims) throws -> [String: JSONValue] {
        for (key, value) in attributes {
            if key.isEmpty { throw WardxError("attributes keys must be non-empty strings") }
            if !value.isFinite { throw WardxError("attributes values must be finite numbers") }
        }
        return attributes.mapValues(\.json)
    }
}

private final class PendingSync: @unchecked Sendable {
    var flags: SyncFlags
    var lossBeforeSharedBatch: Bool?
    var task: Task<Bool, Never>?

    init(flags: SyncFlags) {
        self.flags = flags
    }
}

private final class PendingSnapshot: @unchecked Sendable {
    var task: Task<Void, Never>?
}

/// Resumes a continuation once with whichever of the work or the timeout finishes first,
/// then cancels the other.
private final class Race<T: Sendable>: @unchecked Sendable {
    private let lock = NSLock()
    private var continuation: CheckedContinuation<T, Error>?
    private var work: Task<Void, Never>?
    private var timeout: Task<Void, Never>?
    private var finished = false

    func start(_ continuation: CheckedContinuation<T, Error>) {
        lock.withLock { self.continuation = continuation }
    }

    func attach(work: Task<Void, Never>, timeout: Task<Void, Never>) {
        let done = lock.withLock {
            self.work = work
            self.timeout = timeout
            return finished
        }
        if done {
            work.cancel()
            timeout.cancel()
        }
    }

    func finish(_ result: Result<T, Error>) {
        let (continuation, work, timeout) = lock.withLock { () -> (CheckedContinuation<T, Error>?, Task<Void, Never>?, Task<Void, Never>?) in
            if finished { return (nil, nil, nil) }
            finished = true
            defer { self.continuation = nil }
            return (self.continuation, self.work, self.timeout)
        }
        guard let continuation else { return }
        work?.cancel()
        timeout?.cancel()
        continuation.resume(with: result)
    }
}

private enum Scheduler {
    private final class WeakClient: @unchecked Sendable {
        weak var client: WardxClient?

        init(_ client: WardxClient) {
            self.client = client
        }
    }

    static func start(_ client: WardxClient, settings: Settings) -> () -> Void {
        let reference = WeakClient(client)
        let aggregate = Task.detached {
            while !Task.isCancelled {
                try? await Task.sleep(nanoseconds: UInt64(settings.aggregateIntervalMs) * 1_000_000)
                guard !Task.isCancelled, let client = reference.client else { return }
                client.aggregateTick()
            }
        }
        let sync = Task.detached {
            while !Task.isCancelled {
                try? await Task.sleep(nanoseconds: UInt64(max(1, settings.nextSyncDelayMs())) * 1_000_000)
                guard !Task.isCancelled, let client = reference.client else { return }
                _ = await client.enqueueSync(SyncFlags()).value
            }
        }
        return {
            aggregate.cancel()
            sync.cancel()
        }
    }
}

/// Measurement callbacks run synchronously after releasing the core lock, so a
/// tracer can use the same client. Frame and sync callbacks already run unlocked.
final class InstrumentationGate: WardxTracer, @unchecked Sendable {
    private let lock = NSLock()
    private let tracer: (any WardxTracer)?
    private var callbacks: [(any WardxTracer) -> Void] = []

    init(_ tracer: (any WardxTracer)?) {
        self.tracer = tracer
    }

    func withLock<T>(_ body: () throws -> T) rethrows -> T {
        guard let tracer else { return try lock.withLock(body) }
        lock.lock()
        defer {
            let pending = callbacks
            callbacks = []
            lock.unlock()
            for callback in pending { callback(tracer) }
        }
        return try body()
    }

    func event(_ record: EventRecord) { callbacks.append { $0.event(record) } }
    func log(_ record: LogRecord) { callbacks.append { $0.log(record) } }
    func measure(_ record: MeasureRecord) { callbacks.append { $0.measure(record) } }
    func frame(_ record: FrameRecord) { tracer?.frame(record) }
}

final class LockedCounter: Counter, @unchecked Sendable {
    private let gate: InstrumentationGate
    private let inner: any Counter

    init(_ gate: InstrumentationGate, _ inner: any Counter) {
        self.gate = gate
        self.inner = inner
    }

    func inc() {
        gate.withLock { inner.inc() }
    }

    func add(_ n: Double) {
        gate.withLock { inner.add(n) }
    }
}

final class LockedGauge: Gauge, @unchecked Sendable {
    private let gate: InstrumentationGate
    private let inner: any Gauge

    init(_ gate: InstrumentationGate, _ inner: any Gauge) {
        self.gate = gate
        self.inner = inner
    }

    func set(_ value: Double) {
        gate.withLock { inner.set(value) }
    }
}

final class LockedHistogram: Histogram, @unchecked Sendable {
    private let gate: InstrumentationGate
    private let inner: any Histogram

    init(_ gate: InstrumentationGate, _ inner: any Histogram) {
        self.gate = gate
        self.inner = inner
    }

    func observe(_ value: Double, attrs: Dims?) {
        gate.withLock { inner.observe(value, attrs: attrs) }
    }
}

final class LockedDistinct: Distinct, @unchecked Sendable {
    private let gate: InstrumentationGate
    private let inner: any Distinct

    init(_ gate: InstrumentationGate, _ inner: any Distinct) {
        self.gate = gate
        self.inner = inner
    }

    func add(_ identifier: String) {
        gate.withLock { inner.add(identifier) }
    }
}

public struct WardxLog: Sendable {
    let client: WardxClient

    public func debug(_ message: String, _ attrs: Dims? = nil) { client.writeLog(.debug, message, attrs) }
    public func info(_ message: String, _ attrs: Dims? = nil) { client.writeLog(.info, message, attrs) }
    public func warn(_ message: String, _ attrs: Dims? = nil) { client.writeLog(.warn, message, attrs) }
    public func error(_ message: String, _ attrs: Dims? = nil) { client.writeLog(.error, message, attrs) }
}

public struct WardxConfig: Sendable {
    let client: WardxClient

    /// Reads the local Remote Config snapshot, resolving an experiment variant for the subject
    /// (or the `identify` default). Returns `fallback` when the key is missing or has another type.
    public func get<T: ConfigValue>(_ key: String, _ fallback: T, subjectId: String? = nil) -> T {
        client.configGet(key, fallback, subjectId: subjectId)
    }
}

public struct WardxExperiment: Sendable {
    let client: WardxClient

    /// Records a conversion or quantitative outcome for a subject exposed to an experiment.
    public func goal(_ name: String, subjectId: String? = nil, value: Double? = nil) {
        client.goal(name, subjectId: subjectId, value: value)
    }
}
