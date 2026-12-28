using System;

namespace ES.Proto
{
    /// <summary>
    /// The reserved agent id that names the GLOBAL SYSTEM PROMPT. **The one definition of that name in
    /// the estate.**
    ///
    /// WHY IT LIVES HERE, of all places. The global system prompt is stored as a memory file
    /// (/rt/appData/memory/global-system-prompt.md), so the global prompt shares the memory namespace
    /// with every agent. An agent named "global-system-prompt" would map to the SAME file: its memory
    /// panel would show the global text, its write_memory tool could rewrite the global prompt, and a
    /// future revert would erase that agent's memory. So the name has to be refused on agent
    /// CREATE/SAVE, and two components have to agree on it — the engine (which refuses the save) and
    /// the console (which refuses an import). `ES.Proto` is the assembly both reference and the only
    /// one they share; it is already where the estate keeps a rule two components must agree on (see
    /// <see cref="EndpointLocality"/> and <see cref="ContentTypeSniffer"/>), and a second literal in
    /// the console would be exactly the drift that pattern warns about.
    ///
    /// `ES.Engine.Service.ESEngineImpl.IsReservedAgentId` delegates here rather than keeping its own
    /// copy; the console calls this directly. Do NOT write a second definition anywhere.
    /// </summary>
    public static class GlobalPromptId
    {
        /// <summary>The id, which is also the global prompt's memory filename stem.</summary>
        public const string VALUE = "global-system-prompt";

        /// <summary>
        /// Whether an id names the global prompt and therefore cannot be a NEW agent's id.
        ///
        /// ⚠️ EQUALITY, NOT SUBSTRING, and case/whitespace tolerant: "GLOBAL-SYSTEM-PROMPT" is the same
        /// name, but "global-system-prompt-2" and "my-global-system-prompt" are ordinary ids. This
        /// closes the collision only; it does NOT exclude an agent that ALREADY has this id — those
        /// stay readable, listable and deletable.
        /// </summary>
        public static bool IsReservedAgentId(string id) =>
            string.Equals((id ?? string.Empty).Trim(), VALUE, StringComparison.OrdinalIgnoreCase);
    }
}
