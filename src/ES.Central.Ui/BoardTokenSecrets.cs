using System;
using System.Collections.Generic;
using System.Linq;

namespace ES.Central.Ui
{
    /// <summary>
    /// The token-secret NAME a hand-added Project Board row gets, derived from the label the operator typed.
    /// The secret is not the token: it is the file name ~/.secrets/harness/&lt;secret&gt;.token that the Board
    /// page later writes the pasted bearer token into (see ES.Web.Central's BoardTokenStore). A row added by
    /// hand used to keep the empty default and so had "nowhere to put a token", which this fills in.
    ///
    /// ⚠️ ONLY ProjectBoard rows get one. The knowledge base is spoken to without a token by design, so its
    /// rows stay blank on purpose — do not route those kinds through here.
    /// </summary>
    public static class BoardTokenSecrets
    {
        /// <summary>Long enough for any board name, short enough to read aloud on a terminal.</summary>
        private const int MaxSlugLength = 40;

        /// <summary>Fallback when a label slugifies to nothing (an all-punctuation label).</summary>
        private const string Fallback = "board";

        /// <summary>
        /// Prefix used when the slug would START with '-', which the store's name rule forbids: a valid
        /// name must begin with [a-z0-9].
        /// </summary>
        private const string LeadingDashPrefix = "b";

        /// <summary>
        /// Slugify a label into something BoardTokenStore accepts: lowercase, letters and digits only, every
        /// run of other characters collapsed to a single '-', trimmed at both ends, capped at ~40 chars and
        /// re-trimmed so the cap never leaves a trailing '-'. An empty result becomes <c>board</c>.
        /// </summary>
        public static string Slug(string label)
        {
            System.Text.StringBuilder builder = new System.Text.StringBuilder();
            bool pendingDash = false;

            foreach (char c in label ?? string.Empty)
            {
                if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))
                {
                    // ASCII only: accented forms are folded away rather than guessed at, keeping the
                    // result inside [a-z0-9] whatever culture the server runs under.
                    char lower = c >= 'A' && c <= 'Z' ? (char)(c - 'A' + 'a') : c;

                    // A collapse dash is emitted only between two kept characters, so leading and
                    // trailing runs disappear without a separate trim pass.
                    if (pendingDash && builder.Length > 0)
                        builder.Append('-');
                    pendingDash = false;
                    builder.Append(lower);
                }
                else
                {
                    // Any non-alphanumeric run — spaces, dots, slashes, emoji — collapses to one dash.
                    pendingDash = true;
                }
            }

            string slug = CapAndTrim(builder.ToString());

            if (slug.Length == 0)
                return Fallback;

            if (slug[0] == '-')
                slug = TrimDashes(LeadingDashPrefix + "-" + slug);

            return slug;
        }

        /// <summary>
        /// The secret to give a new board row named <paramref name="label"/>: its slug, made unique among
        /// <paramref name="taken"/> secrets by appending "-2", "-3", … until the name is free.
        /// </summary>
        /// <param name="label">The operator-entered label, trimmed or not.</param>
        /// <param name="taken">
        /// Secrets already used by OTHER rows of the same kind — compared case-insensitively, because the
        /// store lowercases names before use and treats two spellings of one name as one file. Null means none.
        /// </param>
        public static string For(string label, IEnumerable<string> taken)
        {
            HashSet<string> used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string existing in taken ?? Enumerable.Empty<string>())
            {
                if (!string.IsNullOrWhiteSpace(existing))
                    used.Add(existing.Trim().ToLowerInvariant());
            }

            string slug = Slug(label);
            string candidate = slug;
            int suffix = 2;

            while (used.Contains(candidate))
            {
                candidate = slug + "-" + suffix++;
            }

            return candidate;
        }

        /// <summary>Cap at ~40 characters, then drop any '-' the cap left dangling at the end.</summary>
        private static string CapAndTrim(string slug) => TrimDashes(slug.Length <= MaxSlugLength
            ? slug
            : slug.Substring(0, MaxSlugLength));

        private static string TrimDashes(string value)
        {
            int start = 0;
            int end = value.Length;

            while (start < end && value[start] == '-')
                start++;
            while (end > start && value[end - 1] == '-')
                end--;

            return value.Substring(start, end - start);
        }
    }
}
