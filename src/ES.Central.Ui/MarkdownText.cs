using Markdig;
using System;
using System.Text.RegularExpressions;

namespace ES.Central.Ui
{
    /// <summary>
    /// Markdown for the places a MODEL wrote the words, and nothing else.
    ///
    /// ⚠️ WHY THIS IS NOT JUST `Markdig.ToHtml`. Agent output is not trusted input: a model can quote a repo
    /// file, a web page, or a tool result verbatim, so anything it writes is a channel for HTML and script into
    /// the owner's console. The pipeline therefore runs with **raw HTML disabled** (Markdig escapes it rather
    /// than passing it through), and the rendered result gets a second pass that drops `javascript:` and `data:`
    /// link targets, which markdown's own link syntax would otherwise carry through untouched.
    ///
    /// ⚠️ AND WHY IT IS MARKDOWN AT ALL. A model's answer is prose with structure — lists, code, tables, bold —
    /// and the log is where the owner reads it. Rendering it as one more monospace line is what made a finished
    /// answer look like a log entry.
    /// </summary>
    public static class MarkdownText
    {
        static readonly Lazy<MarkdownPipeline> Pipeline = new Lazy<MarkdownPipeline>(() =>
            new MarkdownPipelineBuilder()
                .DisableHtml()
                .UseEmphasisExtras()
                .UsePipeTables()
                .UseAutoLinks()
                .Build());

        /// <summary>
        /// The same pipeline without the extras. ⚠️ A static field that throws while initialising poisons the
        /// whole type, so every render silently took the fallback below and the page showed raw markdown — which
        /// is exactly what happened to a table. Each call therefore builds what it needs and degrades to this
        /// plainer pipeline rather than to nothing.
        /// </summary>
        static MarkdownPipeline PlainPipeline()
        {
            return new MarkdownPipelineBuilder().DisableHtml().UsePipeTables().Build();
        }

        static readonly Regex DangerousHref = new Regex(
            @"(href|src)\s*=\s*""\s*(javascript|data|vbscript)\s*:[^""]*""",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>Render markdown to HTML that is safe to put on the page. Never throws.</summary>
        public static string ToHtml(string markdown)
        {
            if (string.IsNullOrWhiteSpace(markdown))
                return string.Empty;

            try
            {
                string html;

                try
                {
                    html = Markdown.ToHtml(markdown, Pipeline.Value);
                }
                catch
                {
                    // ⚠️ The rich pipeline can fail on an input (or on initialising), and a static field that
                    // throws would take every render with it — the page then shows raw markdown, which is exactly
                    // how a table arrived as a row of pipes. The plainer pipeline still renders tables and lists.
                    html = Markdown.ToHtml(markdown, PlainPipeline());
                }

                return DangerousHref.Replace(html, "$1=\"#\"");
            }
            catch
            {
                // A renderer that throws must not take the log down with it: fall back to the raw text, escaped,
                // so the reader still sees what the model said.
                return "<pre class=\"md-raw\">" + System.Net.WebUtility.HtmlEncode(markdown) + "</pre>";
            }
        }

        /// <summary>
        /// A one-line preview for a collapsed model message: the first line that carries words, trimmed, with the
        /// marker the owner asked for so it is obvious there is more behind it.
        /// </summary>
        public static string Preview(string text, int limit = 140)
        {
            if (string.IsNullOrWhiteSpace(text))
                return string.Empty;

            string flat = Regex.Replace(text, @"\s+", " ").Trim();

            // Markdown syntax reads as noise in a one-line preview.
            flat = Regex.Replace(flat, @"[*_`#>]+", string.Empty).Trim();

            if (flat.Length <= limit)
                return flat;

            return flat.Substring(0, limit).TrimEnd() + "…";
        }
    }
}