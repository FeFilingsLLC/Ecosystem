using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;
using ES.Central.Ui;
using Xunit;

namespace ES.Central.Ui.UnitTests;

/// <summary>
/// The proxy model lists load concurrently and report as each URL finishes — a dead proxy must not hold
/// the live ones off the Engine page (issue #23).
/// </summary>
public sealed class ProxyModelsLoadTests
{
    private sealed class FakeProxyHost : IProxyHost
    {
        private readonly Func<string, Task<List<ProxyModelRow>>> _models;

        public FakeProxyHost(Func<string, Task<List<ProxyModelRow>>> models) => _models = models;

        public Task<List<ProxyModelRow>> ModelsAsync(string url) => _models(url);

        public Task<List<ProxyRow>> ListAsync() => throw new NotSupportedException();
        public Task<ProxyDraft> DraftAsync(string id) => throw new NotSupportedException();
        public Task<string> SaveAsync(ProxyDraft draft) => throw new NotSupportedException();
        public Task DeleteAsync(string id) => throw new NotSupportedException();
        public Task<ProbeResult> TestAsync(string url) => throw new NotSupportedException();
    }

    [Fact]
    public async Task A_live_proxy_reports_before_a_slow_proxy_finishes()
    {
        const string slow = "http://slow.example:59898";
        const string fast = "http://fast.example:59898";

        var slowGate = new TaskCompletionSource<List<ProxyModelRow>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fastReported = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var proxied = new FakeProxyHost(url => url == slow
            ? slowGate.Task
            : Task.FromResult(new List<ProxyModelRow> { new ProxyModelRow("fast-1", "model-fast") }));

        var loaded = new ConcurrentDictionary<string, List<ProxyModelRow>>();

        Task load = ProxyModelsLoad.LoadAllAsync(
            proxied,
            new[] { slow, fast },
            started: _ => { },
            loaded: (url, models) =>
            {
                loaded[url] = models;

                if (url == fast)
                    fastReported.TrySetResult(true);
            },
            failed: (_, _) => { },
            finished: _ => { });

        // The fast URL must arrive while the slow one is still pending — the old sequential loop awaited
        // the first URL before starting the second and would time out here.
        await fastReported.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(loaded.ContainsKey(fast));
        Assert.False(load.IsCompleted);

        slowGate.TrySetResult(new List<ProxyModelRow> { new ProxyModelRow("slow-1", "model-slow") });
        await load;

        Assert.Equal("model-slow", loaded[slow][0].Model);
    }

    [Fact]
    public async Task A_failing_proxy_is_reported_without_stopping_the_others()
    {
        const string dead = "http://dead.example:59898";
        const string live = "http://live.example:59898";

        var proxied = new FakeProxyHost(url => url == dead
            ? Task.FromException<List<ProxyModelRow>>(new InvalidOperationException("no answer"))
            : Task.FromResult(new List<ProxyModelRow> { new ProxyModelRow("live-1", "model-live") }));

        var loaded = new ConcurrentDictionary<string, List<ProxyModelRow>>();
        var failed = new ConcurrentDictionary<string, Exception>();
        var finished = new ConcurrentBag<string>();

        await ProxyModelsLoad.LoadAllAsync(
            proxied,
            new[] { dead, live },
            started: _ => { },
            loaded: (url, models) => loaded[url] = models,
            failed: (url, exc) => failed[url] = exc,
            finished: url => finished.Add(url));

        Assert.True(failed.ContainsKey(dead));
        Assert.True(loaded.ContainsKey(live));
        Assert.Equal(2, finished.Count);
    }
}
