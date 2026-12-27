using ES.Proto.Agents;
using ES.Proto.Chat;
using ES.Proto.LLM;
using Fe.LLM.Shared.Interfaces;
using Fe.Proto.Config;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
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
        public const string GENERATED_IMAGES_DIR = "generated-images";

        /// <summary>
        /// The refusal said when neither configuration place names an image connection. Both places are
        /// named deliberately: this is an operator configuration omission, not a provider failure.
        /// </summary>
        public const string NO_CONNECTION_REFUSAL =
            "Image generation is not configured. Set the agent's image connection field on the agent page, "
            + "or set AGENTIMAGEFALLBACK on the Engine page; the agent's chat connection is never used.";

        /// <summary>
        /// What a generate_image call produced, STRUCTURALLY, so the run loop can decide what to do with the files
        /// without re-parsing the human-readable <see cref="Output"/> text it already returns to the model.
        ///
        /// ⚠️ Paths only, never bytes. The parts built from these travel as REFERENCES too (path, mime), and the
        /// engine resolves them into bytes for exactly one call at a time — see EngineAttachments.TryResolve — so
        /// a conversation holds references and not megabytes.
        /// </summary>
        internal sealed class ImageRunResult
        {
            /// <summary>The text returned to the model: one line per image, metadata and paths, no bytes.</summary>
            public string Output { get; set; }

            /// <summary>True when every requested image was written; partial success leaves some off this list.</summary>
            public bool Success { get; set; }

            /// <summary>Every image that exists on disk now, in order — the ones worth showing the agent.</summary>
            public List<string> ProducedPaths { get; } = new List<string>();

            /// <summary>The same files with metadata captured by the writer, for a direct console caller.</summary>
            public List<ImageFileResult> ProducedImages { get; } = new List<ImageFileResult>();
        }

        /// <summary>A generated file REFERENCE. The bytes stay on disk and are never added to this result.</summary>
        internal sealed class ImageFileResult
        {
            public string Path { get; set; }
            public string Mime { get; set; }
            public int Bytes { get; set; }
            public string RevisedPrompt { get; set; }
        }

        /// <summary>The direct console call's outcome, including which configured id the engine resolved.</summary>
        internal sealed class DirectImageResult
        {
            public ImageRunResult Run { get; set; } = new ImageRunResult();
            public string ConnectionId { get; set; }
            public string FallbackConnectionId { get; set; }
        }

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
                                  + "by configuration and cannot be named here. Each image is written into the fixed "
                                  + "generated-images directory under the engine's terminal roots, and its absolute path, "
                                  + "mime and byte count are returned; image bytes are never returned.",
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

        /// <summary>
        /// Generate for a person rather than an agent tool call. The caller supplies no directory and no URL:
        /// a blank id uses the engine fallback, an explicit id is resolved through the same two namespaces,
        /// and RunResult owns the fixed destination and every write rule. Input validation happens first so
        /// the established size/count refusals do not depend on whether a connection happens to be configured.
        /// </summary>
        internal static DirectImageResult RunDirect(string requestedConnectionId, string engineFallback,
            Configuration inputs, ProxyCatalog catalog, string directory = null,
            Func<LLMConnection, string, ILLMProxyClient> clientFactory = null)
        {
            DirectImageResult result = new DirectImageResult()
            {
                FallbackConnectionId = (engineFallback ?? string.Empty).Trim()
            };

            if (!TryParseInputs(inputs, out string _, out string _, out int _, out string refusal))
            {
                result.Run.Output = refusal;
                return result;
            }

            // A direct call has no agent whose own image id could take precedence. Supplying an empty agent
            // keeps this on the ONE resolver rather than weakening it with a second, console-only rule.
            string configured = string.IsNullOrWhiteSpace(requestedConnectionId)
                ? string.Empty
                : requestedConnectionId.Trim();
            Agent selector = new Agent { ImageProxyConnectionId = configured };

            if (!TryResolveClient(selector, engineFallback, catalog, out ILLMProxyClient client,
                    out string connectionId, out refusal, clientFactory))
            {
                result.Run.Output = refusal;
                return result;
            }

            result.ConnectionId = connectionId;
            result.Run = RunResult(client, connectionId, inputs, directory);
            return result;
        }

        /// <summary>Call the already-resolved image client, which is distinct from the agent's chat proxy.</summary>
        public static bool Run(ILLMProxyClient imageClient, string connectionId, Configuration inputs, out string output)
        {
            ImageRunResult result = RunResult(imageClient, connectionId, inputs);
            output = result.Output;

            return result.Success;
        }

        /// <summary>
        /// The same call, returning what it produced STRUCTURALLY as well as the text. This is what the run loop
        /// calls: it needs the paths to show the agent what it made, and re-parsing the report above would mean
        /// parsing our own prose for data we already had in hand.
        /// </summary>
        internal static ImageRunResult RunResult(ILLMProxyClient imageClient, string connectionId, Configuration inputs)
        {
            return RunResult(imageClient, connectionId, inputs, null);
        }

        /// <summary>
        /// Run with an injectable directory for tests. A null directory is the production choice: the ONE fixed
        /// generated-images directory under the first terminal root, never a path supplied by the model.
        /// </summary>
        internal static ImageRunResult RunResult(ILLMProxyClient imageClient, string connectionId, Configuration inputs,
            string directory)
        {
            ImageRunResult result = new ImageRunResult();

            if (!TryParseInputs(inputs, out string prompt, out string size, out int count, out string refusal))
            {
                result.Output = refusal;
                result.Success = false;

                return result;
            }

            if (imageClient == null || string.IsNullOrWhiteSpace(connectionId))
            {
                result.Output = NO_CONNECTION_REFUSAL;
                result.Success = false;

                return result;
            }

            string requestedDirectory = directory;

            if (requestedDirectory == null)
            {
                List<string> roots = EngineTerminal.Roots();

                if (roots.Count == 0)
                {
                    result.Output = "Cannot write generated images because no terminal roots are available. "
                                    + "Set TERMINALROOTS to at least one existing directory, or restore the default roots.";
                    result.Success = false;

                    return result;
                }

                requestedDirectory = Path.Combine(roots[0], GENERATED_IMAGES_DIR);
            }

            if (!ResolveDirectory(requestedDirectory, out string resolvedDirectory, out refusal))
            {
                result.Output = refusal;
                result.Success = false;

                return result;
            }

            // Refuse an unusable destination BEFORE spending a provider generation on bytes we cannot keep.
            GenerateImageReply reply = imageClient.GenerateImage(prompt, size, count, connectionId);

            if (reply?.Status == null || !reply.Status.Success)
            {
                result.Output = "Image generation failed"
                    + (reply?.Status == null || reply.Status.Messages.Count == 0
                        ? "."
                        : ": " + string.Join("; ", reply.Status.Messages));
                result.Success = false;

                return result;
            }

            return WriteImages(reply, resolvedDirectory);
        }

        /// <summary>
        /// Resolve the destination through the same root policy as the file tools and shell. This follows the
        /// one-file policy reasoned about in EngineAttachments.cs:18-29: generated files use the door that
        /// already exists rather than introducing a second path policy.
        /// </summary>
        internal static bool ResolveDirectory(string requested, out string resolved, out string error)
        {
            return EngineTerminal.TryResolveWithinRoots(requested, out resolved, out error);
        }

        /// <summary>Kept so the boolean/text contract existing callers use is unchanged.</summary>
        internal static bool WriteImages(GenerateImageReply reply, string directory, out string output)
        {
            ImageRunResult result = WriteImages(reply, directory, DateTime.UtcNow);
            output = result.Output;

            return result.Success;
        }

        /// <summary>Write provider images without returning their bytes through the truncated tool message.</summary>
        internal static ImageRunResult WriteImages(GenerateImageReply reply, string directory)
        {
            return WriteImages(reply, directory, DateTime.UtcNow);
        }

        /// <summary>The writer proper: returns the written paths as well as the report text.</summary>
        internal static ImageRunResult WriteImages(GenerateImageReply reply, string directory, DateTime utcNow)
        {
            ImageRunResult result = new ImageRunResult();

            if (reply == null || reply.Images == null || reply.Images.Count == 0)
            {
                result.Output = "The image provider reported success but returned no images.";
                result.Success = false;

                return result;
            }

            try
            {
                if (!Directory.Exists(directory))
                    Directory.CreateDirectory(directory);
            }
            catch (Exception exc)
            {
                result.Output = $"Could not create the generated-images directory [{directory}]: {exc.Message}";
                result.Success = false;

                return result;
            }

            List<string> report = new List<string>();
            string timestamp = utcNow.ToUniversalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);

            // Partial failure is explicit: files already written remain on disk and their paths stay in the
            // report, while any refused or unwritable image makes the whole call return false. Nothing paid for
            // is silently skipped or deleted because a later image was bad.
            for (int index = 0; index < reply.Images.Count; index++)
            {
                int number = index + 1;
                GeneratedImage image = reply.Images[index];
                byte[] bytes = image?.Data?.ToByteArray();

                if (bytes == null || bytes.Length == 0)
                {
                    report.Add($"Image {number}: the provider returned no image bytes; no file was written.");
                    continue;
                }

                string mime = EngineAttachments.SniffMime(bytes);
                string extension = ImageExtension(mime);

                // CanSend also permits application/pdf for INBOUND attachments. A generated file must be an
                // image a model can be shown, so require both CanSend and the image-only extension mapping.
                if (extension == null || !EngineAttachments.CanSend(mime))
                {
                    string found = string.IsNullOrEmpty(mime) ? "unknown mime" : mime;
                    report.Add($"Image {number}: refused because the bytes sniffed as {found}, not an image "
                               + "a model can be shown; no file was written.");
                    continue;
                }

                try
                {
                    // Owner's size decision: a GENERATED image is written BYTE-FOR-BYTE as the provider sent it.
                    // EngineAttachments.DEFAULT_IMAGE_MAX_BYTES / ESEngineImpl.ImageMaxBytesSetting and
                    // tools/resize_image.py exist for INBOUND attachments that must fit a token/byte budget.
                    // There is no outbound budget to meet; re-encoding would change the paid-for artefact.
                    // Do not call the resize helper here or make this write conditional on that setting.
                    string path = WriteNewFile(directory, timestamp, number, extension, bytes);
                    report.Add($"Image {number}: {path} ({mime}, {bytes.Length} bytes)");

                    // Structural, beside the prose above: the agent gets paths, and a direct console caller
                    // gets the same metadata captured HERE rather than sniffing or parsing the report again.
                    result.ProducedPaths.Add(path);
                    result.ProducedImages.Add(new ImageFileResult()
                    {
                        Path = path,
                        Mime = mime,
                        Bytes = bytes.Length,
                        RevisedPrompt = image.Revisedprompt
                    });

                    if (!string.IsNullOrWhiteSpace(image.Revisedprompt))
                        report.Add($"Image {number} revised prompt: {image.Revisedprompt.Trim()}");
                }
                catch (Exception exc)
                {
                    report.Add($"Image {number}: could not write the generated image: {exc.Message}");
                }
            }

            // Paths and metadata only: image bytes, including their base64 representation, never enter this string.
            result.Output = string.Join(Environment.NewLine, report);

            // THIS is where Success is decided, and it is derived from the produced count, never accumulated in
            // the loop: success means every requested image was written. So a partial write reads false while
            // the files that did land stay in ProducedPaths and in the report above (they are on disk, and the
            // report says where) — false here never means nothing was produced.
            result.Success = result.ProducedPaths.Count == reply.Images.Count;

            return result;
        }

        /// <summary>
        /// One image REFERENCE per produced file — type "image", path, and the mime its extension implies — and
        /// nothing else. The bytes are deliberately absent: a part is resolved into bytes for exactly ONE call,
        /// immediately before it (<see cref="EngineAttachments.TryResolve"/>) and cleared straight after, so a
        /// conversation may hold every picture it ever made without holding megabytes. TryResolve OVERWRITES the
        /// mime and fills size/sha256 from the bytes it reads, so the hint below cannot travel if it is wrong.
        ///
        /// ⚠️ No new part type: "image" already exists on the contract and is already handled both by
        /// <see cref="EngineAttachments.PartType"/> and by WireFormat's wire builder.
        /// </summary>
        internal static List<ContentPart> BuildParts(List<string> paths)
        {
            List<ContentPart> parts = new List<ContentPart>();

            foreach (string path in paths ?? new List<string>())
            {
                if (string.IsNullOrWhiteSpace(path))
                    continue;

                string mime = MimeForExtension(Path.GetExtension(path));

                parts.Add(new ContentPart()
                {
                    Type = "image",
                    Path = path,
                    Mime = string.IsNullOrEmpty(mime) ? "application/octet-stream" : mime
                });
            }

            return parts;
        }

        private static string MimeForExtension(string extension)
        {
            switch ((extension ?? string.Empty).ToLowerInvariant())
            {
                case ".png": return "image/png";
                case ".jpg":
                case ".jpeg": return "image/jpeg";
                case ".gif": return "image/gif";
                case ".bmp": return "image/bmp";
                case ".webp": return "image/webp";
                default: return string.Empty;
            }
        }


        private static string ImageExtension(string mime)
        {
            switch (mime)
            {
                case "image/png": return ".png";
                case "image/jpeg": return ".jpg";
                case "image/gif": return ".gif";
                case "image/bmp": return ".bmp";
                case "image/webp": return ".webp";
                default: return null;
            }
        }

        /// <summary>
        /// Use a timestamp-first, sortable name and CreateNew so a same-second call can never overwrite an
        /// existing image. Collisions receive a deterministic numeric suffix, starting with -2.
        /// </summary>
        private static string WriteNewFile(string directory, string timestamp, int number,
            string extension, byte[] bytes)
        {
            for (int attempt = 0; ; attempt++)
            {
                string suffix = attempt == 0 ? string.Empty : "-" + (attempt + 1).ToString(CultureInfo.InvariantCulture);
                string path = Path.Combine(directory,
                    $"generated-{timestamp}-{number}{suffix}{extension}");

                try
                {
                    using (FileStream stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        stream.Write(bytes, 0, bytes.Length);

                    return Path.GetFullPath(path);
                }
                catch (IOException) when (File.Exists(path))
                {
                    // The name lost a race or an earlier call used this second; try the next deterministic name.
                }
            }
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
