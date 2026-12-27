using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ES.Central.Ui;
using ES.Central.Ui.Pages;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ES.Central.Ui.UnitTests;

/// <summary>
/// Card #32: an operator can ADD a connection that generates images, and the console RECOGNISES it.
///
/// Three things are asserted, because each was previously missing:
/// 1. the flag SURVIVES A SAVE — ProxyCapabilities round-trips through ToProto/FromProto for both the add and the
///    update path, so ticking the box is not erased by the very save that stored it (the Contextwindow trap);
/// 2. the offered-model list CAN tell an image model from a chat model — the capability answer must reach the page
///    instead of being dropped at the RemoteModelsReply mapping;
/// 3. the console RECOGNISES what it stored: the connection cards name the output answer (images / text-only /
///    unknown) instead of saying nothing, and the URL rule tells an image endpoint from a chat one.
///
/// ⚠️ The HTML renderer in this test project has no FindElements (see RoutineGroupToggleRenderTests), so a click
/// cannot be dispatched and the edit form — where the checkbox lives — cannot be opened in a render. Its two
/// behaviours that CAN be asserted here are the ones above; the form's own markup is covered by reading it.
/// </summary>
public sealed class LlmProxyImageRecognitionTests
{
    // --------------------------------------------------------- 1. the flag survives a draft round-trip

    [Fact]
    public void Ticking_generates_images_also_declares_output_like_the_legacy_page()
    {
        var draft = new ProxyDraft { IsNew = true };

        // The semantics copied from ES.Web.Central/Pages/LlmProxy.razor:1014 — saying "it emits images" IS an
        // answer about output, so storing the tick alone would print "output unknown" straight after.
        draft.Capabilities.GeneratesImages = true;
        draft.Capabilities.OutputDeclared = true;

        ES.Proto.LLM.Capabilities wire = ProxyCapabilitiesMapper.ToProto(draft.Capabilities);

        Assert.True(wire.GeneratesImages);
        Assert.True(wire.OutputDeclared);
    }

    [Fact]
    public void A_generates_images_connection_survives_to_proto_and_back_unchanged()
    {
        var declared = new ProxyCapabilities { OutputDeclared = true, GeneratesImages = true };

        // Both ServerProxyConnectionHost.SaveAsync paths (AddLLMConnectionRequest and UpdateLLMConnectionRequest)
        // map the SAME draft.Capabilities through the SAME mapper, so one trip covers add and update alike.
        ProxyCapabilities back = ProxyCapabilitiesMapper.FromProto(ProxyCapabilitiesMapper.ToProto(declared));

        Assert.True(back.GeneratesImages);
        Assert.True(back.OutputDeclared);

        // Edit then save again must be stable: a second trip cannot quietly clear what the first stored.
        ProxyCapabilities twice = ProxyCapabilitiesMapper.FromProto(ProxyCapabilitiesMapper.ToProto(back));

        Assert.True(twice.GeneratesImages);
        Assert.True(twice.OutputDeclared);
    }

    [Fact]
    public void Clearing_the_box_returns_output_to_unknown_and_never_to_text_only()
    {
        var caps = new ProxyCapabilities { OutputDeclared = true, GeneratesImages = true };

        caps.GeneratesImages = false;
        caps.OutputDeclared = false;   // clearing returns output to UNDETERMINED, which is not "text-only"

        ProxyCapabilities back = ProxyCapabilitiesMapper.FromProto(ProxyCapabilitiesMapper.ToProto(caps));

        Assert.False(back.GeneratesImages);
        Assert.False(back.OutputDeclared);
    }

    [Fact]
    public void An_undeclared_side_stays_undeclared_through_the_wire()
    {
        ProxyCapabilities back = ProxyCapabilitiesMapper.FromProto(new ES.Proto.LLM.Capabilities());

        Assert.False(back.Declared);
        Assert.False(back.OutputDeclared);
        Assert.False(back.GeneratesImages);
    }

    // ------------------------------------------- 2. the offered list keeps the capability answer

    [Fact]
    public void An_offered_image_model_is_distinguishable_from_an_offered_chat_model()
    {
        var image = new RemoteModelRow("flux-schnell", 0)
        {
            Capabilities = new ProxyCapabilities { Declared = true, OutputDeclared = true, GeneratesImages = true }
        };

        var chat = new RemoteModelRow("gpt-4o", 128_000)
        {
            Capabilities = new ProxyCapabilities { Declared = true, OutputDeclared = true }
        };

        Assert.Equal("flux-schnell", image.Id);
        Assert.Equal(128_000, chat.ContextWindow);
        Assert.True(image.GeneratesImages);
        Assert.False(chat.GeneratesImages);
        Assert.True(image.OutputIsDeclared);
    }

    [Fact]
    public void Silence_about_output_is_not_read_as_a_chat_answer()
    {
        // No capabilities message at all: the provider said nothing, so nothing may be concluded about it.
        var silent = new RemoteModelRow("some-model", 0);

        Assert.False(silent.GeneratesImages);
        Assert.False(silent.OutputIsDeclared);
    }

    [Fact]
    public void An_image_bit_without_an_output_declaration_is_not_treated_as_declared()
    {
        // proto3 cannot say "false" apart from "nobody said"; only the PAIR counts, as on card #28.
        var halfAnswered = new RemoteModelRow("model", 0)
        {
            Capabilities = new ProxyCapabilities { OutputDeclared = false, GeneratesImages = true }
        };

        Assert.False(halfAnswered.GeneratesImages);
    }

    [Fact]
    public void Two_positional_arguments_still_construct_a_row_for_existing_callers()
    {
        // The record's existing positional form must keep compiling for every caller already written.
        RemoteModelRow row = new("chat-model", 4096);

        Assert.Equal("chat-model", row.Id);
        Assert.Equal(4096, row.ContextWindow);
        Assert.Null(row.Capabilities);
    }

    // ----------------------------------------- 3. the console page recognises it as rendered markup

    [Fact]
    public async Task The_card_list_names_what_each_connection_emits_rather_than_staying_silent()
    {
        string html = await RenderPageAsync();

        // The card list renders without a click. Before this card it said NOTHING about output, so an added
        // "generates images" connection looked exactly like a chat one and the operator could not tell from here
        // whether the flag had reached the proxy. Three answers now appear, each on its own card.
        Assert.Contains("image-one", html);
        Assert.Contains("generates images", html);      // declared image generator
        Assert.Contains("chat-one", html);
        Assert.Contains("text-only output", html);      // provider answered, does not generate images
        Assert.Contains("silent-one", html);
        Assert.Contains("output unknown", html);        // nobody answered: unknown, NOT text-only
    }

    [Fact]
    public void The_url_rule_tells_an_image_endpoint_from_a_chat_one()
    {
        // (b) The hint's own predicate: an address plainly naming an image endpoint is called one, so the page can
        // say which shape belongs where instead of offering only the chat placeholder.
        Assert.True(ImageEndpointRule.IsImage("https://api.example.com/v1/images/generations"));
        Assert.True(ImageEndpointRule.IsImage("https://api.example.com/v1/images/edits"));
        Assert.True(ImageEndpointRule.IsImage("http://localhost:11434/api/images"));

        Assert.False(ImageEndpointRule.IsImage("https://api.example.com/v1/chat/completions"));
        Assert.False(ImageEndpointRule.IsImage(null));
    }

    private static async Task<string> RenderPageAsync()
    {
        ServiceCollection services = new();

        services.AddSingleton<IProxyConnectionHost>(new StubConnectionHost());
        services.AddSingleton<ICentralHost>(new StubCentralHost());
        services.AddSingleton<NavigationManager>(_ => new StubNavigationManager());

        await using ServiceProvider provider = services.BuildServiceProvider();
        await using HtmlRenderer renderer = new(provider, NullLoggerFactory.Instance);

        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            HtmlRootComponent output = await renderer.RenderComponentAsync<LLMProxy>();

            // LoadAsync fills the connection list after the first pass; settle before reading the markup.
            await output.QuiescenceTask;

            return output.ToHtmlString();
        });
    }

    /// <summary>The manager this page reads: one chat connection, plus an offered list with one image model.</summary>
    private sealed class StubConnectionHost : IProxyConnectionHost
    {
        /// <summary>An image connection, a plain chat one, and one the provider said nothing about.</summary>
        public Task<List<ProxyRow>> ListAsync() => Task.FromResult(new List<ProxyRow>
        {
            new ProxyRow("image-one", "https://img.example/v1/images/generations", "flux-schnell", "", 0,
                new ProxyCapabilities { Declared = true, OutputDeclared = true, GeneratesImages = true }, new ProxyPricing()),

            new ProxyRow("chat-one", "https://chat.example/v1/chat/completions", "gpt-4o", "", 128_000,
                new ProxyCapabilities { Declared = true, OutputDeclared = true }, new ProxyPricing()),

            new ProxyRow("silent-one", "https://quiet.example/v1/chat/completions", "some-model", "", 0,
                new ProxyCapabilities(), new ProxyPricing())
        });

        public Task<ProxyDraft> DraftAsync(string id) => throw new NotSupportedException();

        public Task<string> SaveAsync(ProxyDraft draft) => throw new NotSupportedException();

        public Task RemoveAsync(string id) => throw new NotSupportedException();

        /// <summary>What ServerProxyConnectionHost.RemoteModelsAsync maps the reply into — capabilities included.</summary>
        public Task<List<RemoteModelRow>> RemoteModelsAsync(string url, string apiKey) =>
            Task.FromResult(new List<RemoteModelRow>
            {
                new RemoteModelRow("gpt-4o", 128_000)
                {
                    Capabilities = new ProxyCapabilities { Declared = true, OutputDeclared = true }
                },
                new RemoteModelRow("flux-schnell", 0)
                {
                    Capabilities = new ProxyCapabilities { Declared = true, OutputDeclared = true, GeneratesImages = true }
                }
            });

        public Task<int> RefreshContextWindowAsync(string id) => throw new NotSupportedException();
    }

    /// <summary>
    /// The page's ServicePicker asks the host which proxies exist. Nothing is registered here, so it renders
    /// "add one"; the rest of the interface is unused by this page and throws rather than invent an answer.
    /// </summary>
    private sealed class StubCentralHost : ICentralHost
    {
        public IReadOnlyList<ConsoleService> Services(ServiceKind kind) => new List<ConsoleService>();

        public ConsoleService Active(ServiceKind kind) => null;

        public void Select(ServiceKind kind, string id) { }

        public void Add(ServiceKind kind, ConsoleService service) => throw new NotSupportedException();
        public void Remove(ServiceKind kind, string id) => throw new NotSupportedException();
        public void Save() => throw new NotSupportedException();
        public void Invalidate(ConsoleService service) => throw new NotSupportedException();
        public Task<ProbeResult> ProbeAsync(ServiceKind kind, ConsoleService service) => throw new NotSupportedException();
        public Task<SkillSecretsSummary> GetSkillSecretsSummaryAsync() => throw new NotSupportedException();
        public Task<FileListing> ListDirectoryAsync(string path) => throw new NotSupportedException();
        public Task<FileOpResult> UploadFileAsync(string path, byte[] content) => throw new NotSupportedException();
        public Task<FileOpResult> DeleteFileAsync(string path) => throw new NotSupportedException();
        public Task<ImageGenerationResult> GenerateImagesAsync(ImageGenerationRequest request) => throw new NotSupportedException();
        public IBoardHost OpenBoard() => throw new NotSupportedException();
        public Task<ConnectionLocality> DescribeConnectionAsync(string connectionId) => throw new NotSupportedException();
        public Task<List<SkillRow>> ListSkillsAsync() => throw new NotSupportedException();
        public Task<SkillDetail> GetSkillAsync(string id) => throw new NotSupportedException();
        public Task<SkillOpResult> UpdateSkillAsync(SkillDetail skill) => throw new NotSupportedException();
        public Task<SkillOpResult> DeleteSkillAsync(string id) => throw new NotSupportedException();
        public Task<SkillPackageView> InspectSkillPackageAsync(byte[] package) => throw new NotSupportedException();
        public Task<SkillOpResult> ImportSkillPackageAsync(byte[] package, string onConflict, string confirm) => throw new NotSupportedException();
        public Task<SkillConfigView> GetSkillConfigAsync(string skillId) => throw new NotSupportedException();
        public Task<SkillOpResult> SetSkillConfigAsync(string skillId, string key, string value) => throw new NotSupportedException();
        public Task<SkillOpResult> DeleteSkillConfigAsync(string skillId, string key) => throw new NotSupportedException();
        public Task<List<SessionRow>> ListSessionsAsync(string agentId, bool includeHidden, IEnumerable<string> tags) => throw new NotSupportedException();
        public Task<SessionDetail> GetSessionAsync(string id) => throw new NotSupportedException();
        public Task<SessionOpResult> DeleteSessionAsync(string id) => throw new NotSupportedException();
        public Task<SessionOpResult> DeleteSessionsByTagAsync(string tag) => throw new NotSupportedException();
        public Task<SessionOpResult> SetSessionTagsAsync(string sessionId, IEnumerable<string> tags) => throw new NotSupportedException();
        public Task<List<TagCountRow>> ListSessionTagsAsync() => throw new NotSupportedException();
        public Task<List<AgentRow>> ListAgentsAsync() => throw new NotSupportedException();
        public Task<AgentRow> GetAgentAsync(string agentId) => throw new NotSupportedException();
        public IAsyncEnumerable<RunUpdate> StartAgentAsync(string agentId, string prompt, IReadOnlyList<string> attachmentPaths, string threadId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<SessionOpResult> StopOperationAsync(string operationId) => throw new NotSupportedException();
        public BoardTokenStatus ReadBoardToken(string secret) => throw new NotSupportedException();
        public BoardTokenStatus SaveBoardToken(string secret, string token) => throw new NotSupportedException();
        public BoardTokenStatus ClearBoardToken(string secret) => throw new NotSupportedException();
    }

    private sealed class StubNavigationManager : NavigationManager
    {
        public StubNavigationManager() => Initialize("http://localhost/", "http://localhost/llmproxy");

        protected override void NavigateToCore(string uri, bool forceLoad) { }
    }
}
