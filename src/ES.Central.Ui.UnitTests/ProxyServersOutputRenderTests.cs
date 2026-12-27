using ES.Central.Ui.Pages;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ES.Central.Ui.UnitTests;

/// <summary>The operator-facing output states as rendered, not just as mapping arithmetic.</summary>
public sealed class ProxyServersOutputRenderTests
{
    [Fact]
    public async Task A_declared_image_output_prints_generates_images()
    {
        string html = await RenderAsync(Row("image-connection", new ProxyCapabilities
        {
            OutputDeclared = true,
            GeneratesImages = true
        }));

        Assert.Contains("image-connection", html);
        Assert.Contains("generates images", html);
        Assert.DoesNotContain("output unknown", html);
    }

    [Fact]
    public async Task An_undeclared_output_prints_unknown_instead_of_reading_as_plain_chat()
    {
        string html = await RenderAsync(Row("chat-connection", new ProxyCapabilities
        {
            Declared = true
        }));

        Assert.Contains("chat-connection", html);
        Assert.Contains("output unknown", html);
        Assert.DoesNotContain("generates images", html);
        Assert.DoesNotContain("text-only output", html);
    }

    private static ProxyRow Row(string id, ProxyCapabilities capabilities) =>
        new(id, "http://proxy.example:59898", "model", "", 0, capabilities, new ProxyPricing());

    private static async Task<string> RenderAsync(ProxyRow row)
    {
        ServiceCollection services = new();
        services.AddSingleton<IProxyHost>(new StubProxyHost(row));
        services.AddSingleton<NavigationManager>(_ => new StubNavigationManager());

        await using ServiceProvider provider = services.BuildServiceProvider();
        await using HtmlRenderer renderer = new(provider, NullLoggerFactory.Instance);

        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            HtmlRootComponent output = await renderer.RenderComponentAsync<ProxyServers>();
            await output.QuiescenceTask;

            return output.ToHtmlString();
        });
    }

    private sealed class StubProxyHost : IProxyHost
    {
        private readonly ProxyRow _row;

        public StubProxyHost(ProxyRow row) => _row = row;

        public Task<List<ProxyRow>> ListAsync() => Task.FromResult(new List<ProxyRow> { _row });
        public Task<ProxyDraft> DraftAsync(string id) => Task.FromResult((ProxyDraft)null);
        public Task<string> SaveAsync(ProxyDraft draft) => throw new NotSupportedException();
        public Task DeleteAsync(string id) => throw new NotSupportedException();
        public Task<ProbeResult> TestAsync(string url) => throw new NotSupportedException();
        public Task<List<ProxyModelRow>> ModelsAsync(string url) => throw new NotSupportedException();
    }

    private sealed class StubNavigationManager : NavigationManager
    {
        public StubNavigationManager() => Initialize("http://localhost/", "http://localhost/proxyservers");

        protected override void NavigateToCore(string uri, bool forceLoad) { }
    }
}
