using System;
using System.Security.Cryptography;
using System.Text;

namespace ES.Engine.Service
{
    /// <summary>
    /// The two pure rules that decide whether an agent's memory may be written by a second writer:
    /// the CONFLICT rule (did the file move since this writer read it) and the DIGEST the rule compares.
    ///
    /// ⚠️ PURE, like the rest of the estate's rules. A memory has TWO kinds of writer — the owner in the
    /// console and the agent itself through write_memory — and a last-write-wins save loses whichever
    /// writer was slower to finish, invisibly: both saw a successful save. The conflict rule is what
    /// turns that into a refusal, and a rule that can only be exercised by running a model is a rule
    /// that will not be tested. So it is a function of three values and nothing else: no engine, no
    /// app-data directory, no filesystem.
    ///
    /// ⚠️ THE CONVENTION IS THE ESTATE'S, NOT A NEW ONE. ES.KB/Repo/KbWriteService.cs:81-88 already
    /// refuses a write whose base sha does not match the file and merges nothing; this is that same
    /// shape applied to a memory file, so a console page and a KB document behave identically when two
    /// hands reach for the same thing.
    /// </summary>
    internal static class AgentMemory
    {
        /// <summary>
        /// The digest of "no memory": the EMPTY string, deliberately, and not the sha256 of "".
        ///
        /// A writer echoes a reply's <c>sha</c> back as its <c>base_sha</c>, so the empty string has to
        /// mean "this writer saw no memory" in both directions. Hashing the empty string would make a
        /// writer that saw no memory look like a writer that saw an empty file — which is the same
        /// thing, but it would read as a digest in the audit trail rather than as the absence of one.
        /// </summary>
        public const string NO_MEMORY_SHA = "";

        /* ⚠️ THERE IS NO "UNTRACKED" SENTINEL HERE, and the absence is deliberate.
         *
         * An earlier version of this file had a second constant for "" meaning "this writer does not track
         * the memory file", because proto3 delivers an unset plain string as "" and could not be asked
         * whether the field arrived at all. That made one value carry two meanings, and the case it lost
         * was the case that matters: an agent with no memory yet digests to "", so a console echoing back
         * "I read no memory" looked exactly like an old client and SKIPPED the check — silently clobbering
         * what the agent had just written, in the most common state there is rather than at an edge.
         *
         * Presence now travels as an explicit argument (`tracked` on CheckConflict), fed from the
         * generated HasMemoryBaseSha on the wire. The empty string keeps ONE meaning here: it is still the
         * digest of "no memory" (<see cref="NO_MEMORY_SHA"/>) and is COMPARED as a real value whenever the
         * caller says it tracked the file.
         */

        /// <summary>
        /// sha256 over the UTF-8 BYTES of the text, lowercase hex — 64 characters.
        ///
        /// ⚠️ BYTES, never characters, for the same reason the cap counts bytes: the digest has to
        /// identify what is on DISK, and disk holds bytes. The same string in two encodings hashes the
        /// same; two different strings can differ by a byte count alone.
        ///
        /// ⚠️ Hand-rolled hex because ES.Engine targets netstandard2.0, where neither
        /// <c>SHA256.HashData</c> nor <c>Convert.ToHexString</c> exists (both are .NET 5+). This is the
        /// estate's existing 2.0-compatible idiom — see EngineAttachments.cs and SkillFileStore.cs.
        /// </summary>
        /// <param name="text">The memory text; null or empty means "no memory" and digests to nothing.</param>
        public static string Sha256Hex(string text)
        {
            if (string.IsNullOrEmpty(text))
                return NO_MEMORY_SHA;

            using (SHA256 sha = SHA256.Create())
            {
                byte[] digest = sha.ComputeHash(Encoding.UTF8.GetBytes(text));

                StringBuilder hex = new StringBuilder(digest.Length * 2);

                foreach (byte b in digest)
                    hex.Append(b.ToString("x2"));

                return hex.ToString();
            }
        }

        /// <summary>
        /// Whether a write whose writer read <paramref name="baseSha"/> may go over a file whose digest
        /// is now <paramref name="currentSha"/> — and, when not, the ONE line that says why.
        /// </summary>
        /// <param name="baseSha">The digest the writer last read; <see cref="NO_MEMORY_SHA"/> when it read no memory.</param>
        /// <param name="currentSha">The digest the file has now; empty means it has no memory now.</param>
        /// <param name="currentBytes">
        /// How many bytes the file holds now. Only ever used for the refusal text: a conflict that does
        /// not name sizes sends a person to the wrong fix, the same reason the cap refusal names all three.
        /// </param>
        /// <param name="tracked">
        /// ⚠️ Whether this writer made a CLAIM about the file at all, fed from the wire's field presence
        /// (AgentInfo.HasMemoryBaseSha). It is an argument rather than encoded in the value because an
        /// empty base sha genuinely happens — the memory file may simply not exist yet — and a sentinel
        /// for "untracked" would have to share that string, which is how the empty-memory overwrite came
        /// back. false allows unconditionally: an OLD client that never sent the field cannot be in
        /// conflict with anything. true compares <see cref="NO_MEMORY_SHA"/> as a real value.
        /// </param>
        /// <returns>True when the write may go; false with a one-line refusal when it may not.</returns>
        public static bool CheckConflict(string baseSha, string currentSha, int currentBytes, bool tracked,
                                         out string refusal)
        {
            /* ⚠️ THE BACK-COMPATIBILITY RULE, first and above everything else: a writer that did not tell
             * us what it read cannot be in conflict with anything, so its write is never refused on this
             * ground. Without this line, adding memory_base_sha to AgentInfo would break every console,
             * phone and routine that saves an agent without knowing the field exists.
             *
             * Note what this key is NOT: the VALUE. It is presence on the wire. A console whose editor was
             * opened while the memory was empty passes tracked: true with an empty base sha and lands below,
             * where the comparison can refuse it.
             */
            if (!tracked)
            {
                refusal = null;

                return true;
            }

            string read = Normalise(baseSha);
            string now = Normalise(currentSha);

            if (read == now)
            {
                // Same digest — nothing moved under this writer, whatever the writer saw.
                refusal = null;

                return true;
            }

            if (read.Length == 0)
            {
                refusal = $"Refused: this agent's memory changed since it was read — it held no memory then "
                          + $"and holds {currentBytes} bytes now (sha {Short(now)}). Nothing was written. "
                          + "Read it again and re-apply, because two writers reaching for the same memory is "
                          + "a person's decision, not a merge.";

                return false;
            }

            if (now.Length == 0)
            {
                refusal = $"Refused: this agent's memory changed since it was read — it held {currentBytes} "
                          + "bytes then (that is not right either: the file has been emptied or removed "
                          + "since). Nothing was written. Read it again and re-apply, because two writers "
                          + "reaching for the same memory is a person's decision, not a merge.";

                return false;
            }

            refusal = $"Refused: someone else wrote this agent's memory since it was read — the file is now "
                      + $"{currentBytes} bytes (sha {Short(now)}), not the {Short(read)} this write was "
                      + "based on. Nothing was written and nothing was merged. Read it again and re-apply "
                      + "your change on top of what is there.";

            return false;
        }

        /// <summary>
        /// A digest made short enough to read inside a one-line refusal. A person cannot eyeball 64 hex
        /// characters against another 64, so the first 12 are shown — enough to tell two versions apart
        /// in a log without printing the whole thing.
        /// </summary>
        private static string Short(string sha) =>
            string.IsNullOrEmpty(sha) ? "(none)" : sha.Substring(0, Math.Min(12, sha.Length));

        /// <summary>Whitespace and case are not a difference in content: trim, and compare case-insensitively.</summary>
        private static string Normalise(string sha) => (sha ?? string.Empty).Trim().ToLowerInvariant();
    }
}
