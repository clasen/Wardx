using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Wardx.Tests
{
    sealed class MemoryTransport : ISyncTransport
    {
        public string LastJson;
        public string Response = "{\"ok\":true,\"configVersion\":13,\"configContext\":\"eb73e4a74e3c94df\",\"config\":{\"values\":{\"message.delayMs\":1000},\"experiments\":[]}}";
        public int PostCount;
        public int CloseCount;

        public Task<SyncResult> PostAsync(byte[] gzippedBody, CancellationToken cancellationToken)
        {
            PostCount++;
            LastJson = Encoding.UTF8.GetString(Gunzip(gzippedBody));
            return Task.FromResult(new SyncResult(true, 200, ServerResponses.Stamp(Response)));
        }

        public void Close() { CloseCount++; }

        static byte[] Gunzip(byte[] gzipped)
        {
            using (var input = new MemoryStream(gzipped))
            using (var gzip = new GZipStream(input, CompressionMode.Decompress))
            using (var output = new MemoryStream())
            {
                gzip.CopyTo(output);
                return output.ToArray();
            }
        }
    }

    sealed class RecordingTransport : ISyncTransport
    {
        public readonly List<string> Jsons = new List<string>();
        public int FailAt;
        public int FailureStatus = 503;
        public string Response;

        public Task<SyncResult> PostAsync(byte[] gzippedBody, CancellationToken cancellationToken)
        {
            using (var input = new MemoryStream(gzippedBody))
            using (var gzip = new GZipStream(input, CompressionMode.Decompress))
            using (var output = new MemoryStream())
            {
                gzip.CopyTo(output);
                Jsons.Add(Encoding.UTF8.GetString(output.ToArray()));
            }
            if (Jsons.Count == FailAt) return Task.FromResult(new SyncResult(false, FailureStatus, null));
            if (Response != null) return Task.FromResult(new SyncResult(true, 200, Response));
            return Task.FromResult(new SyncResult(true, 200, ServerResponses.Stamp("{\"ok\":true,\"configVersion\":0}")));
        }

        public void Close() { }
    }

    sealed class CancellationThenSuccessTransport : ISyncTransport
    {
        public int PostCount;
        public int CloseCount;
        public string FinalJson;
        public readonly TaskCompletionSource<bool> Started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<SyncResult> PostAsync(byte[] gzippedBody, CancellationToken cancellationToken)
        {
            PostCount++;
            if (PostCount == 1)
            {
                Started.TrySetResult(true);
                var pending = new TaskCompletionSource<SyncResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                cancellationToken.Register(() => pending.TrySetCanceled(cancellationToken));
                return pending.Task;
            }
            using (var input = new MemoryStream(gzippedBody))
            using (var gzip = new GZipStream(input, CompressionMode.Decompress))
            using (var output = new MemoryStream())
            {
                gzip.CopyTo(output);
                FinalJson = Encoding.UTF8.GetString(output.ToArray());
            }
            return Task.FromResult(new SyncResult(true, 200, ServerResponses.Stamp("{\"ok\":true,\"configVersion\":0}")));
        }

        public void Close() { CloseCount++; }
    }

    sealed class TimeoutTransport : ISyncTransport
    {
        public int CloseCount;

        public Task<SyncResult> PostAsync(byte[] gzippedBody, CancellationToken cancellationToken)
        {
            var pending = new TaskCompletionSource<SyncResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            cancellationToken.Register(() => pending.TrySetCanceled(cancellationToken));
            return pending.Task;
        }

        public void Close() { CloseCount++; }
    }

    sealed class SlowTransport : ISyncTransport
    {
        public readonly TaskCompletionSource<bool> Started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<bool> Release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly List<string> Envelopes = new List<string>();
        public bool FailFirst = true;
        public int StallAt = 1;
        public string RejectContaining;
        public Action OnClose;
        public int MaxActive;
        public int CloseCount;
        int _active;

        public async Task<SyncResult> PostAsync(byte[] body, CancellationToken token)
        {
            var active = Interlocked.Increment(ref _active);
            int index;
            lock (Envelopes)
            {
                MaxActive = Math.Max(MaxActive, active);
                using (var input = new MemoryStream(body))
                using (var gzip = new GZipStream(input, CompressionMode.Decompress))
                using (var reader = new StreamReader(gzip)) Envelopes.Add(reader.ReadToEnd());
                index = Envelopes.Count;
            }
            try
            {
                if (index == StallAt)
                {
                    Started.TrySetResult(true);
                    using (token.Register(() => Release.TrySetCanceled())) await Release.Task.ConfigureAwait(false);
                }
                if (RejectContaining != null && Envelopes[index - 1].Contains(RejectContaining))
                    return new SyncResult(false, 413, null);
                var fail = index == 1 && FailFirst;
                return new SyncResult(!fail, fail ? 503 : 200, ServerResponses.Stamp("{\"ok\":true,\"configVersion\":0}"));
            }
            finally { Interlocked.Decrement(ref _active); }
        }

        public void Close()
        {
            CloseCount++;
            OnClose?.Invoke();
        }
    }

    sealed class SkewedServerTransport : ISyncTransport
    {
        public readonly List<string> Jsons = new List<string>();
        public long ServerAheadMs;
        public bool OmitServerTime;

        public Task<SyncResult> PostAsync(byte[] gzippedBody, CancellationToken cancellationToken)
        {
            using (var input = new MemoryStream(gzippedBody))
            using (var gzip = new GZipStream(input, CompressionMode.Decompress))
            using (var reader = new StreamReader(gzip)) Jsons.Add(reader.ReadToEnd());
            const string body = "{\"ok\":true,\"configVersion\":0}";
            return Task.FromResult(new SyncResult(true, 200, OmitServerTime ? body : ServerResponses.Stamp(body, ServerAheadMs)));
        }

        public void Close() { }
    }

    static class SyncTests
    {
        enum DisabledName { Value }

        static void ConditionalConfig()
        {
            var attributes = new Dictionary<string, object> { ["tier"] = 1, ["region"] = "eu", ["enabled"] = false };
            var settings = Fixtures.TestSettings(options => options.Attributes = attributes);
            var token = new string('a', 16);
            var transport = new MemoryTransport
            {
                Response = "{\"ok\":true,\"configVersion\":13,\"configContext\":\"" + token +
                    "\",\"config\":{\"values\":{\"knob\":200},\"experiments\":[]}}"
            };
            var client = new WardxClient(settings, transport, () => 1, new SdkIdentity { Name = "wardx-csharp", Version = "test", Platform = "csharp", Os = "linux" });
            try
            {
                attributes["tier"] = 9;
                client.FlushAsync().GetAwaiter().GetResult();
                var first = Json.Parse(transport.LastJson);
                AssertX.Equal(1.0, first["client"]["attributes"]["tier"].NumberValue, "initial attributes are copied");
                AssertX.Equal(200, client.Config.Get("knob", -1), "conditional snapshot");
                var replacement = new Dictionary<string, object> { ["tier"] = 3 };
                client.SetAttributes(replacement);
                replacement["tier"] = 1;
                transport.Response = "{\"ok\":true,\"configVersion\":13,\"configContext\":\"" + new string('b', 16) +
                    "\",\"config\":{\"values\":{\"knob\":1000},\"experiments\":[]}}";
                client.FlushAsync().GetAwaiter().GetResult();
                var next = Json.Parse(transport.LastJson);
                AssertX.Equal(token, next["configContext"].StringValue, "previous snapshot context returned to server");
                AssertX.Equal(3.0, next["client"]["attributes"]["tier"].NumberValue, "replacement attributes are copied");
                AssertX.True(next["client"]["attributes"]["region"] == null, "attributes replace instead of merge");
                AssertX.Equal(1000, client.Config.Get("knob", -1), "same-version context snapshot applied");
                AssertX.Throws(() => client.SetAttributes(null), "attributes");
                AssertX.Throws(() => client.SetAttributes(new Dictionary<string, object> { ["tier"] = double.NaN }), "finite");
                AssertX.Throws(() => client.SetAttributes(new Dictionary<string, object> { ["tier"] = new object() }), "attributes");
                client.SetAttributes(new Dictionary<string, object>());
                client.FlushAsync().GetAwaiter().GetResult();
                AssertX.Equal(0, Json.Parse(transport.LastJson)["client"]["attributes"].ObjectNative().Count, "clear attributes");
            }
            finally { client.ShutdownAsync().GetAwaiter().GetResult(); }
        }

        static void DisabledClient()
        {
            var options = new WardxOptions { Enabled = false };
            var transport = new MemoryTransport();
            var client = WardxClient.Create(options, transport);
            AssertX.True(client.Core == null, "disabled client has no telemetry engine");
            var counter = client.Counter("requests");
            var gauge = client.Gauge("load");
            var histogram = client.Histogram("latency");
            var distinct = client.Distinct("users");
            var timer = client.Timer("duration");
            options.Enabled = true;
            var fallback = new object();
            for (var i = 0; i < 2; i++)
            {
                counter.Inc();
                counter.Add(3);
                gauge.Set(5);
                histogram.Observe(12);
                distinct.Add(null);
                timer.Stop();
                client.Event("event");
                client.Identify(null);
                client.RetentionActivity(null);
                client.RetentionActivity(null, "Invalid Channel");
                client.Conversion(null, null);
                client.Log.Debug("debug");
                client.Log.Info("info");
                client.Log.Warn("warn");
                client.Log.Error("error");
                client.Experiment.Goal("goal");
                AssertX.True(ReferenceEquals(fallback, client.Config.Get("key", fallback)), "returns caller fallback");
                var name = (DisabledName)123;
                client.Counter(name).Inc();
                client.Gauge(name).Set(1);
                client.Histogram(name).Observe(1);
                client.Distinct(name).Add(null);
                client.Timer(name).Stop();
                client.Event(name);
                client.Log.Debug(name);
                client.Log.Info(name);
                client.Log.Warn(name);
                client.Log.Error(name);
                client.Experiment.Goal(name);
                AssertX.Equal(7, client.Config.Get(name, 7), "enum config fallback");
                client.AggregateTick();
                AssertX.True(client.FlushAsync().IsCompletedSuccessfully, "disabled flush completes immediately");
                AssertX.True(client.FlushAsync().GetAwaiter().GetResult(), "disabled flush succeeds");
                AssertX.True(client.ShutdownAsync().IsCompletedSuccessfully, "disabled shutdown completes immediately");
                client.Stop();
                client.Dispose();
            }
            AssertX.Equal(0, transport.PostCount, "disabled custom transport unused");
            AssertX.Equal(0, transport.CloseCount, "disabled custom transport not owned");
            using (var automatic = WardxClient.Create(new WardxOptions { Enabled = false }))
            {
                AssertX.True(automatic.Core == null, "disabled default factory skips bootstrap");
                AssertX.True(automatic.FlushAsync().IsCompletedSuccessfully, "default disabled flush");
            }
            AssertX.Throws(() => WardxClient.Create(new WardxOptions()), "missing required keys");
        }

        public static void Run()
        {
            DisabledClient();
            InvalidResponsesFail();
            TightEnvelopes();
            FlushReportsLosses();
            LostExposure(false);
            LostExposure(true);
            RepeatedCardinalityLoss();
            BufferedAttributes();
            TracerCanFlush();
            RetainedDelivery();
            ExperimentDelivery();
            ShutdownDrainsConcurrentWrites();
            RetainedDuringSnapshot();
            QueuedFlushOwnsLaterLosses();
            QueuedFlushSeesSharedRejection(false);
            QueuedFlushSeesSharedRejection(true);
            SharedRetainedDeliveryDoesNotInheritEarlierLoss();
            StoppedClientCannotOverwriteRetainedFile(1);
            StoppedClientCannotOverwriteRetainedFile(2);
            GrowingAttributesPreserveLaterFrames();
            ThrowingSyncTracerCannotReplayRetained();
            TraceCanWaitForFlush(true);
            TraceCanWaitForFlush(false);
            ConditionalConfig();
            SnapshotsReleaseTheMeasurementLock();
            SnapshotFailureRecovers();
            EncodingRunsOffCallerThread();
            EncodingFailureDropsEveryFrame();
            EnvelopesRespectServerLimits();
            CoalescedFlushes();
            SuspensionFlushesTheCutWindow();
            FramesFollowTheServerClock();
            FramesWaitForTheServerClock();
            MissingServerTimeFailsTheSync();
            var transport = new MemoryTransport();
            var client = WardxClient.Create(new WardxOptions
            {
                Endpoint = "http://127.0.0.1:9",
                ProjectKey = "test-key",
                Project = "demo",
                Role = "unity",
                AppVersion = "1.0.0",
                Environment = "test",
                PrivacySalt = "test-salt"
            }, transport);
            client.Counter("match.completed", Dims.Of("mode", "ranked")).Inc();
            client.FlushAsync().GetAwaiter().GetResult();
            AssertX.True(transport.LastJson != null, "sent json");
            var envelope = Json.Parse(transport.LastJson);
            AssertX.Equal(1.0, envelope["protocol"].NumberValue, "protocol");
            AssertX.Equal("demo", envelope["project"].StringValue, "project");
            AssertX.Equal("wardx-csharp", envelope["sdk"]["name"].StringValue, "sdk name");
            AssertX.Equal("unity", envelope["client"]["role"].StringValue, "role");
            AssertX.Equal("csharp", envelope["client"]["platform"].StringValue, "platform");
            var os = envelope["client"]["os"].StringValue;
            AssertX.True(os == "windows" || os == "macos" || os == "linux", "operating system family");
            AssertX.True(envelope["client"]["instanceId"].StringValue.Length == 26, "instance ulid");
            AssertX.True(envelope["frames"].ArrayValue.Count >= 1, "has frame");
            AssertX.Equal(1000, client.Config.Get("message.delayMs", 7), "applied config");
            client.Stop();

            var cancellationTransport = new CancellationThenSuccessTransport();
            var cancellationClient = Aligned(Options(40), cancellationTransport);
            cancellationClient.Counter("first").Inc();
            var inFlight = cancellationClient.FlushAsync();
            Wait(cancellationTransport.Started.Task);
            AssertX.Equal(1, cancellationTransport.PostCount, "first sync is in flight");
            cancellationClient.Event("pending-at-shutdown");
            var shutdownA = cancellationClient.ShutdownAsync();
            var shutdownB = cancellationClient.ShutdownAsync();
            AssertX.True(object.ReferenceEquals(shutdownA, shutdownB), "concurrent shutdown is idempotent");
            Task.WhenAll(inFlight, shutdownA, shutdownB).GetAwaiter().GetResult();
            AssertX.Equal(2, cancellationTransport.PostCount, "final flush uses an independent token");
            AssertX.Equal(1, cancellationTransport.CloseCount, "transport closes once after flush");
            AssertX.True(cancellationTransport.FinalJson.IndexOf("pending-at-shutdown", StringComparison.Ordinal) >= 0, "final flush sends pending frame");
            AssertX.True(
                cancellationTransport.FinalJson.IndexOf("wardx.internal.frames_failed", StringComparison.Ordinal) >= 0,
                "cancellation failure metric is observable on final flush"
            );
            AssertX.True(
                cancellationTransport.FinalJson.IndexOf("\"first\"", StringComparison.Ordinal) < 0,
                "failed frame is not re-enqueued"
            );

            var timeoutTransport = new TimeoutTransport();
            var timeoutClient = Aligned(Options(30), timeoutTransport);
            timeoutClient.Event("will-time-out");
            var started = System.Diagnostics.Stopwatch.StartNew();
            timeoutClient.ShutdownAsync().GetAwaiter().GetResult();
            started.Stop();
            AssertX.True(started.ElapsedMilliseconds < 1000, "shutdown timeout is bounded");
            AssertX.True(timeoutClient.Core.Internal.FramesFailed >= 1, "shutdown timeout increments failure metric");
            AssertX.Equal(1, timeoutTransport.CloseCount, "timed out transport closes once");

            RunRealHttpShutdown();
        }

        static void SnapshotsReleaseTheMeasurementLock()
        {
            var callerThread = Thread.CurrentThread.ManagedThreadId;
            var transport = new MemoryTransport();
            var client = Aligned(Options(5000), transport);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var release = new ManualResetEventSlim())
            {
                var attrs = new ObservedDimensions();
                var counter = client.Counter("snapshot.operations");
                counter.Inc();
                // Instrument the owned row so the probe runs during splitting, after input capture.
                client.Core.PushOwnedEvent("snapshot.probe", attrs);
                attrs.OnEnumerate = () =>
                {
                    AssertX.True(Thread.CurrentThread.ManagedThreadId != callerThread, "snapshot serialization runs off caller thread");
                    entered.TrySetResult(true);
                    AssertX.True(release.Wait(5000), "snapshot released by caller");
                };
                try
                {
                    var first = client.EnqueueSnapshot();
                    Wait(entered.Task);
                    AssertX.True(!first.IsCompleted, "snapshot is still serializing");
                    Wait(Task.Run(() =>
                    {
                        Parallel.For(0, 10000, _ => counter.Inc());
                        client.Event("during-snapshot");
                    }));
                    var pending = client.EnqueueSnapshot();
                    for (var i = 0; i < 10000; i++)
                        AssertX.True(ReferenceEquals(pending, client.EnqueueSnapshot()), "snapshot storm shares one pending task");
                    var shutdown = client.ShutdownAsync();
                    AssertX.Equal(0, transport.CloseCount, "shutdown waits for pending snapshots");
                    release.Set();
                    Wait(Task.WhenAll(first, pending, shutdown));
                    AssertX.Equal(1, transport.PostCount, "final sync drains all snapshots");
                    AssertX.Equal(1, transport.CloseCount, "transport closes after snapshot drain");
                    var envelope = Json.Parse(transport.LastJson);
                    double operations = 0;
                    var expectedSeq = 1;
                    foreach (var frame in envelope["frames"].ArrayValue)
                    {
                        AssertX.Equal((double)expectedSeq++, frame["seq"].NumberValue, "ordered snapshot commit");
                        foreach (var row in frame["metrics"]["counters"].ArrayValue)
                            if (row.ArrayValue[0].StringValue == "snapshot.operations") operations += row.ArrayValue[2].NumberValue;
                    }
                    AssertX.Equal(10001.0, operations, "measurements during snapshot stay exact");
                    AssertX.True(transport.LastJson.Contains("during-snapshot"), "late event is in the following snapshot");
                    AssertX.Equal(0, client.Core.TakePendingFrames().Count, "all completed frames drained");
                }
                finally
                {
                    release.Set();
                    Wait(client.ShutdownAsync());
                }
            }
        }

        static void SnapshotFailureRecovers()
        {
            var transport = new MemoryTransport();
            var client = Aligned(Options(5000), transport);
            try
            {
                var attrs = new ObservedDimensions();
                client.Core.PushOwnedEvent("invalid-snapshot", attrs);
                attrs.OnEnumerate = () => throw new InvalidOperationException("snapshot encoding failed");
                Wait(client.FlushAsync());
                client.Counter("recovered").Inc();
                Wait(client.FlushAsync());
                AssertX.Equal(2, transport.PostCount, "later snapshots can be sent after failure");
                AssertX.True(!transport.LastJson.Contains("invalid-snapshot"), "failed snapshot is not replayed");
                AssertX.True(transport.LastJson.Contains("[\"wardx.internal.frames_failed\",null,1]"), "failed snapshot counted");
                AssertX.True(transport.LastJson.Contains("[\"recovered\",null,1]"), "new observations survive failure");
            }
            finally { Wait(client.ShutdownAsync()); }
        }

        static void EncodingRunsOffCallerThread()
        {
            var callerThread = Thread.CurrentThread.ManagedThreadId;
            var transport = new MemoryTransport();
            var client = Aligned(Options(5000), transport);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var release = new ManualResetEventSlim())
            {
                var dims = new ObservedDimensions
                {
                    OnEnumerate = () =>
                    {
                        AssertX.True(Thread.CurrentThread.ManagedThreadId != callerThread, "encoding must not run on the caller thread");
                        entered.TrySetResult(true);
                        AssertX.True(release.Wait(5000), "encoding released by caller");
                    }
                };
                var frame = client.Core.SnapshotFrame().Frames[0];
                frame.Counters.Add(new CounterSample("encoding.probe", dims, 1));
                try
                {
                    var flush = client.FlushAsync();
                    Wait(entered.Task);
                    AssertX.True(!flush.IsCompleted, "caller continues while serialization is blocked");
                    client.Counter("during-encoding").Inc();
                    release.Set();
                    Wait(flush);
                    AssertX.Equal(1, dims.Enumerations, "envelope row converted once");
                    AssertX.True(transport.LastJson.Contains("encoding.probe"), "encoded frame delivered");
                    AssertX.Equal((double)Encoding.UTF8.GetByteCount(transport.LastJson), client.Core.Internal.BytesUncompressed, "byte metric comes from encoded bytes");
                }
                finally
                {
                    release.Set();
                    Wait(client.ShutdownAsync());
                }
            }
        }

        static void EncodingFailureDropsEveryFrame()
        {
            var transport = new MemoryTransport();
            var client = Aligned(Options(5000), transport);
            try
            {
                for (var i = 0; i < 3; i++)
                {
                    client.Event("discarded." + i);
                    var frame = client.Core.SnapshotFrame().Frames[0];
                    if (i == 0)
                    {
                        var dims = new ObservedDimensions { OnEnumerate = () => throw new InvalidOperationException("encoding failed") };
                        frame.Counters.Add(new CounterSample("broken", dims, 1));
                    }
                }
                Wait(client.FlushAsync());
                AssertX.Equal(0, transport.PostCount, "broken envelope not sent");
                AssertX.Equal(3.0, client.Core.Internal.FramesFailed, "all discarded frames counted");
                Wait(client.FlushAsync());
                AssertX.Equal(1, transport.PostCount, "next sync recovers");
                AssertX.True(!transport.LastJson.Contains("discarded."), "failed frames not replayed");
                AssertX.True(transport.LastJson.Contains("[\"wardx.internal.frames_failed\",null,3]"), "encoding loss is observable");
            }
            finally { Wait(client.ShutdownAsync()); }
        }

        static void EnvelopesRespectServerLimits()
        {
            var transport = new RecordingTransport();
            var options = Options(5000);
            options.MaxFrameBytes = 2048;
            options.MaxEnvelopeBytes = 8192;
            options.MaxEnvelopeItems = 25;
            options.AggregateIntervalMs = 60000;
            options.SyncIntervalMs = 60000;
            var client = WardxClient.Create(options, transport);
            try
            {
                Wait(client.FlushAsync());
                transport.Jsons.Clear();
                for (var i = 0; i < 200; i++) client.Event("sized", Dims.Of("i", i, "text", new string('x', 100)));
                Wait(client.FlushAsync());
                AssertX.True(transport.Jsons.Count > 1, "flush split into several envelopes");
                var seqs = new List<double>();
                var events = new List<double>();
                foreach (var json in transport.Jsons)
                {
                    AssertX.True(Encoding.UTF8.GetByteCount(json) <= 8192, "envelope within maxEnvelopeBytes");
                    var items = 0;
                    foreach (var frame in Json.Parse(json)["frames"].ArrayValue)
                    {
                        seqs.Add(frame["seq"].NumberValue);
                        var metrics = frame["metrics"];
                        foreach (var key in new[] { "counters", "gauges", "histograms", "distincts" })
                        {
                            if (metrics[key] != null) items += metrics[key].ArrayValue.Count;
                        }
                        items += frame["logs"].ArrayValue.Count;
                        foreach (var row in frame["events"].ArrayValue)
                        {
                            items++;
                            events.Add(row.ArrayValue[2]["i"].NumberValue);
                        }
                    }
                    AssertX.True(items <= 25, "envelope within maxEnvelopeItems");
                }
                for (var i = 1; i < seqs.Count; i++) AssertX.Equal(seqs[0] + i, seqs[i], "frames sent in sequence");
                AssertX.Equal(200, events.Count, "every event delivered once");
                for (var i = 0; i < events.Count; i++) AssertX.Equal((double)i, events[i], "event order preserved");

                transport.Jsons.Clear();
                transport.FailAt = 2;
                for (var i = 0; i < 200; i++) client.Event("sized", Dims.Of("i", i, "text", new string('x', 100)));
                Wait(client.FlushAsync());
                AssertX.Equal(2, transport.Jsons.Count, "sync stops at the failed envelope");
                var delivered = Json.Parse(transport.Jsons[0])["frames"].ArrayValue;
                transport.FailAt = 0;
                Wait(client.FlushAsync());
                var recovery = Json.Parse(transport.Jsons[2])["frames"].ArrayValue[0];
                var failed = 0.0;
                foreach (var row in recovery["metrics"]["counters"].ArrayValue)
                {
                    if (row.ArrayValue[0].StringValue == "wardx.internal.frames_failed") failed = row.ArrayValue[2].NumberValue;
                }
                var unsent = recovery["seq"].NumberValue - delivered[0]["seq"].NumberValue - delivered.Count;
                AssertX.True(unsent > 1, "several envelopes were left unsent");
                AssertX.Equal(unsent, failed, "unsent frames counted as failed");
            }
            finally { Wait(client.ShutdownAsync()); }
        }

        static void CoalescedFlushes()
        {
            var transport = new SlowTransport();
            var client = Aligned(Options(5000), transport);
            try
            {
                client.Counter("lost-on-failure").Inc();
                var first = client.FlushAsync();
                Wait(transport.Started.Task);
                var counter = client.Counter("operations");
                var pending = client.EnqueueSync(default);
                Parallel.For(0, 10000, _ =>
                {
                    counter.Inc();
                    AssertX.True(ReferenceEquals(pending, client.FlushAsync()), "flush storm shares one pending task");
                });
                AssertX.Equal(1, transport.Envelopes.Count, "no concurrent send while destination stalls");
                client.Event("pending-at-shutdown");
                var shutdown = client.ShutdownAsync();
                AssertX.True(ReferenceEquals(shutdown, client.ShutdownAsync()), "shutdown shared during flush storm");
                AssertX.True(ReferenceEquals(shutdown, client.FlushAsync()), "late flush joins shutdown instead of queuing after close");
                transport.Release.TrySetResult(true);
                Wait(Task.WhenAll(first, pending, shutdown));
                AssertX.True(!first.Result && pending.Result, "each queued sync reports its own delivery");
                AssertX.Equal(3, transport.Envelopes.Count, "active, coalesced and final sync only");
                AssertX.Equal(1, transport.MaxActive, "one active send");
                AssertX.Equal(1, transport.CloseCount, "close after drain only once");
                AssertX.True(transport.Envelopes[1].Contains("[\"operations\",null,10000]"), "exact operation count after saturation");
                AssertX.True(transport.Envelopes[1].Contains("pending-at-shutdown"), "queued flush includes latest event");
                AssertX.True(transport.Envelopes[1].Contains("wardx.internal.frames_failed"), "failed active batch reported");
                AssertX.True(!transport.Envelopes[1].Contains("lost-on-failure"), "failed data not replayed");
                Wait(client.FlushAsync());
                AssertX.Equal(3, transport.Envelopes.Count, "no sends after shutdown");
            }
            finally
            {
                transport.Release.TrySetResult(true);
                Wait(client.ShutdownAsync());
            }
        }

        static void SuspensionFlushesTheCutWindow()
        {
            var transport = new RecordingTransport();
            var client = Aligned(Options(5000), transport);
            try
            {
                client.Counter("before.pause").Inc();
                client.Suspend();
                var paused = Clock.UnixMs();
                Wait(client.EnqueueSync(default));
                AssertX.Equal(1, transport.Jsons.Count, "suspension flushes");
                AssertX.True(transport.Jsons[0].Contains("before.pause"), "flush carries pre-pause data");
                var cut = Json.Parse(transport.Jsons[0])["frames"].ArrayValue[0];
                AssertX.True(cut["to"].NumberValue <= paused, "flushed window ends at the pause");

                Thread.Sleep(30);
                var resuming = Clock.UnixMs();
                client.Resume();
                client.Counter("after.resume").Inc();
                Wait(client.FlushAsync());
                var resumed = Json.Parse(transport.Jsons[1])["frames"].ArrayValue[0];
                AssertX.True(resumed["from"].NumberValue >= resuming, "window after resume starts at the resume");
            }
            finally { Wait(client.ShutdownAsync()); }
        }

        static void FramesFollowTheServerClock()
        {
            const long deviceAheadMs = 600_000;
            var transport = new SkewedServerTransport { ServerAheadMs = -deviceAheadMs };
            var client = WardxClient.Create(Options(5000), transport);
            try
            {
                client.Counter("before.alignment").Inc();
                client.Event("before.alignment");
                Wait(client.EnqueueSnapshot());
                AssertX.Equal(0, client.Core.TakePendingFrames().Count, "no frame is captured before the server clock is known");

                var before = Clock.UnixMs();
                Wait(client.FlushAsync());
                var after = Clock.UnixMs();
                AssertX.Equal(2, transport.Jsons.Count, "unaligned flush learns the clock, then sends frames");
                AssertX.Equal(0, Json.Parse(transport.Jsons[0])["frames"].ArrayValue.Count, "first envelope carries no frames");
                var frame = Json.Parse(transport.Jsons[1])["frames"].ArrayValue[0];
                var from = frame["from"].NumberValue;
                var to = frame["to"].NumberValue;
                var eventTime = frame["events"].ArrayValue[0].ArrayValue[0].NumberValue;
                AssertX.True(from <= eventTime && eventTime <= to, "shifted window still contains its events");
                // The offset comes from a request midpoint, so it can be off by half a round trip within [before, after].
                var estimateError = (after - before + 1) / 2;
                AssertX.True(to >= before - deviceAheadMs && to <= after - deviceAheadMs + estimateError, "frame end is in server time");
                AssertX.True(transport.Jsons[1].Contains("before.alignment"), "data recorded before alignment is delivered");

                client.Gauge("after.alignment").Set(1);
                Wait(client.FlushAsync());
                AssertX.Equal(3, transport.Jsons.Count, "aligned flush sends once");
                var gauge = Json.Parse(transport.Jsons[2])["frames"].ArrayValue[0]["metrics"]["gauges"].ArrayValue[0];
                AssertX.True(gauge.ArrayValue[3].NumberValue <= Clock.UnixMs() - deviceAheadMs + estimateError, "gauge timestamp is in server time");
            }
            finally { Wait(client.ShutdownAsync()); }
        }

        static void FramesWaitForTheServerClock()
        {
            var transport = new SkewedServerTransport();
            var client = WardxClient.Create(Options(5000), transport);
            try
            {
                client.Counter("startup").Inc();
                Wait(client.EnqueueSync(default));
                AssertX.Equal(1, transport.Jsons.Count, "unaligned tick sends an envelope to learn the clock");
                AssertX.Equal(0, Json.Parse(transport.Jsons[0])["frames"].ArrayValue.Count, "tick envelope carries no frames");
                Wait(client.EnqueueSync(new SyncFlags { Bootstrap = true }));
                AssertX.Equal(2, transport.Jsons.Count, "aligned bootstrap sends once");
                AssertX.True(transport.Jsons[1].Contains("startup"), "startup data follows alignment");
            }
            finally { Wait(client.ShutdownAsync()); }
        }

        static void MissingServerTimeFailsTheSync()
        {
            var transport = new SkewedServerTransport { OmitServerTime = true };
            var client = WardxClient.Create(Options(5000), transport);
            try
            {
                client.Counter("never.aligned").Inc();
                Wait(client.FlushAsync());
                AssertX.Equal(1, transport.Jsons.Count, "no frames follow a response without serverTime");
                AssertX.True(!client.Core.ClockAligned, "clock stays unaligned");
                AssertX.True(client.Core.Internal.FramesFailed >= 1, "contract violation is counted");
            }
            finally { Wait(client.ShutdownAsync()); }
        }

        static void InvalidResponsesFail()
        {
            foreach (var response in new[] { "", "{}", "{\"ok\":false}", "not JSON",
                ServerResponses.Stamp("{\"ok\":true,\"configVersion\":1,\"configContext\":\"bad\",\"config\":{\"values\":{},\"experiments\":[]}}") })
            {
                var transport = new RecordingTransport { Response = response };
                var client = Aligned(Options(5000), transport);
                try
                {
                    client.Event("purchase");
                    var flush = client.FlushAsync();
                    Wait(flush);
                    AssertX.True(!flush.Result, "invalid acknowledgement fails flush");
                    AssertX.Equal(1.0, client.Core.Internal.FramesFailed, "2xx requires an acknowledgement");
                    AssertX.Equal(0.0, client.Core.Internal.FramesSent);
                }
                finally { client.Stop(); }
            }
        }

        static void LostExposure(bool evict)
        {
            var options = Options(5000);
            if (evict) options.MaxPendingFrames = 1;
            var transport = new SlowTransport { FailFirst = !evict };
            var client = Aligned(options, transport);
            try
            {
                client.Core.ApplyConfig(1, new Dictionary<string, object> { ["message.delayMs"] = 1000 },
                    new List<ExperimentDefinition> { Fixtures.MessageDelay() });
                client.Identify("one");
                client.Config.Get("message.delayMs", 0);
                Wait(client.EnqueueSnapshot());
                var first = evict ? null : client.FlushAsync();
                if (!evict) Wait(transport.Started.Task);
                client.Experiment.Goal("message.sent");
                client.Conversion("one", "purchase");
                if (!evict) Wait(client.EnqueueSnapshot());
                transport.Release.TrySetResult(true);
                if (!evict) AssertX.True(!first.GetAwaiter().GetResult(), "exposure failed");
                AssertX.True(!client.FlushAsync().GetAwaiter().GetResult(), "lost evidence reported");
                var sent = transport.Envelopes[transport.Envelopes.Count - 1];
                AssertX.True(!sent.Contains("experiment.goal") && sent.Contains("retention.conversion"), "no orphan goal");
                client.Config.Get("message.delayMs", 0);
                client.Experiment.Goal("message.sent");
                AssertX.True(client.FlushAsync().GetAwaiter().GetResult(), "new exposure succeeds");
                sent = transport.Envelopes[transport.Envelopes.Count - 1];
                AssertX.True(sent.Contains("experiment.goal") && sent.Contains("experiment.exposure"), "fresh evidence");
            }
            finally
            {
                transport.Release.TrySetResult(true);
                client.Stop();
            }
        }

        static void RepeatedCardinalityLoss()
        {
            var options = Options(5000);
            options.MaxSeriesPerMetric = 1;
            var client = Aligned(options, new RecordingTransport());
            try
            {
                client.Counter("purchases").Inc();
                var dims = new Dictionary<string, object> { ["region"] = "b" };
                var rejected = client.Counter("purchases", dims);
                rejected.Inc();
                AssertX.True(!client.FlushAsync().GetAwaiter().GetResult(), "initial rejection");
                client.Counter("purchases", dims).Inc();
                AssertX.True(!client.FlushAsync().GetAwaiter().GetResult(), "repeated rejection");
                rejected.Add(2);
                AssertX.True(!client.FlushAsync().GetAwaiter().GetResult(), "cached rejection");
                AssertX.True(client.FlushAsync().GetAwaiter().GetResult(), "clean window");
            }
            finally { client.Stop(); }
        }

        static void BufferedAttributes()
        {
            var transport = new RecordingTransport();
            var client = Aligned(Options(5000), transport);
            try
            {
                var nested = new List<object> { "original" };
                var attrs = new Dictionary<string, object> { ["items"] = nested };
                client.Event("one", attrs);
                client.Log.Info("one", attrs);
                nested[0] = "changed";
                Wait(client.EnqueueSnapshot());
                attrs.Clear();
                AssertX.True(client.FlushAsync().GetAwaiter().GetResult(), "delivery");
                var frame = Json.Parse(transport.Jsons[0])["frames"].ArrayValue[0];
                AssertX.Equal("original", frame["events"].ArrayValue[0].ArrayValue[2]["items"].ArrayValue[0].StringValue, "event copy");
                AssertX.Equal("original", frame["logs"].ArrayValue[0].ArrayValue[3]["items"].ArrayValue[0].StringValue, "log copy");
            }
            finally { client.Stop(); }
        }

        sealed class FlushTracer : TracerBase
        {
            public WardxClient Client;
            public int Completed;
            void Flush()
            {
                var task = Client.FlushAsync();
                if (task.Wait(2000) && task.Result) Completed++;
            }
            public override void Event(EventRecord record) => Flush();
            public override void Measure(MeasureRecord record) => Flush();
            public override void Log(LogRecord record) => Flush();
        }

        static void TracerCanFlush()
        {
            var options = Options(5000);
            var tracer = new FlushTracer();
            options.Tracer = tracer;
            var client = tracer.Client = Aligned(options, new RecordingTransport());
            try
            {
                client.Event("one");
                client.Counter("count").Inc();
                client.Log.Info("two");
                AssertX.Equal(3, tracer.Completed, "callbacks can wait for flush outside the lock");
            }
            finally { client.Stop(); }
        }

        sealed class ThrowOnceTracer : TracerBase
        {
            public readonly TaskCompletionSource<bool> Called = new TaskCompletionSource<bool>();
            public override void Frame(FrameRecord record)
            {
                if (!Called.TrySetResult(true)) return;
                throw new InvalidOperationException("tracer failed");
            }
        }

        static void RetainedDelivery()
        {
            foreach (var status in new[] { 413, 503, 0 })
            {
                var options = Options(5000);
                options.RetainedPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
                options.MaxEnvelopeItems = 1;
                if (status == 0) options.Tracer = new ThrowOnceTracer();
                var transport = new RecordingTransport { FailAt = status == 0 ? 0 : 3, FailureStatus = status };
                var client = Aligned(options, transport);
                try
                {
                    client.RetainedCounter("offline.a").Inc();
                    client.RetainedCounter("offline.b").Inc();
                    client.RetainedDistinct("offline.c").Add("one");
                    var delivered = client.FlushAsync().GetAwaiter().GetResult();
                    AssertX.Equal(status == 0, delivered, "only transport rejection fails delivery");
                    if (status == 0) Wait(((ThrowOnceTracer)options.Tracer).Called.Task);
                    else
                    {
                        client.Stop();
                        transport = new RecordingTransport();
                        client = Aligned(options, transport);
                    }
                    AssertX.True(client.FlushAsync().GetAwaiter().GetResult(), "remaining values delivered");
                    var sent = string.Join("", transport.Jsons);
                    AssertX.Equal(status == 0, sent.Contains("offline.a"), "accepted prefix stays committed");
                    AssertX.Equal(status != 413, sent.Contains("offline.b"), "permanent rejection only drops this envelope");
                    AssertX.True(sent.Contains("offline.c"), "unattempted distinct survives");
                    transport.Jsons.Clear();
                    AssertX.True(client.FlushAsync().GetAwaiter().GetResult(), "following flush succeeds");
                    AssertX.True(!string.Join("", transport.Jsons).Contains("offline."), "no retained rows replayed");
                }
                finally
                {
                    client.Stop();
                    File.Delete(options.RetainedPath);
                }
            }
        }

        static void ExperimentDelivery()
        {
            var options = Options(5000);
            options.MaxBufferedEvents = 3;
            var transport = new RecordingTransport();
            var client = Aligned(options, transport);
            try
            {
                var values = new Dictionary<string, object> { ["message.delayMs"] = 1000 };
                client.Core.ApplyConfig(1, values, new List<ExperimentDefinition> { Fixtures.MessageDelay() });
                client.Identify("one");
                for (var i = 0; i < 3; i++) client.Event("fill");
                client.Config.Get("message.delayMs", 0);
                AssertX.True(!client.FlushAsync().GetAwaiter().GetResult(), "full buffer loses the exposure");
                client.Config.Get("message.delayMs", 0);
                client.Experiment.Goal("message.sent");
                client.Conversion("one", "purchase");
                AssertX.True(client.FlushAsync().GetAwaiter().GetResult(), "second read can expose");
                var sent = transport.Jsons[1];
                AssertX.True(sent.Contains("experiment.exposure") && sent.Contains("experiment.goal")
                    && sent.Contains("retention.conversion"), "goal has its exposure");

                client.Identify("two");
                client.Config.Get("message.delayMs", 0);
                client.Experiment.Goal("message.sent");
                client.Conversion("two", "purchase");
                Wait(client.EnqueueSnapshot());
                client.Core.ApplyConfig(2, values, new List<ExperimentDefinition>());
                AssertX.True(!client.FlushAsync().GetAwaiter().GetResult(), "stale sealed events reported");
                sent = transport.Jsons[2];
                AssertX.True(!sent.Contains("experiment.exposure") && !sent.Contains("experiment.goal")
                    && sent.Contains("retention.conversion"), "unrelated conversion survives");
                AssertX.True(client.FlushAsync().GetAwaiter().GetResult(), "loss reported once");
            }
            finally { client.Stop(); }
        }

        static void ShutdownDrainsConcurrentWrites()
        {
            var transport = new SlowTransport { FailFirst = false };
            var client = Aligned(Options(5000), transport);
            client.Event("first");
            var closing = client.ShutdownAsync();
            Wait(transport.Started.Task);
            client.Conversion("one", "purchase");
            var late = client.FlushAsync();
            transport.Release.TrySetResult(true);
            Wait(closing);
            AssertX.True(late.Result && transport.Envelopes.Count == 2
                && transport.Envelopes[1].Contains("retention.conversion"), "late conversion delivered before close");
            client.Conversion("two", "purchase");
            AssertX.True(!client.FlushAsync().GetAwaiter().GetResult(), "writes after close are not confirmed");
            AssertX.Equal(1, transport.CloseCount, "transport closed once");

            var closingTransport = new SlowTransport { FailFirst = false };
            var closingClient = Aligned(Options(5000), closingTransport);
            Task<bool> atClose = null;
            closingTransport.OnClose = () =>
            {
                closingClient.Event("after-final-drain");
                atClose = closingClient.FlushAsync();
            };
            closingTransport.Release.TrySetResult(true);
            Wait(closingClient.ShutdownAsync());
            AssertX.True(!atClose.Result, "the final result includes writes during transport close");
        }

        static void RetainedDuringSnapshot()
        {
            var options = Options(5000);
            options.RetainedPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
            var transport = new SlowTransport { FailFirst = false };
            var client = Aligned(options, transport);
            try
            {
                client.RetainedCounter("offline.stored").Inc();
                client.Event("first");
                var flush = client.FlushAsync();
                Wait(transport.Started.Task);
                client.Event("second");
                var frame = client.Core.CaptureFrameIfDirty();
                transport.Release.TrySetResult(true);
                Wait(flush);
                AssertX.True(!flush.Result, "an open snapshot cannot confirm unsent retained data");
                client.Core.CommitSnapshot(FrameBuilder.SplitToMaxBytes(frame, 65000, 100));
                AssertX.True(client.FlushAsync().GetAwaiter().GetResult(), "retained data recovers");
                AssertX.Equal(1, transport.Envelopes.FindAll(json => json.Contains("offline.stored")).Count, "sent once");
            }
            finally
            {
                transport.Release.TrySetResult(true);
                client.Stop();
                File.Delete(options.RetainedPath);
            }
        }

        static void QueuedFlushSeesSharedRejection(bool retained)
        {
            var options = Options(5000);
            if (retained) options.RetainedPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
            var target = retained ? "offline.late" : "retention.conversion";
            var transport = new SlowTransport { FailFirst = false, RejectContaining = target };
            var client = retained ? Aligned(options, transport) : WardxClient.Create(options, transport);
            try
            {
                if (retained) client.Event("before");
                var first = client.FlushAsync();
                Wait(transport.Started.Task);
                if (retained) client.RetainedCounter(target).Inc();
                else client.Conversion("buyer", "purchase");
                var next = client.FlushAsync();
                transport.Release.TrySetResult(true);
                Wait(Task.WhenAll(first, next));
                AssertX.True(!first.Result && !next.Result, "both callers see rejection of " + target);
                AssertX.True(client.FlushAsync().GetAwaiter().GetResult(), "clean flush succeeds");
                AssertX.Equal(1, transport.Envelopes.FindAll(json => json.Contains(target)).Count, "no replay");
            }
            finally
            {
                transport.Release.TrySetResult(true);
                client.Stop();
                if (retained) File.Delete(options.RetainedPath);
            }
        }

        static void SharedRetainedDeliveryDoesNotInheritEarlierLoss()
        {
            var options = Options(5000);
            options.MaxBufferedEvents = 1;
            options.RetainedPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
            var transport = new SlowTransport { FailFirst = false };
            var client = Aligned(options, transport);
            try
            {
                client.Event("first");
                client.Event("overflow");
                var first = client.FlushAsync();
                Wait(transport.Started.Task);
                client.RetainedCounter("offline.late").Inc();
                var next = client.FlushAsync();
                transport.Release.TrySetResult(true);
                Wait(Task.WhenAll(first, next));
                AssertX.True(!first.Result && next.Result, "overflow predates the shared retained flight");
                AssertX.Equal(1, transport.Envelopes.FindAll(json => json.Contains("offline.late")).Count, "late metric delivered once");
            }
            finally
            {
                transport.Release.TrySetResult(true);
                client.Stop();
                File.Delete(options.RetainedPath);
            }
        }

        static void StoppedClientCannotOverwriteRetainedFile(int stallAt)
        {
            var options = Options(5000);
            options.RetainedPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
            var transport = new SlowTransport { FailFirst = false, StallAt = stallAt };
            var old = Aligned(options, transport);
            try
            {
                old.RetainedCounter("offline.old").Inc();
                var sending = old.FlushAsync();
                Wait(transport.Started.Task);
                AssertX.Equal(stallAt == 2, transport.Envelopes[stallAt - 1].Contains("offline.old"), "expected request in flight");
                old.Stop();
                var next = Aligned(options, new RecordingTransport());
                next.RetainedCounter("offline.new").Inc();
                next.Stop();
                transport.Release.TrySetResult(true);
                Wait(sending);
                var recorded = new RecordingTransport();
                var restored = Aligned(options, recorded);
                try
                {
                    AssertX.True(restored.FlushAsync().GetAwaiter().GetResult(), "restart delivers retained values");
                    AssertX.Equal(1, recorded.Jsons.FindAll(json => json.Contains("offline.new")).Count, "new values survive late completion");
                }
                finally { restored.Stop(); }
            }
            finally
            {
                transport.Release.TrySetResult(true);
                old.Stop();
                File.Delete(options.RetainedPath);
            }
        }

        static void GrowingAttributesPreserveLaterFrames()
        {
            var options = Options(5000);
            options.MaxFrameBytes = 1024;
            options.MaxEnvelopeBytes = 1100;
            var transport = new RecordingTransport();
            var client = Aligned(options, transport);
            try
            {
                client.Event("large", Dims.Of("text", new string('x', 500)));
                Wait(client.EnqueueSnapshot());
                client.SetAttributes(Dims.Of("text", new string('x', 300)));
                client.Conversion("buyer", "purchase");
                AssertX.True(!client.FlushAsync().GetAwaiter().GetResult(), "oversized frame fails flush");
                AssertX.True(transport.Jsons.TrueForAll(json => Encoding.UTF8.GetByteCount(json) <= 1100 && !json.Contains("large")), "only frames within budget sent");
                AssertX.Equal(1, transport.Jsons.FindAll(json => json.Contains("retention.conversion")).Count, "later conversion delivered");
                AssertX.True(client.FlushAsync().GetAwaiter().GetResult(), "clean flush succeeds");
            }
            finally { client.Stop(); }
        }

        sealed class ThrowingSyncTracer : TracerBase
        {
            public readonly TaskCompletionSource<bool> Called = new TaskCompletionSource<bool>();
            public override void Sync(SyncRecord record)
            {
                if (record.Ok && record.Frames > 0 && Called.TrySetResult(true))
                    throw new InvalidOperationException("trace failed");
            }
        }

        static void ThrowingSyncTracerCannotReplayRetained()
        {
            var options = Options(5000);
            options.RetainedPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
            var tracer = new ThrowingSyncTracer();
            options.Tracer = tracer;
            var transport = new RecordingTransport();
            var client = Aligned(options, transport);
            try
            {
                client.RetainedCounter("offline.traced").Inc();
                var delivered = client.FlushAsync().GetAwaiter().GetResult();
                Wait(tracer.Called.Task);
                AssertX.True(client.FlushAsync().GetAwaiter().GetResult(), "following flush succeeds");
                AssertX.Equal(1, transport.Jsons.FindAll(json => json.Contains("offline.traced")).Count, "accepted counter delivered once");
                AssertX.True(delivered, "tracing cannot invalidate an acknowledgement");
            }
            finally
            {
                client.Stop();
                File.Delete(options.RetainedPath);
            }
        }

        sealed class WaitingTracer : TracerBase
        {
            public bool OnFrame;
            public WardxClient Client;
            public readonly TaskCompletionSource<bool> Completed = new TaskCompletionSource<bool>();
            int _started;

            void FlushOnce()
            {
                if (Interlocked.Exchange(ref _started, 1) != 0) return;
                Client.Event("nested");
                var flush = Client.FlushAsync();
                Completed.TrySetResult(flush.Wait(2000) && flush.Result);
            }

            public override void Frame(FrameRecord record) { if (OnFrame) FlushOnce(); }
            public override void Sync(SyncRecord record) { if (!OnFrame) FlushOnce(); }
        }

        static void TraceCanWaitForFlush(bool onFrame)
        {
            var options = Options(5000);
            var tracer = new WaitingTracer { OnFrame = onFrame };
            options.Tracer = tracer;
            var transport = new RecordingTransport();
            var client = tracer.Client = Aligned(options, transport);
            try
            {
                client.Event("outer");
                AssertX.True(client.FlushAsync().GetAwaiter().GetResult(), "outer flush succeeds");
                Wait(tracer.Completed.Task);
                AssertX.True(tracer.Completed.Task.Result, "tracer can synchronously wait for a flush");
                AssertX.Equal(1, transport.Jsons.FindAll(json => json.Contains("nested")).Count, "nested event delivered once");
            }
            finally { client.Stop(); }
        }

        static void QueuedFlushOwnsLaterLosses()
        {
            var options = Options(5000);
            options.MaxBufferedEvents = 1;
            var transport = new SlowTransport();
            var client = Aligned(options, transport);
            try
            {
                client.Event("first");
                var first = client.FlushAsync();
                Wait(transport.Started.Task);
                client.Event("next");
                client.Event("overflow");
                Wait(client.EnqueueSnapshot());
                var next = client.FlushAsync();
                transport.Release.TrySetResult(true);
                Wait(Task.WhenAll(first, next));
                AssertX.True(!next.Result, "the previous flush cannot consume a later snapshot loss");
                AssertX.True(client.FlushAsync().GetAwaiter().GetResult(), "clean flush succeeds");
            }
            finally
            {
                transport.Release.TrySetResult(true);
                client.Stop();
            }
        }

        static void FlushReportsLosses()
        {
            var options = Options(5000);
            options.MaxBufferedLogs = 1;
            options.MaxBufferedEvents = 1;
            options.MaxFrameBytes = 1024;
            var transport = new RecordingTransport();
            var client = Aligned(options, transport);
            try
            {
                bool Flush()
                {
                    var task = client.FlushAsync();
                    Wait(task);
                    return task.Result;
                }
                client.Log.Info("first");
                client.Log.Error("replacement");
                AssertX.True(!Flush(), "log eviction fails flush");
                AssertX.True(Flush(), "clean flush recovers");
                client.Event("first");
                client.Event("overflow");
                AssertX.True(!Flush(), "event overflow fails flush");
                client.Event("large", Dims.Of("text", new string('x', 2000)));
                AssertX.True(!Flush(), "oversized row fails flush");
                transport.FailAt = transport.Jsons.Count + 1;
                client.Event("lost");
                Wait(client.EnqueueSnapshot());
                Wait(client.EnqueueSync(default));
                AssertX.True(!Flush(), "background loss reaches next flush");
                AssertX.True(Flush(), "background loss reported once");
            }
            finally { client.Stop(); }
        }

        static void TightEnvelopes()
        {
            var transport = new RecordingTransport();
            var options = Options(5000);
            options.MaxFrameBytes = 1024;
            options.MaxEnvelopeBytes = 1100;
            options.MaxBufferedLogs = 1;
            var client = Aligned(options, transport);
            try
            {
                client.Log.Info("first");
                client.Log.Error("replacement");
                client.Event("oversized", Dims.Of("text", new string('x', 800)));
                client.Event("purchase");
                Wait(client.FlushAsync());
                var sent = string.Join("", transport.Jsons);
                AssertX.True(sent.Contains("purchase") && !sent.Contains("oversized"), "only fitting events delivered");
                AssertX.True(sent.Contains("wardx.internal.frame_rows_dropped") && sent.Contains("wardx.internal.logs_dropped"), "losses counted");
                foreach (var json in transport.Jsons) AssertX.True(Encoding.UTF8.GetByteCount(json) <= 1100, "request fits");
                var count = transport.Jsons.Count;
                client.SetAttributes(Dims.Of("text", new string('x', 1000)));
                Wait(client.FlushAsync());
                AssertX.Equal(count, transport.Jsons.Count, "oversized metadata never sent");
            }
            finally { client.Stop(); }
        }

        static void Wait(Task task)
        {
            AssertX.True(Task.WhenAny(task, Task.Delay(5000)).GetAwaiter().GetResult() == task, "operation completes within test deadline");
            task.GetAwaiter().GetResult();
        }

        static WardxClient Aligned(WardxOptions options, ISyncTransport transport)
        {
            var client = WardxClient.Create(options, transport);
            var now = Clock.UnixMs();
            client.Core.AlignClock(now, now, now);
            return client;
        }

        static WardxOptions Options(int httpTimeoutMs)
        {
            return new WardxOptions
            {
                Endpoint = "http://127.0.0.1:9",
                ProjectKey = "test-key",
                Project = "demo",
                Role = "unity",
                AppVersion = "1.0.0",
                Environment = "test",
                PrivacySalt = "test-salt",
                HttpTimeoutMs = httpTimeoutMs
            };
        }

        static void RunRealHttpShutdown()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            using (var listener = new HttpListener())
            {
                listener.Prefixes.Add("http://127.0.0.1:" + port + "/");
                listener.Start();
                var received = Task.Run(async () =>
                {
                    var context = await listener.GetContextAsync().ConfigureAwait(false);
                    using (var body = new MemoryStream())
                    {
                        await context.Request.InputStream.CopyToAsync(body).ConfigureAwait(false);
                    }
                    var response = Encoding.UTF8.GetBytes(ServerResponses.Stamp("{\"ok\":true,\"configVersion\":0}"));
                    context.Response.StatusCode = 200;
                    context.Response.ContentType = "application/json";
                    context.Response.ContentLength64 = response.Length;
                    await context.Response.OutputStream.WriteAsync(response, 0, response.Length).ConfigureAwait(false);
                    context.Response.Close();
                    return true;
                });
                var options = Options(1000);
                options.Endpoint = "http://127.0.0.1:" + port;
                var client = WardxClient.Create(
                    options,
                    new HttpClientTransport(options.Endpoint, options.ProjectKey, options.HttpTimeoutMs.Value)
                );
                client.Event("real-http-shutdown");
                client.ShutdownAsync().GetAwaiter().GetResult();
                AssertX.True(received.GetAwaiter().GetResult(), "real HTTP server received shutdown frame");
            }
        }
    }

    static class JsonTests
    {
        public static void Run()
        {
            var json = Json.Stringify(new System.Collections.Generic.Dictionary<string, object>
            {
                ["a"] = 1,
                ["b"] = "x",
                ["c"] = null,
                ["d"] = true
            });
            AssertX.Equal("{\"a\":1,\"b\":\"x\",\"c\":null,\"d\":true}", json, "stringify");
            var parsed = Json.Parse("{\"ok\":true,\"configVersion\":12,\"n\":1.5}");
            AssertX.True(parsed["ok"].BoolValue, "ok");
            AssertX.Equal(12.0, parsed["configVersion"].NumberValue, "version");
            AssertX.Equal(1.5, parsed["n"].NumberValue, "float");
        }
    }
}
