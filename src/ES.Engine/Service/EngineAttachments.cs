using ES.Proto.Chat;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace ES.Engine.Service
{
    /// <summary>
    /// Turning a file into something a model can be shown.
    ///
    /// The owner's design (Option A, `plans/START_HERE_engine_multimodal_plan.md`): the CONTRACT carries a
    /// reference — path, mime, size, sha256 — and the bytes are resolved here, in the engine, immediately
    /// before a call. Three consequences, all deliberate:
    ///
    ///   * **One file policy.** A resolved path goes through the same root resolution as the shell and the
    ///     file tools (<see cref="EngineTerminal.TryResolveWithinRoots"/>), so the door an attachment comes
    ///     through is the door that already exists and is already reasoned about.
    ///   * **Sessions stay small.** A stored conversation holds the reference, never the bytes, so a thread
    ///     with ten images does not become a hundred megabytes in a record a console drags to a browser.
    ///   * **Nothing is re-read if it has not changed.** The sha256 lets a later reader notice that a file
    ///     moved on since a thread was written, rather than silently sending something else.
    ///
    /// ⚠️ Everything here FAILS LOUDLY. An attachment that cannot be resolved is a caller's decision that
    /// has to reach a person: a model that answers without the document it was given produces a confident
    /// wrong answer, which is the worst available outcome.
    /// </summary>
    internal static class EngineAttachments
    {
        #region Constants

        /// <summary>Owner's rule: an image is shrunk so its FILE SIZE fits. A megabyte is generous for a screenshot and cheap in tokens (~1m px ≈ 1k).</summary>
        public const int DEFAULT_IMAGE_MAX_BYTES = 1048576;

        /// <summary>
        /// A hard ceiling on any attachment, before resizing.
        ///
        /// Not a policy — a guard. This would be read into the engine's own memory and then base64'd onto a
        /// gRPC call, so a multi-gigabyte file is not a large attachment, it is a way to kill the service.
        /// </summary>
        public const long HARD_MAX_BYTES = 40 * 1024 * 1024;

        /// <summary>How long the resize helper may take before the engine gives up on it.</summary>
        const int RESIZE_TIMEOUT_SECONDS = 120;

        /// <summary>The helper, deployed beside the service.</summary>
        const string RESIZE_SCRIPT = "tools/resize_image.py";

        #endregion

        #region Locality — whether attaching a file leaves the estate

        /// <summary>
        /// Whether a connection's endpoint is on this network, which is what decides whether attaching a
        /// file needs a warning (owner's decision: warn by connection type; a locally hosted model gets none).
        ///
        /// ⚠️ **The rule lives in <see cref="ES.Proto.EndpointLocality"/>, and this only delegates.** The
        /// console shows the same warning and cannot reference this assembly, so the classifier had to move
        /// to `ES.Proto` — the one assembly the engine, the proxy and the console all reference. Do not
        /// re-implement it here or anywhere else: a security-relevant rule with two homes drifts, and the
        /// copy that drifts is the one that lets a file leave the estate without a warning.
        /// </summary>
        internal static bool IsLocalEndpoint(string url) => ES.Proto.EndpointLocality.IsLocalEndpoint(url);

        #endregion

        #region What a file is

        /// <summary>
        /// The type taken from the BYTES, and never from the name.
        ///
        /// A `.png` that is really a PDF is exactly the case an extension check gets wrong, and this is the
        /// boundary where being wrong means handing a model something it will refuse — or worse, accepting
        /// as an image a file that is not one.
        /// </summary>
        internal static string SniffMime(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 4)
                return string.Empty;

            if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
                return "image/png";

            if (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
                return "image/jpeg";

            if (bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46)
                return "image/gif";

            if (bytes[0] == 0x42 && bytes[1] == 0x4D)
                return "image/bmp";

            if (bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46)
                return "image/webp";

            if (bytes[0] == 0x25 && bytes[1] == 0x50 && bytes[2] == 0x44 && bytes[3] == 0x46)
                return "application/pdf";

            return string.Empty;
        }

        /// <summary>Whether a sniffed type is one a model can be shown today.</summary>
        internal static bool CanSend(string mime) =>
            mime == "image/png" || mime == "image/jpeg" || mime == "image/gif"
            || mime == "image/bmp" || mime == "image/webp" || mime == "application/pdf";

        /// <summary>The part type a sniffed mime maps to on the contract.</summary>
        internal static string PartType(string mime) =>
            mime == "application/pdf" ? "document" : "image";

        #endregion

        #region Resolving a reference into bytes

        /// <summary>
        /// Read one part's bytes from its reference and fill the part in.
        ///
        /// Returns false with a reason the caller must show — the person attached this file and is owed the
        /// sentence saying why it will not travel.
        /// </summary>
        internal static bool TryResolve(ContentPart part, int imageMaxBytes, out string error)
        {
            error = null;

            if (part == null)
            {
                error = "an attachment part was empty";

                return false;
            }

            if (string.IsNullOrWhiteSpace(part.Path))
            {
                error = "an attachment part named no file, so there is nothing to send";

                return false;
            }

            if (!EngineTerminal.TryResolveWithinRoots(part.Path, out string resolved, out string pathError))
            {
                error = $"attachment [{part.Path}] is outside the roots this engine may read — {pathError}";

                return false;
            }

            if (!File.Exists(resolved))
            {
                error = $"attachment [{part.Path}] is no longer there. It may have been moved or pruned "
                        + "since this thread was written.";

                return false;
            }

            try
            {
                long length = new FileInfo(resolved).Length;

                if (length > HARD_MAX_BYTES)
                {
                    error = $"attachment [{part.Path}] is {length / 1024 / 1024} MB, over the "
                            + $"{HARD_MAX_BYTES / 1024 / 1024} MB ceiling for anything this engine will read.";

                    return false;
                }

                byte[] bytes = File.ReadAllBytes(resolved);
                string mime = SniffMime(bytes);

                if (!CanSend(mime))
                {
                    error = mime.Length == 0
                        ? $"attachment [{part.Path}] is not a file type this engine can show a model "
                          + "(images and PDFs for now)."
                        : $"attachment [{part.Path}] is {mime}, which is not a type this engine can show a "
                          + "model yet (images and PDFs for now).";

                    return false;
                }

                // An image over the budget is shrunk to fit, keeping its aspect ratio (owner's rule: a
                // maximum FILE SIZE, not a pixel cap).
                if (mime.StartsWith("image/") && bytes.Length > imageMaxBytes)
                {
                    if (!TryShrinkToFit(resolved, imageMaxBytes, out byte[] shrunken, out string shrunkenMime,
                                        out string resizeError))
                    {
                        error = $"attachment [{part.Path}] is {bytes.Length / 1024} KB, over the "
                                + $"{imageMaxBytes / 1024} KB image budget, and it could not be shrunk: "
                                + resizeError;

                        return false;
                    }

                    bytes = shrunken;
                    mime = shrunkenMime;
                }

                part.Path = resolved;
                part.Mime = mime;
                part.Size = bytes.Length;
                // ⚠️ netstandard2.0 has neither SHA256.HashData nor Convert.ToHexString (both are .NET 5+),
                // and this library targets netstandard2.0 so the console and the Windows host can share it.
                using (SHA256 sha = SHA256.Create())
                {
                    part.Sha256 = BitConverter.ToString(sha.ComputeHash(bytes))
                                             .Replace("-", string.Empty)
                                             .ToLowerInvariant();
                }
                part.Type = PartType(mime);
                part.Content = Google.Protobuf.ByteString.CopyFrom(bytes);

                return true;
            }
            catch (Exception exc)
            {
                error = $"attachment [{part.Path}] could not be read: {exc.Message}";

                return false;
            }
        }

        /// <summary>
        /// Fill in every reference in a history, in place. Returns the failures, so a caller can refuse the
        /// call rather than send a model a message that is missing the file it mentions.
        /// </summary>
        internal static List<string> ResolveAll(ChatHistory history, int imageMaxBytes)
        {
            List<string> errors = new List<string>();

            if (history == null || history.Messages == null)
                return errors;

            foreach (ChatMessage message in history.Messages)
            {
                if (message.Parts == null)
                    continue;

                foreach (ContentPart part in message.Parts)
                {
                    // A part that already carries its bytes has been resolved once for this call; a part with
                    // only text is a caption, not a file.
                    if (part.Content != null && part.Content.Length > 0)
                        continue;

                    if (string.IsNullOrWhiteSpace(part.Path) && !string.IsNullOrEmpty(part.Text))
                        continue;

                    if (!TryResolve(part, imageMaxBytes, out string error))
                        errors.Add(error);
                }
            }

            return errors;
        }

        #endregion

        #region Shrinking to fit

        /// <summary>
        /// Shrink an image so its file size fits, keeping its aspect ratio, using the deployed helper.
        ///
        /// ⚠️ **A process, not a library.** This estate has no image library in this codebase on purpose
        /// (the licence one is ruled out), and the host already has `python3` with Pillow — the same
        /// reasoning that keeps `ffmpeg` as a tool rather than a managed dependency.
        ///
        /// ⚠️ The job travels on STDIN as JSON, never as an argument. .NET re-parses an argument string and
        /// eats the quotes around a value, which this estate has already lost a day to; a path with a space
        /// in it is not a hypothetical.
        ///
        /// A missing helper is a REFUSAL, not a silent pass-through: sending an over-budget image because
        /// the shrinker was absent is the one outcome nobody would notice.
        /// </summary>
        internal static bool TryShrinkToFit(string sourcePath, int maxBytes, out byte[] bytes,
                                            out string mime, out string error)
        {
            bytes = null;
            mime = null;
            error = null;

            string script = Path.Combine(AppContext.BaseDirectory, RESIZE_SCRIPT.Replace('/', Path.DirectorySeparatorChar));

            if (!File.Exists(script))
            {
                error = $"the resize helper is not deployed at [{script}]";

                return false;
            }

            string output = Path.Combine(Path.GetTempPath(), $"attach-{Guid.NewGuid():N}.jpg");

            try
            {
                JsonObject job = new JsonObject
                {
                    ["input"] = sourcePath,
                    ["output"] = output,
                    ["max_bytes"] = maxBytes
                };

                ProcessStartInfo start = new ProcessStartInfo()
                {
                    FileName = "python3",
                    Arguments = script,
                    WorkingDirectory = Path.GetDirectoryName(script),
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };

                using (Process process = Process.Start(start))
                {
                    process.StandardInput.Write(job.ToJsonString());
                    process.StandardInput.Close();

                    string stdout = process.StandardOutput.ReadToEnd();
                    string stderr = process.StandardError.ReadToEnd();

                    if (!process.WaitForExit(RESIZE_TIMEOUT_SECONDS * 1000))
                    {
                        try
                        {
                            process.Kill();
                        }
                        catch
                        {
                            // Nothing useful to do: the timeout is the finding.
                        }

                        error = $"the resize helper did not finish within {RESIZE_TIMEOUT_SECONDS}s";

                        return false;
                    }

                    JsonNode reply = null;

                    try
                    {
                        reply = JsonNode.Parse(stdout);
                    }
                    catch
                    {
                        // Fall through to the message below, which names what actually came back.
                    }

                    if (reply == null || reply["ok"] == null || !(bool)reply["ok"])
                    {
                        string reason = reply?["reason"] == null ? stderr.Trim() : (string)reply["reason"];

                        error = string.IsNullOrWhiteSpace(reason) ? "the resize helper said nothing" : reason;

                        return false;
                    }
                }

                if (!File.Exists(output))
                {
                    error = "the resize helper reported success but wrote no file";

                    return false;
                }

                bytes = File.ReadAllBytes(output);
                mime = SniffMime(bytes);

                if (bytes.Length > maxBytes)
                {
                    error = $"the resize helper returned {bytes.Length} bytes, over the {maxBytes} budget";

                    return false;
                }

                return true;
            }
            catch (Exception exc)
            {
                error = exc.Message;

                return false;
            }
            finally
            {
                try
                {
                    if (File.Exists(output))
                        File.Delete(output);
                }
                catch
                {
                    // A temp file left behind is not worth failing an attachment over.
                }
            }
        }

        #endregion

        #region Saying what happened

        /// <summary>
        /// One line describing an attachment, for the session record and the console. References only —
        /// never the bytes.
        /// </summary>
        internal static string Describe(ContentPart part)
        {
            if (part == null)
                return "(empty attachment)";

            string name = string.IsNullOrWhiteSpace(part.Path) ? "(no file)" : Path.GetFileName(part.Path);

            return $"{name} ({part.Mime}, {part.Size / 1024} KB)"
                   + (string.IsNullOrWhiteSpace(part.Text) ? string.Empty : $" — {part.Text}");
        }

        /// <summary>
        /// The sentence read out when attachments are going somewhere off this network.
        ///
        /// Owner's decision: warn by connection type, and a locally hosted model gets no warning at all —
        /// so this is only ever built for a connection that is not ours.
        /// </summary>
        internal static string HostedWarning(string connectionUrl, int fileCount) =>
            $"{fileCount} attached file(s) will be sent to the hosted model at [{connectionUrl}], which "
            + "means the file leaves this estate. A locally hosted connection does not do that.";

        #endregion
    }
}
