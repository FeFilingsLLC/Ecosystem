using System.Collections.Generic;
using System.Threading.Tasks;
using ES.Central.Ui;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ES.Central.Ui.UnitTests;

/// <summary>
/// Prompt entry must be a textarea that preserves newlines (issue #24), not a one-line input.
/// </summary>
public sealed class PromptBoxTests
{
    [Fact]
    public async Task Prompt_box_renders_a_textarea_with_the_multiline_value()
    {
        await using ServiceProvider services = new ServiceCollection().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, NullLoggerFactory.Instance);

        string html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            HtmlRootComponent output = await renderer.RenderComponentAsync<PromptBox>(
                ParameterView.FromDictionary(new Dictionary<string, object>
                {
                    ["Value"] = "first line\nsecond line",
                    ["Placeholder"] = "What should the agent do?",
                    ["Rows"] = 4,
                }));

            await output.QuiescenceTask;

            return output.ToHtmlString();
        });

        Assert.Contains("<textarea", html);
        Assert.Contains("rows=\"4\"", html);
        Assert.Contains("first line&#xA;second line", html);
        Assert.DoesNotContain("<input", html);
    }
}
