using System;
using System.IO;
using System.Threading.Tasks;

namespace Wardx.Tests
{
    static class ConfigCacheTests
    {
        const string Token = "eb73e4a74e3c94df";

        public static void Run()
        {
            SnapshotSurvivesOfflineRestart();
            UnreadableCacheUsesFallback();
            InvalidCacheAllowsRecovery();
        }

        static void SnapshotSurvivesOfflineRestart()
        {
            var path = TempPath();
            try
            {
                var online = new MemoryTransport
                {
                    Response = "{\"ok\":true,\"configVersion\":13,\"configContext\":\"" + Token +
                        "\",\"config\":{\"values\":{\"feature.enabled\":true,\"ratio\":1.0},\"experiments\":[]}}"
                };
                var first = WardxClient.Create(Options(path), online);
                AssertX.Equal(false, first.Config.Get("feature.enabled", false), "fallback before the first sync");
                Wait(first.FlushAsync());
                Wait(first.ShutdownAsync());

                var offline = new SwitchableTransport { Fail = true };
                var second = WardxClient.Create(Options(path), offline);
                try
                {
                    AssertX.Equal(true, second.Config.Get("feature.enabled", false), "cached value before any sync");
                    AssertX.Equal(1.0, second.Config.Get("ratio", 0.0), "cached number");
                    Wait(second.FlushAsync());
                    AssertX.Equal(true, second.Config.Get("feature.enabled", false), "cached value survives a failed sync");
                    var envelope = Json.Parse(offline.Jsons[0]);
                    AssertX.Equal(13.0, envelope["configVersion"].NumberValue, "cached version is reported to the server");
                    AssertX.Equal(Token, envelope["configContext"].StringValue, "cached context is reported to the server");
                }
                finally { second.Stop(); }
            }
            finally { Delete(path); }
        }

        static void UnreadableCacheUsesFallback()
        {
            var path = TempPath();
            try
            {
                File.WriteAllText(path, "{\"configVersion\":13,\"config\":");
                var client = WardxClient.Create(Options(path), new SwitchableTransport { Fail = true });
                try
                {
                    AssertX.Equal(false, client.Config.Get("feature.enabled", false), "unreadable cache is ignored");
                }
                finally { client.Stop(); }
            }
            finally { Delete(path); }
        }

        static void InvalidCacheAllowsRecovery()
        {
            var path = TempPath();
            try
            {
                foreach (var metadata in new[] {
                    "\"ok\":true,\"configVersion\":13,\"configContext\":\"bad\"",
                    "\"ok\":true,\"configVersion\":-1,\"configContext\":\"" + Token + "\"",
                    "\"ok\":false,\"configVersion\":13,\"configContext\":\"" + Token + "\""
                })
                {
                    File.WriteAllText(path, "{" + metadata + ",\"config\":{\"values\":{\"stale\":true},\"experiments\":[]}}");
                    var client = WardxClient.Create(Options(path), new MemoryTransport());
                    try
                    {
                        AssertX.Equal(false, client.Config.Get("stale", false));
                        Wait(client.FlushAsync());
                        AssertX.Equal(1000, client.Config.Get("message.delayMs", 0));
                    }
                    finally { client.Stop(); }
                }
            }
            finally { Delete(path); }
        }

        static WardxOptions Options(string path)
        {
            return new WardxOptions
            {
                Endpoint = "http://127.0.0.1:9",
                ProjectKey = "test-key",
                Project = "demo",
                Role = "unity",
                AppVersion = "0.0.0",
                Environment = "test",
                PrivacySalt = "test-salt",
                AggregateIntervalMs = 60_000,
                SyncIntervalMs = 60_000,
                ConfigPath = path
            };
        }

        static string TempPath()
        {
            return Path.Combine(Path.GetTempPath(), "wardx-config-" + Guid.NewGuid().ToString("N") + ".json");
        }

        static void Delete(string path)
        {
            File.Delete(path);
            File.Delete(path + ".tmp");
        }

        static void Wait(Task task)
        {
            AssertX.True(Task.WhenAny(task, Task.Delay(5000)).GetAwaiter().GetResult() == task, "operation completes within test deadline");
            task.GetAwaiter().GetResult();
        }
    }
}
