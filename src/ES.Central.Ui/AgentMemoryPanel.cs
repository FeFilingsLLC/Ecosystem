using System;
using System.Text;

namespace ES.Central.Ui
{
    /// <summary>
    /// Pure presentation rules for the agent memory panel. The engine remains the authority on conflicts and
    /// caps: these helpers count and word what the page shows, but never decide that a write may overwrite.
    /// </summary>
    public static class AgentMemoryPanel
    {
        public const string PanelActor = "owner (memory panel)";

        /// <summary>
        /// The size the engine's cap applies to: UTF-8 BYTES, not UTF-16 characters. Non-ASCII text is exactly
        /// where String.Length and the file size diverge.
        /// </summary>
        public static int ByteCount(string text) => Encoding.UTF8.GetByteCount(text ?? string.Empty);

        /// <summary>
        /// Name the level that supplied the resolved cap. In particular, an engine number must not read as an
        /// override this agent owns, because changing the engine setting would then move that number.
        /// </summary>
        public static string CapSourceLabel(string capSource, int capBytes)
        {
            string number = $"{capBytes:N0}";

            if (string.Equals(capSource, "agent", StringComparison.OrdinalIgnoreCase))
                return $"this agent's own cap of {number} bytes";

            if (string.Equals(capSource, "engine", StringComparison.OrdinalIgnoreCase))
                return $"the engine default of {number} bytes";

            if (string.Equals(capSource, "default", StringComparison.OrdinalIgnoreCase))
                return $"the engine's literal default of {number} bytes";

            return $"the engine-resolved cap of {number} bytes (source: {capSource ?? "unknown"})";
        }

        /// <summary>
        /// A warning while typing, not a refusal and not a reason to skip the RPC. It names the last-read size,
        /// the attempted size and the resolved cap; the engine returns its own refusal if Save is pressed.
        /// Whitespace is a deletion in the engine's write path, so it is never over cap.
        /// </summary>
        public static string OverCapWarning(int currentBytes, string attemptedText, int capBytes)
        {
            if (string.IsNullOrWhiteSpace(attemptedText) || capBytes <= 0)
                return null;

            int attemptedBytes = ByteCount(attemptedText);

            if (attemptedBytes <= capBytes)
                return null;

            return $"Over cap: current size {currentBytes:N0} bytes; attempted size {attemptedBytes:N0} bytes; "
                   + $"cap {capBytes:N0} bytes. The engine refuses over-cap writes and never trims them.";
        }

        /// <summary>
        /// Build the narrow write with a base sha even when the snapshot is empty. Null is never sent as a
        /// sentinel: "" is the engine's real digest for "I read no memory", and it is checked too.
        /// </summary>
        public static AgentMemoryWriteRequest WriteRequest(string agentId, string text, AgentMemory snapshot) =>
            new()
            {
                AgentId = agentId ?? string.Empty,
                Text = text ?? string.Empty,
                BaseSha = snapshot?.Sha ?? string.Empty,
                Actor = PanelActor
            };

        /// <summary>Render the host's thrown engine refusal verbatim apart from folding whitespace to one line.</summary>
        public static string RefusalLine(string engineMessage)
        {
            if (string.IsNullOrWhiteSpace(engineMessage))
                return "The engine refused the write without giving a reason.";

            return string.Join(" ", engineMessage.Split(
                new[] { '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries)).Trim();
        }
    }
}
