import Foundation
import Testing
@testable import Wardx

private final class ReentrantTracer: WardxTracer, @unchecked Sendable {
    weak var client: WardxClient?

    func event(_ record: EventRecord) {
        client?.counter("from.tracer").inc()
    }

    func measure(_ record: MeasureRecord) {
        client?.log.info("measured")
    }

    func log(_ record: LogRecord) {
        _ = client?.config.get("flag", false)
    }
}

private struct ReentrantConfig: ConfigValue {
    let decoded: Bool

    init() { decoded = false }
    init?(configValue: JSONValue) {
        guard let client = Thread.current.threadDictionary["wardx.test.client"] as? WardxClient else { return nil }
        client.counter("config.read").inc()
        decoded = true
    }
}

struct SyncTests {
    @Test func customConfigCanUseTheSameClient() throws {
        let client = try aligned(testOptions(), MemoryTransport())
        try client.core!.applyConfig(version: 1, values: ["flag": .number(1)], experiments: [])
        let finished = DispatchSemaphore(value: 0)
        DispatchQueue.global().async {
            Thread.current.threadDictionary["wardx.test.client"] = client
            defer { Thread.current.threadDictionary.removeObject(forKey: "wardx.test.client") }
            if client.config.get("flag", ReentrantConfig()).decoded { finished.signal() }
        }
        try #require(finished.wait(timeout: .now() + 2) == .success)
        client.stop()
    }

    @Test(arguments: [false, true]) func lostExposure(evict: Bool) async throws {
        let transport = StallingTransport(failFirst: !evict)
        let client = try aligned(testOptions { if evict { $0.maxPendingFrames = 1 } }, transport)
        defer { client.stop() }
        try client.core!.applyConfig(version: 1, values: ["message.delayMs": .number(1000)], experiments: [messageDelay()])
        client.identify("one")
        _ = client.config.get("message.delayMs", 0)
        await client.enqueueSnapshot().value
        let first = evict ? nil : client.enqueueSync(SyncFlags(flush: true))
        if !evict { await transport.waitStarted() }
        client.experiment.goal("message.sent")
        client.conversion("one", goal: "purchase")
        if !evict { await client.enqueueSnapshot().value }
        transport.releasePost()
        if let first { #expect(await first.value == false) }
        #expect(await client.flush() == false)
        let sent = try #require(transport.jsons.last)
        #expect(!sent.contains("experiment.goal"))
        #expect(sent.contains("retention.conversion"))
        _ = client.config.get("message.delayMs", 0)
        client.experiment.goal("message.sent")
        #expect(await client.flush())
        let next = try #require(transport.jsons.last)
        #expect(next.contains("experiment.exposure"))
        #expect(next.contains("experiment.goal"))
    }

    @Test func repeatedCardinalityLoss() async throws {
        let client = try aligned(testOptions { $0.maxSeriesPerMetric = 1 }, MemoryTransport())
        defer { client.stop() }
        client.counter("purchases").inc()
        let rejected = client.counter("purchases", ["region": "b"])
        rejected.inc()
        #expect(await client.flush() == false)
        client.counter("purchases", ["region": "b"]).inc()
        #expect(await client.flush() == false)
        rejected.add(2)
        #expect(await client.flush() == false)
        #expect(await client.flush())
    }

    @Test func tracerCanUseTheSameClient() throws {
        let tracer = ReentrantTracer()
        let client = try aligned(testOptions { $0.tracer = tracer }, MemoryTransport())
        tracer.client = client
        let finished = DispatchSemaphore(value: 0)
        DispatchQueue.global().async {
            client.event("first")
            finished.signal()
        }
        try #require(finished.wait(timeout: .now() + 2) == .success)
        defer { client.stop() }
        let batch = try client.core!.snapshotFrame()
        #expect(batch.frames.flatMap(\.counters).contains { $0.name == "from.tracer" })
        #expect(batch.frames.flatMap(\.logs).contains { $0.message == "measured" })
    }

    @Test func experimentDelivery() async throws {
        let transport = MemoryTransport()
        let client = try aligned(testOptions { $0.maxBufferedEvents = 3 }, transport)
        defer { client.stop() }
        let values: [String: JSONValue] = ["message.delayMs": .number(1000)]
        try client.core!.applyConfig(version: 1, values: values, experiments: [messageDelay()])
        client.identify("one")
        for _ in 0..<3 { client.event("fill") }
        _ = client.config.get("message.delayMs", 0)
        #expect(await client.flush() == false)
        _ = client.config.get("message.delayMs", 0)
        client.experiment.goal("message.sent")
        client.conversion("one", goal: "purchase")
        #expect(await client.flush())
        let sent = try #require(transport.jsons.last)
        #expect(sent.contains("experiment.exposure"))
        #expect(sent.contains("experiment.goal"))
        #expect(sent.contains("retention.conversion"))

        client.identify("two")
        _ = client.config.get("message.delayMs", 0)
        client.experiment.goal("message.sent")
        client.conversion("two", goal: "purchase")
        await client.enqueueSnapshot().value
        try client.core!.applyConfig(version: 2, values: values, experiments: [])
        #expect(await client.flush() == false)
        let refreshed = try #require(transport.jsons.last)
        #expect(!refreshed.contains("experiment.exposure"))
        #expect(!refreshed.contains("experiment.goal"))
        #expect(refreshed.contains("retention.conversion"))
        #expect(await client.flush())
    }

    @Test func shutdownDrainsConcurrentWrites() async throws {
        let transport = StallingTransport(failFirst: false)
        let client = try aligned(testOptions(), transport)
        client.event("first")
        let closing = Task { await client.shutdown() }
        await transport.waitStarted()
        client.conversion("one", goal: "purchase")
        let late = client.enqueueSync(SyncFlags(flush: true))
        transport.releasePost()
        await closing.value
        #expect(await late.value)
        #expect(transport.jsons.filter { $0.contains("retention.conversion") }.count == 1)
        client.conversion("two", goal: "purchase")
        #expect(await client.flush() == false)
        #expect(transport.closeCount == 1)
    }

    @Test func retainedDuringSnapshot() async throws {
        let path = temporaryPath("retained.json")
        let transport = StallingTransport(failFirst: false)
        let client = try aligned(testOptions { $0.retainedPath = path }, transport)
        defer {
            client.stop()
            try? FileManager.default.removeItem(atPath: path)
        }
        client.retainedCounter("offline.stored").inc()
        client.event("first")
        let flush = Task { await client.flush() }
        await transport.waitStarted()
        client.event("second")
        let frame = try #require(client.core!.captureFrameIfDirty())
        transport.releasePost()
        #expect(await flush.value == false)
        try client.core!.commitSnapshot(FrameBuilder.split(frame, maxFrameBytes: 65000, maxFrameRows: 100))
        #expect(await client.flush())
        #expect(transport.jsons.filter { $0.contains("offline.stored") }.count == 1)
    }

    @Test(arguments: [false, true]) func queuedFlushSeesSharedRejection(retained: Bool) async throws {
        let path = temporaryPath("retained.json")
        let options = testOptions { if retained { $0.retainedPath = path } }
        let target = retained ? "offline.late" : "retention.conversion"
        let transport = StallingTransport(failFirst: false, rejectContaining: target)
        let client = try retained ? aligned(options, transport) : WardxClient.create(options, transport: transport)
        defer {
            client.stop()
            try? FileManager.default.removeItem(atPath: path)
        }
        if retained { client.event("before") }
        let first = client.enqueueSync(SyncFlags(flush: true))
        await transport.waitStarted()
        if retained { client.retainedCounter(target).inc() }
        else { client.conversion("buyer", goal: "purchase") }
        let next = client.enqueueSync(SyncFlags(flush: true))
        transport.releasePost()
        #expect(await first.value == false)
        #expect(await next.value == false)
        #expect(await client.flush())
        #expect(transport.jsons.filter { $0.contains(target) }.count == 1)
    }

    @Test func sharedRetainedDeliveryDoesNotInheritEarlierLoss() async throws {
        let path = temporaryPath("retained.json")
        let transport = StallingTransport(failFirst: false)
        let client = try aligned(testOptions {
            $0.retainedPath = path
            $0.maxBufferedEvents = 1
        }, transport)
        defer {
            client.stop()
            try? FileManager.default.removeItem(atPath: path)
        }
        client.event("first")
        client.event("overflow")
        let first = client.enqueueSync(SyncFlags(flush: true))
        await transport.waitStarted()
        client.retainedCounter("offline.late").inc()
        let next = client.enqueueSync(SyncFlags(flush: true))
        transport.releasePost()
        #expect(await first.value == false)
        #expect(await next.value)
        #expect(transport.jsons.filter { $0.contains("offline.late") }.count == 1)
    }

    @Test(arguments: [1, 2]) func stoppedClientCannotOverwriteRetainedFile(stallAt: Int) async throws {
        let path = temporaryPath("retained.json")
        let options = testOptions { $0.retainedPath = path }
        let transport = StallingTransport(failFirst: false, stallAt: stallAt)
        let old = try aligned(options, transport)
        defer { try? FileManager.default.removeItem(atPath: path) }
        old.retainedCounter("offline.old").inc()
        let sending = old.enqueueSync(SyncFlags(flush: true))
        await transport.waitStarted()
        #expect(transport.jsons[stallAt - 1].contains("offline.old") == (stallAt == 2))
        old.stop()
        let next = try aligned(options, MemoryTransport())
        next.retainedCounter("offline.new").inc()
        next.stop()
        transport.releasePost()
        _ = await sending.value
        let recorded = MemoryTransport()
        let restored = try aligned(options, recorded)
        defer { restored.stop() }
        #expect(await restored.flush())
        #expect(recorded.jsons.filter { $0.contains("offline.new") }.count == 1)
    }

    @Test func growingAttributesPreserveLaterFrames() async throws {
        let transport = MemoryTransport()
        let client = try aligned(testOptions {
            $0.maxFrameBytes = 1024
            $0.maxEnvelopeBytes = 1100
        }, transport)
        defer { client.stop() }
        client.event("large", ["text": WardxValue(String(repeating: "x", count: 500))])
        await client.enqueueSnapshot().value
        client.setAttributes(["text": WardxValue(String(repeating: "x", count: 300))])
        client.conversion("buyer", goal: "purchase")
        #expect(await client.flush() == false)
        #expect(transport.jsons.allSatisfy { $0.utf8.count <= 1100 && !$0.contains("large") })
        #expect(transport.jsons.filter { $0.contains("retention.conversion") }.count == 1)
        #expect(await client.flush())
    }

    @Test func queuedFlushOwnsLaterLosses() async throws {
        let transport = StallingTransport()
        let client = try aligned(testOptions { $0.maxBufferedEvents = 1 }, transport)
        defer { client.stop() }
        client.event("first")
        let first = client.enqueueSync(SyncFlags(flush: true))
        await transport.waitStarted()
        client.event("next")
        client.event("overflow")
        await client.enqueueSnapshot().value
        let next = client.enqueueSync(SyncFlags(flush: true))
        transport.releasePost()
        _ = await first.value
        #expect(await next.value == false)
        #expect(await client.flush())
    }

    @Test func invalidAcknowledgementsFailTheSync() async throws {
        for text in ["", "{}", "{\"ok\":false}", "not JSON", MemoryTransport.ok(
            "\"configVersion\":1,\"configContext\":\"bad\",\"config\":{\"values\":{},\"experiments\":[]}"
        ).text!] {
            let client = try aligned(testOptions(), MemoryTransport { _, _ in SyncResult(ok: true, status: 200, text: text) })
            client.event("purchase")
            #expect(await client.flush() == false)
            #expect(client.core!.internalMetrics.framesFailed == 1)
            #expect(client.core!.internalMetrics.framesSent == 0)
            client.stop()
        }
    }

    @Test func flushReportsLossesAndRecovers() async throws {
        let transport = MemoryTransport()
        let client = try aligned(testOptions {
            $0.maxBufferedLogs = 1
            $0.maxBufferedEvents = 1
            $0.maxFrameBytes = 1024
        }, transport)
        defer { client.stop() }
        client.log.info("first")
        client.log.error("replacement")
        #expect(await client.flush() == false)
        #expect(await client.flush())
        client.event("first")
        client.event("overflow")
        #expect(await client.flush() == false)
        client.event("large", ["text": WardxValue(String(repeating: "x", count: 2000))])
        #expect(await client.flush() == false)
        transport.respond = { _, _ in SyncResult(ok: false, status: 503, text: nil) }
        client.event("lost")
        await client.enqueueSnapshot().value
        _ = await client.enqueueSync(SyncFlags()).value
        transport.respond = { _, _ in MemoryTransport.ok() }
        #expect(await client.flush() == false)
        #expect(await client.flush())
    }

    @Test func tightEnvelopeBudgetsIncludeMetadataAndReportLosses() async throws {
        let transport = MemoryTransport()
        let client = try aligned(testOptions {
            $0.maxFrameBytes = 1024
            $0.maxEnvelopeBytes = 1100
            $0.maxBufferedLogs = 1
        }, transport)
        defer { client.stop() }
        client.log.info("first")
        client.log.error("replacement")
        client.event("oversized", ["text": WardxValue(String(repeating: "x", count: 800))])
        client.event("purchase")
        await client.flush()
        let sent = transport.jsons.joined()
        #expect(sent.contains("purchase") && !sent.contains("oversized"))
        #expect(sent.contains("wardx.internal.frame_rows_dropped") && sent.contains("wardx.internal.logs_dropped"))
        #expect(transport.jsons.allSatisfy { $0.utf8.count <= 1100 })
        let count = transport.jsons.count
        client.setAttributes(["text": WardxValue(String(repeating: "x", count: 1000))])
        await client.flush()
        #expect(transport.jsons.count == count)
    }

    @Test func envelopeCarriesTheSwiftIdentity() async throws {
        let transport = MemoryTransport()
        let client = try aligned(testOptions { $0.attributes = ["tier": 2] }, transport)
        client.counter("requests", ["route": "/a"]).inc()
        client.event("app.opened", ["source": "dock"])
        client.log.error("failed", ["code": "E1"])
        await client.flush()
        let envelope = try parse(transport.jsons[0])
        #expect(envelope["protocol"] == .number(1))
        #expect(envelope["sdk"]?["name"] == .string("wardx-swift"))
        #expect(envelope["client"]?["platform"] == .string("swift"))
        #expect(envelope["client"]?["os"] == .string("macos"))
        #expect(envelope["client"]?["role"] == .string("swift"))
        #expect(envelope["client"]?["attributes"] == .object(["tier": .number(2)]))
        let frame = try #require(envelope["frames"]?.arrayValue?.first)
        #expect(frame["metrics"]?["counters"]?.arrayValue?.contains(.array([.string("requests"), .object(["route": .string("/a")]), .number(1)])) == true)
        #expect(frame["events"]?.arrayValue?.first?.arrayValue?[1] == .string("app.opened"))
        #expect(frame["logs"]?.arrayValue?.first?.arrayValue?[1] == .string("error"))
        await client.shutdown()
        #expect(transport.closeCount == 1)
    }

    @Test func framesWaitForTheServerClock() async throws {
        let deviceAheadMs: Int64 = 600_000
        let transport = MemoryTransport { _, _ in MemoryTransport.ok(serverTime: Clock.unixMs() - deviceAheadMs) }
        let client = try WardxClient.create(testOptions(), transport: transport)
        client.counter("before.alignment").inc()
        await client.enqueueSnapshot().value
        #expect(client.core!.takePendingFrames().isEmpty)

        let before = Clock.unixMs()
        await client.flush()
        let after = Clock.unixMs()
        #expect(transport.jsons.count == 2)
        #expect(try frames(transport.jsons[0]).isEmpty)
        let frame = try #require(try frames(transport.jsons[1]).first)
        let to = Int64(frame["to"]!.numberValue!)
        #expect(to >= before - deviceAheadMs - 1 && to <= after - deviceAheadMs + (after - before + 1))
        #expect(transport.jsons[1].contains("before.alignment"))
        await client.shutdown()
    }

    @Test func remoteConfigAppliesAndSendsTheContext() async throws {
        let transport = MemoryTransport { _, _ in
            MemoryTransport.ok("\"configVersion\":13,\"configContext\":\"eb73e4a74e3c94df\",\"config\":{\"values\":{\"message.delayMs\":1000,\"title\":\"hi\",\"layout\":{\"columns\":2}},\"experiments\":[]}")
        }
        let client = try WardxClient.create(testOptions(), transport: transport)
        #expect(client.config.get("message.delayMs", 7) == 7)
        await client.flush()
        #expect(client.config.get("message.delayMs", 7) == 1000)
        #expect(client.config.get("message.delayMs", 7.5) == 1000.0)
        #expect(client.config.get("title", "fallback") == "hi")
        #expect(client.config.get("title", 3) == 3)
        #expect(client.config.get("layout", JSONValue.null) == .object(["columns": .number(2)]))
        await client.flush()
        let last = try parse(transport.jsons.last!)
        #expect(last["configVersion"] == .number(13))
        #expect(last["configContext"] == .string("eb73e4a74e3c94df"))
        await client.shutdown()
    }

    @Test func failedSyncDropsTheBatchAndCountsIt() async throws {
        let transport = MemoryTransport { index, _ in
            index == 1 ? SyncResult(ok: false, status: 503, text: nil) : MemoryTransport.ok()
        }
        let client = try aligned(testOptions(), transport)
        client.counter("lost").inc()
        await client.flush()
        client.counter("kept").inc()
        await client.flush()
        let recovery = transport.jsons[1]
        #expect(!recovery.contains("\"lost\""))
        #expect(recovery.contains("\"kept\""))
        #expect(recovery.contains("[\"wardx.internal.frames_failed\",null,1]"))
        await client.shutdown()
    }

    @Test func missingServerTimeFailsTheSync() async throws {
        let transport = MemoryTransport { _, _ in SyncResult(ok: true, status: 200, text: "{\"ok\":true,\"configVersion\":0}") }
        let client = try WardxClient.create(testOptions(), transport: transport)
        client.counter("never.aligned").inc()
        await client.flush()
        #expect(transport.jsons.count == 1)
        #expect(client.core!.clockAligned == false)
        #expect(client.core!.internalMetrics.framesFailed >= 1)
        await client.shutdown()
    }

    @Test func envelopesRespectServerLimits() async throws {
        let transport = MemoryTransport { index, _ in
            index == 2 ? SyncResult(ok: false, status: 503, text: nil) : MemoryTransport.ok()
        }
        let client = try aligned(testOptions {
            $0.maxFrameBytes = 2048
            $0.maxEnvelopeBytes = 8192
            $0.maxEnvelopeItems = 25
        }, transport)
        let text = WardxValue(String(repeating: "x", count: 100))
        for index in 0..<200 { client.event("sized", ["i": WardxValue(index), "text": text]) }
        await client.flush()
        #expect(transport.jsons.count == 2)
        transport.respond = { _, _ in MemoryTransport.ok() }
        let delivered = try frames(transport.jsons[0])
        await client.flush()
        let recovery = try #require(try frames(transport.jsons[2]).first)
        let failed = recovery["metrics"]?["counters"]?.arrayValue?
            .first { $0.arrayValue?[0] == .string(WireProtocol.Internal.framesFailed) }?.arrayValue?[2].numberValue
        let unsent = recovery["seq"]!.numberValue! - delivered[0]["seq"]!.numberValue! - Double(delivered.count)
        #expect(unsent > 1)
        #expect(failed == unsent)

        transport.clear()
        for index in 0..<200 { client.event("sized", ["i": WardxValue(index), "text": text]) }
        await client.flush()
        #expect(transport.jsons.count > 1)
        var seqs: [Double] = []
        var order: [Double] = []
        for json in transport.jsons {
            #expect(json.utf8.count <= 8192)
            var items = 0
            for frame in try frames(json) {
                seqs.append(frame["seq"]!.numberValue!)
                for key in ["counters", "gauges", "histograms", "distincts"] { items += frame["metrics"]?[key]?.arrayValue?.count ?? 0 }
                items += frame["logs"]?.arrayValue?.count ?? 0
                for row in frame["events"]?.arrayValue ?? [] {
                    items += 1
                    order.append(row.arrayValue![2]["i"]!.numberValue!)
                }
            }
            #expect(items <= 25)
        }
        #expect(seqs == (0..<seqs.count).map { seqs[0] + Double($0) })
        #expect(order == (0..<200).map(Double.init))
        await client.shutdown()
    }

    @Test func flushStormCoalescesBehindAStalledSend() async throws {
        let transport = StallingTransport()
        let client = try aligned(testOptions(), transport)
        client.counter("lost-on-failure").inc()
        let first = client.enqueueSync(SyncFlags(flush: true))
        await transport.waitStarted()
        let counter = client.counter("operations")
        let pending = client.enqueueSync(SyncFlags())
        await withTaskGroup(of: Void.self) { group in
            for _ in 0..<1000 { group.addTask { counter.inc() } }
        }
        for _ in 0..<50 { _ = client.enqueueSync(SyncFlags(flush: true)) }
        client.event("pending-at-shutdown")
        #expect(transport.jsons.count == 1)
        let shutdown = Task { await client.shutdown() }
        transport.releasePost()
        #expect(await first.value == false)
        #expect(await pending.value)
        await shutdown.value
        let envelopes = transport.jsons
        #expect(envelopes.count == 3)
        #expect(transport.maxActive == 1)
        #expect(transport.closeCount == 1)
        #expect(envelopes[1].contains("[\"operations\",null,1000]"))
        #expect(envelopes[1].contains("pending-at-shutdown"))
        #expect(!envelopes[1].contains("lost-on-failure"))
        await client.flush()
        #expect(transport.jsons.count == 3)
    }

    @Test func suspensionFlushesTheCutWindow() async throws {
        let transport = MemoryTransport()
        let client = try aligned(testOptions(), transport)
        client.counter("before.pause").inc()
        let flush = client.suspend()
        let paused = Clock.unixMs()
        #expect(await flush.value)
        #expect(transport.jsons.count == 1)
        let cut = try #require(try frames(transport.jsons[0]).first)
        #expect(cut["to"]!.numberValue! <= Double(paused))
        try await Task.sleep(nanoseconds: 30_000_000)
        let resuming = Clock.unixMs()
        client.resume()
        client.counter("after.resume").inc()
        await client.flush()
        let resumed = try #require(try frames(transport.jsons[1]).first)
        #expect(resumed["from"]!.numberValue! >= Double(resuming))
        await client.shutdown()
    }

    @Test func hangingTransportTimesOut() async throws {
        struct Hanging: SyncTransport {
            func post(_ gzippedBody: Data) async throws -> SyncResult {
                try await Task.sleep(nanoseconds: 60_000_000_000)
                return MemoryTransport.ok()
            }
            func close() {}
        }
        let client = try WardxClient.create(testOptions { $0.httpTimeoutMs = 100 }, transport: Hanging())
        let started = Clock.monotonicMs()
        await client.flush()
        #expect(Clock.monotonicMs() - started < 2000)
        #expect(client.core!.internalMetrics.framesFailed >= 1)
        client.stop()
    }

    @Test func timerRecordsElapsedMilliseconds() async throws {
        let transport = MemoryTransport()
        let client = try aligned(testOptions(), transport)
        let timer = client.timer("work", ["kind": "a"])
        try await Task.sleep(nanoseconds: 20_000_000)
        timer.stop(["result": "ok"])
        timer.stop()
        await client.flush()
        let histogram = try #require(try frames(transport.jsons[0]).first?["metrics"]?["histograms"]?.arrayValue?.first?.arrayValue)
        #expect(histogram[1] == .object(["kind": .string("a"), "result": .string("ok")]))
        #expect(histogram[2]["count"] == .number(1))
        #expect(histogram[2]["max"]!.numberValue! >= 20)
        await client.shutdown()
    }

    @Test func disabledClientDoesNothing() async throws {
        let transport = MemoryTransport()
        let client = try WardxClient.create(WardxOptions(enabled: false), transport: transport)
        client.counter("c").inc()
        client.event("e")
        client.log.info("m")
        client.timer("t").stop()
        client.retainedCounter("r").inc()
        client.identify("user")
        #expect(client.config.get("key", "fallback") == "fallback")
        client.experiment.goal("g")
        #expect(await client.flush())
        await client.shutdown()
        client.stop()
        #expect(transport.jsons.isEmpty)
        #expect(transport.closeCount == 0)
    }

    @Test func misuseIsReportedAndDropped() async throws {
        let reported = MisuseLog()
        let previous = Misuse.replaceHandler { reported.append($0) }
        defer { Misuse.replaceHandler(previous) }
        let transport = MemoryTransport()
        let client = try aligned(testOptions(), transport)
        client.counter("").inc()
        client.retentionActivity("user", channel: "Bad Channel")
        client.counter("ok").add(.nan)
        await client.flush()
        #expect(reported.messages.contains("metric name must be a non-empty string"))
        #expect(reported.messages.contains("retentionActivity channel must match ^[a-z0-9][a-z0-9._-]{0,63}$"))
        #expect(reported.messages.contains("counter.add requires a finite number"))
        #expect(!transport.jsons[0].contains("retention.activity"))
        await client.shutdown()
    }
}

final class MisuseLog: @unchecked Sendable {
    private let lock = NSLock()
    private var entries: [String] = []

    var messages: [String] { lock.withLock { entries } }

    func append(_ message: String) {
        lock.withLock { entries.append(message) }
    }
}

struct ConfigCacheTests {
    @Test func invalidCacheAllowsRecovery() async throws {
        let path = temporaryPath("config.json")
        defer { try? FileManager.default.removeItem(atPath: path) }
        let snapshot = MemoryTransport.ok(Self.snapshot).text!
        for invalid in [
            snapshot.replacingOccurrences(of: "eb73e4a74e3c94df", with: "bad"),
            snapshot.replacingOccurrences(of: "\"configVersion\":13", with: "\"configVersion\":-1"),
            snapshot.replacingOccurrences(of: "\"ok\":true", with: "\"ok\":false")
        ] {
            ConfigCache.save(invalid, to: path)
            let client = try WardxClient.create(testOptions { $0.configPath = path }, transport: MemoryTransport { _, _ in
                MemoryTransport.ok(Self.snapshot)
            })
            #expect(client.config.get("feature.enabled", false) == false)
            await client.flush()
            #expect(client.config.get("feature.enabled", false))
            client.stop()
        }
    }

    static let snapshot = "\"configVersion\":13,\"configContext\":\"eb73e4a74e3c94df\",\"config\":{\"values\":{\"feature.enabled\":true,\"ratio\":1.5},\"experiments\":[]}"

    @Test func snapshotSurvivesOfflineRestart() async throws {
        let path = temporaryPath("config.json")
        let first = try WardxClient.create(testOptions { $0.configPath = path }, transport: MemoryTransport { _, _ in
            MemoryTransport.ok(Self.snapshot)
        })
        #expect(first.config.get("feature.enabled", false) == false)
        await first.flush()
        await first.shutdown()

        let offline = MemoryTransport { _, _ in SyncResult(ok: false, status: 503, text: nil) }
        let second = try WardxClient.create(testOptions { $0.configPath = path }, transport: offline)
        #expect(second.config.get("feature.enabled", false) == true)
        #expect(second.config.get("ratio", 0.0) == 1.5)
        await second.flush()
        #expect(second.config.get("feature.enabled", false) == true)
        let envelope = try parse(offline.jsons[0])
        #expect(envelope["configVersion"] == .number(13))
        #expect(envelope["configContext"] == .string("eb73e4a74e3c94df"))
        second.stop()
    }

    @Test func unreadableCacheUsesFallback() async throws {
        let path = temporaryPath("config.json")
        try FileManager.default.createDirectory(atPath: (path as NSString).deletingLastPathComponent, withIntermediateDirectories: true)
        try Data("{\"configVersion\":13,\"config\":".utf8).write(to: URL(fileURLWithPath: path))
        let client = try WardxClient.create(testOptions { $0.configPath = path }, transport: MemoryTransport())
        #expect(client.config.get("feature.enabled", false) == false)
        client.stop()
    }
}

struct RetainedTests {
    @Test(arguments: [413, 503]) func partialDeliverySurvivesRestart(status: Int) async throws {
        let path = temporaryPath("retained.json")
        defer { try? FileManager.default.removeItem(atPath: path) }
        let options = testOptions {
            $0.retainedPath = path
            $0.maxEnvelopeItems = 1
        }
        let transport = MemoryTransport { _, body in
            body.contains("offline.b") ? SyncResult(ok: false, status: status, text: nil) : MemoryTransport.ok()
        }
        let client = try aligned(options, transport)
        client.retainedCounter("offline.a").inc()
        client.retainedCounter("offline.b").inc()
        client.retainedDistinct("offline.c").add("one")
        #expect(await client.flush() == false)
        client.stop()
        let next = MemoryTransport()
        let restored = try aligned(options, next)
        defer { restored.stop() }
        #expect(await restored.flush())
        let sent = next.jsons.joined()
        #expect(!sent.contains("offline.a"))
        #expect(sent.contains("offline.b") == (status == 503))
        #expect(sent.contains("offline.c"))
        next.clear()
        #expect(await restored.flush())
        #expect(!next.jsons.joined().contains("offline."))
    }

    @Test func retainedFramesRespectEnvelopeBudget() async throws {
        let path = temporaryPath("retained.json")
        let transport = MemoryTransport()
        let client = try aligned(testOptions {
            $0.retainedPath = path
            $0.maxFrameBytes = 1024
            $0.maxEnvelopeBytes = 1100
        }, transport)
        defer {
            client.stop()
            try? FileManager.default.removeItem(atPath: path)
        }
        for index in 0..<20 { client.retainedCounter("offline.matches", ["mode": WardxValue(index)]).inc() }
        #expect(await client.flush())
        let rows = try transport.jsons.flatMap(frames).flatMap { $0["metrics"]?["counters"]?.arrayValue ?? [] }
        #expect(rows.filter { $0.arrayValue?.first == .string("offline.matches") }.count == 20)
        #expect(transport.jsons.allSatisfy { $0.utf8.count <= 1100 })
    }

    @Test func failedSyncKeepsValuesUntilDelivered() async throws {
        let path = temporaryPath("retained.json")
        let transport = MemoryTransport { index, _ in
            index == 1 ? SyncResult(ok: false, status: 503, text: nil) : MemoryTransport.ok()
        }
        let client = try aligned(testOptions { $0.retainedPath = path }, transport)
        client.retainedCounter("offline.matches", ["mode": "solo"]).add(2)
        await client.flush()
        client.retainedCounter("offline.matches", ["mode": "solo"]).inc()
        await client.flush()
        #expect(transport.jsons.count == 3)
        #expect(transport.jsons[2].contains("[\"offline.matches\",{\"mode\":\"solo\"},3]"))
        await client.flush()
        #expect(!transport.jsons.last!.contains("offline.matches"))
        await client.shutdown()
    }

    @Test func permanentRejectionDropsOnlyTheFlight() async throws {
        let path = temporaryPath("retained.json")
        let transport = MemoryTransport { _, json in
            json.contains("offline.matches") ? SyncResult(ok: false, status: 400, text: nil) : MemoryTransport.ok()
        }
        let client = try aligned(testOptions { $0.retainedPath = path }, transport)
        client.retainedCounter("offline.matches").inc()
        await client.flush()
        let count = transport.jsons.count
        await client.flush()
        #expect(transport.jsons.count == count + 1)
        #expect(!transport.jsons.last!.contains("offline.matches"))
        await client.shutdown()
    }

    @Test func valuesSurviveRestart() async throws {
        let path = temporaryPath("retained.json")
        let first = try aligned(testOptions { $0.retainedPath = path }, MemoryTransport())
        first.retainedCounter("offline.matches").add(4)
        first.retainedDistinct("offline.users").add("user-1")
        first.stop()

        let transport = MemoryTransport()
        let second = try aligned(testOptions { $0.retainedPath = path }, transport)
        await second.flush()
        let sent = transport.jsons.joined()
        #expect(sent.contains("[\"offline.matches\",null,4]"))
        #expect(sent.contains("\"offline.users\""))
        #expect(!sent.contains("user-1"))
        await second.shutdown()

        let third = try aligned(testOptions { $0.retainedPath = path }, MemoryTransport())
        #expect(third.core!.captureRetainedFramesIsEmpty())
        third.stop()
    }

    @Test func corruptFileStartsEmpty() async throws {
        let path = temporaryPath("retained.json")
        try FileManager.default.createDirectory(atPath: (path as NSString).deletingLastPathComponent, withIntermediateDirectories: true)
        try Data("{not json".utf8).write(to: URL(fileURLWithPath: path))
        let transport = MemoryTransport()
        let client = try aligned(testOptions { $0.retainedPath = path }, transport)
        client.retainedCounter("fresh").inc()
        await client.flush()
        #expect(transport.jsons.joined().contains("[\"fresh\",null,1]"))
        await client.shutdown()
    }

    @Test func seriesCapBoundsRetainedState() async throws {
        let transport = MemoryTransport()
        let client = try aligned(testOptions {
            $0.retainedPath = temporaryPath("retained.json")
            $0.maxRetainedSeries = 2
        }, transport)
        for index in 0..<3 { client.retainedCounter("r", ["i": WardxValue(index)]).inc() }
        await client.flush()
        let sent = transport.jsons.joined()
        #expect(sent.contains("[\"wardx.internal.cardinality_dropped\",null,1]"))
        #expect(!sent.contains("{\"i\":2}"))
        await client.shutdown()
    }
}

extension WardxCore {
    func captureRetainedFramesIsEmpty() -> Bool {
        (try? captureRetainedFrames()) == nil
    }
}
