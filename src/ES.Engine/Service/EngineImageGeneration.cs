using ES.Proto.Agents;
using ES.Proto.LLM;
using Fe.LLM.Shared.Interfaces;
using Fe.Proto.Config;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ES.Engine.Service
{
    /// <summary>
    /// The engine-local <c>generate_image</c> tool. The model supplies only a prompt and options; the
    /// connection comes from the agent or the engine setting, never from a tool argument or the chat chain.
    /// </summary>
    internal static class EngineImageGeneration
    {
        public const string TOOL_NAME = "generate_image";
        public const string PROMPT_PARAM = "prompt";
        public const string SIZE_PARAM = "size";
        public const string COUNT_PARAM = "n";

        public const int MIN_IMAGES = 1;
        public const int MAX_IMAGES = 10;
        public const int MAX_DIMENSION = 8192;

        /// <summary>
        /// The refusal said when neither configuration place names an image connection. Both places are
        /// named deliberately: this is an operator configuration omission, not a provider failure.
        /// </summary>
        public const string NO_CONNECTION_REFUSAL =
            "Image generation is not configured. Set the agent's image connection field on the agent page, "
            + "or set AGENTIMAGEFALLBACK on the Engine page; the agent's chat connection is never used.";

        private static readonly Regex SIZE_PATTERN =
            new Regex(@"^(?<width>[0-9]+)[xX](?<height>[0-9]+)$", RegexOptions.Compiled);

        /// <summary>The always-built table entry, below the skill-only block in LocalToolBindings.</summary>
        public static AgentWorkerThread.ToolBinding Binding()
        {
            return new AgentWorkerThread.ToolBinding()
            {
                McpId = AgentWorkerThread.LOCAL_TOOL_HOST,
                Tool = new Tool()
                {
                    Id = TOOL_NAME,
                    Name = TOOL_NAME,
                    Description = "Generate one or more images through the image connection assigned to this agent, "
                                  + "or the engine's image fallback when the agent has none. The connection is chosen "
                                  + "by configuration and cannot be named here. Returns a summary, not image bytes.",
                    Inputs = new Configuration()
                    {
                        Pairs =
                        {
                            new ConfigPair() { Key = PROMPT_PARAM, Value = "the natural-language description of the image to generate" },
                            new ConfigPair() { Key = SIZE_PARAM, Value = "optional image size as WIDTHxHEIGHT, with each dimension from 1 to 8192 pixels (for example 1024x1024); blank uses the provider default" },
                            new ConfigPair() { Key = COUNT_PARAM, Value = "optional number of images, a whole number from 1 to 10 (default 1)" }
                        }
                    }
                }
            };
        }

        /// <summary>
        /// Resolve the configured connection id at call time. There are TWO id namespaces: the agent stores
        /// the connection id ON a proxy (normally a GUID), while llmproxys.json catalogues the proxy SERVICES.
        /// Resolve each service through ProxyClients so its URL remains catalogue-owned, then ask that service
        /// whether it has the configured connection. No URL or service id is accepted from the model.
        /// </summary>
        public static bool TryResolveClient(Agent agent, string engineFallback, ProxyCatalog catalog,
            out ILLMProxyClient client, out string connectionId, out string refusal,
            Func<LLMConnection, string, ILLMProxyClient> clientFactory = null)
        {
            client = null;
            connectionId = null;
            refusal = null;

            string configured = !string.IsNullOrWhiteSpace(agent?.ImageProxyConnectionId)
                ? agent.ImageProxyConnectionId.Trim()
                : (engineFallback ?? string.Empty).Trim();

            if (configured.Length == 0)
            {
                refusal = NO_CONNECTION_REFUSAL;
                return false;
            }

            clientFactory = clientFactory ?? ProxyClients.ForResolved;

            foreach (LLMConnection catalogEntry in catalog?.List() ?? new List<LLMConnection>())
            {
                LLMProxyConnection selected = new LLMProxyConnection() { Id = catalogEntry.Id };
                LLMConnection resolved = ProxyClients.Resolve(selected, catalog);
                ILLMProxyClient candidate = clientFactory(resolved, selected.Tag);

                if (candidate == null)
                    continue;

                // GetLLMConnection is the proxy's own authority for this second id namespace. A null means
                // this service does not have it (or could not answer), so try the next catalogued service.
                if (candidate.GetLLMConnection(configured) == null)
                    continue;

                client = candidate;
                connectionId = configured;
                return true;
            }

            refusal = $"Image connection '{configured}' was configured, but this engine does not have that connection. "
                      + "Choose an existing connection on the agent page or in AGENTIMAGEFALLBACK on the Engine page.";
            return false;
        }

        /// <summary>Read and validate the flat string inputs before any proxy call is made.</summary>
        public static bool TryParseInputs(Configuration inputs, out string prompt, out string size, out int count,
            out string refusal)
        {
            prompt = Input(inputs, PROMPT_PARAM)?.Trim();
            size = Input(inputs, SIZE_PARAM)?.Trim() ?? string.Empty;
            string countText = Input(inputs, COUNT_PARAM)?.Trim();
            count = 1;
            refusal = null;

            if (string.IsNullOrWhiteSpace(prompt))
            {
                refusal = "The prompt is required. Describe the image to generate in the prompt input.";
                return false;
            }

            if (size.Length > 0 && !ValidSize(size))
            {
                refusal = $"Invalid size '{size}'. Use WIDTHxHEIGHT with whole-number dimensions from 1 to {MAX_DIMENSION} pixels, for example 1024x1024; leave size blank for the provider default.";
                return false;
            }

            if (!string.IsNullOrWhiteSpace(countText)
                && (!int.TryParse(countText, NumberStyles.None, CultureInfo.InvariantCulture, out count)
                    || count < MIN_IMAGES || count > MAX_IMAGES))
            {
                refusal = $"Invalid n '{countText}'. Use a whole number from {MIN_IMAGES} to {MAX_IMAGES}; leave n blank to generate 1 image.";
                return false;
            }

            return true;
        }

        /// <summary>Call the already-resolved image client, which is distinct from the agent's chat proxy.</summary>
        public static bool Run(ILLMProxyClient imageClient, string connectionId, Configuration inputs, out string output)
        {
            output = string.Empty;

            if (!TryParseInputs(inputs, out string prompt, out string size, out int count, out string refusal))
            {
                output = refusal;
                return false;
            }

            if (imageClient == null || string.IsNullOrWhiteSpace(connectionId))
            {
                output = NO_CONNECTION_REFUSAL;
                return false;
            }

            GenerateImageReply reply = imageClient.GenerateImage(prompt, size, count, connectionId);

            if (reply?.Status == null || !reply.Status.Success)
            {
                output = "Image generation failed"
                    + (reply?.Status == null || reply.Status.Messages.Count == 0
                        ? "."
                        : ": " + string.Join("; ", reply.Status.Messages));
                return false;
            }

            return Summarize(reply, out output);
        }

        /// <summary>
        /// Return only an honest summary: image count, byte count and revised prompts. Persisting the image
        /// bytes to a file and returning its path is card #30; this focused seam is where that work belongs.
        /// </summary>
        public static bool Summarize(GenerateImageReply reply, out string output)
        {
            output = string.Empty;

            if (reply == null || reply.Images == null || reply.Images.Count == 0)
            {
                output = "The image provider reported success but returned no images.";
                return false;
            }

            long bytes = 0;
            StringBuilder revised = new StringBuilder();

            for (int index = 0; index < reply.Images.Count; index++)
            {
                GeneratedImage image = reply.Images[index];

                if (image == null)
                    continue;

                bytes += image.Data?.Length ?? 0;

                if (!string.IsNullOrWhiteSpace(image.Revisedprompt))
                    revised.AppendLine($"Image {index + 1} revised prompt: {image.Revisedprompt.Trim()}");
            }

            // Card #30 writes these bytes under the engine roots and returns the path instead of this summary.
            output = $"Generated {reply.Images.Count} image(s), {bytes} bytes in total."
                + (revised.Length == 0 ? string.Empty : Environment.NewLine + revised.ToString().TrimEnd());
            return true;
        }

        private static bool ValidSize(string size)
        {
            Match match = SIZE_PATTERN.Match(size);

            if (!match.Success)
                return false;

            return Dimension(match.Groups["width"].Value) && Dimension(match.Groups["height"].Value);
        }

        private static bool Dimension(string value)
        {
            return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int dimension)
                && dimension >= 1 && dimension <= MAX_DIMENSION;
        }

        private static string Input(Configuration inputs, string key)
        {
            if (inputs?.Pairs == null)
                return null;

            foreach (ConfigPair pair in inputs.Pairs)
            {
                if (pair != null && string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                    return pair.Value;
            }

            return null;
        }
    }
}
