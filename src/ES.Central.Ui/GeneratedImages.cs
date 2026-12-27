using System;
using System.Collections.Generic;
using System.Linq;

namespace ES.Central.Ui
{
    /// <summary>
    /// The rules the Images tab needs that are NOT about markup — so a test can call them directly rather than
    /// parsing HTML, and so the web console and the MAUI console cannot disagree about where the collection
    /// lives or what may be shown.
    /// </summary>
    public static class GeneratedImages
    {
        /// <summary>
        /// The one directory the engine's generate_image tool writes into. Spelled here because the shared page
        /// library cannot reference ES.Engine (where `EngineImageGeneration.GENERATED_IMAGES_DIR` lives) and
        /// must not invent a SECOND location for files the engine has already put on disk.
        /// </summary>
        public const string DirectoryName = "generated-images";

        /// <summary>
        /// Where to look: `<root>/generated-images` under each root the ENGINE reported, in its own order.
        /// Nothing a person typed goes into this — the first listing carries the engine's roots, so "which
        /// root?" is answered by the engine rather than guessed.
        ///
        /// ⚠️ A root the engine did not report is never a candidate: the engine refuses a path outside its
        /// roots anyway, so offering one would only build a link that answers with a refusal.
        /// </summary>
        public static List<string> CandidateDirectories(IEnumerable<string> roots)
        {
            List<string> candidates = new();

            foreach (string root in roots ?? Enumerable.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(root))
                    continue;

                // TrimEnd so a root written with a trailing separator does not produce a doubled one. The
                // ROOT itself is the one exception: trimming it to empty would look for /generated-images at
                // the filesystem's own top, which is not inside anybody's workspace and the engine refuses.
                string trimmed = root.TrimEnd('/', '\\');

                if (trimmed.Length == 0)
                    continue;

                string candidate = trimmed + "/" + DirectoryName;

                if (!candidates.Contains(candidate, StringComparer.Ordinal))
                    candidates.Add(candidate);
            }

            return candidates;
        }

        /// <summary>
        /// The content type a viewer route may serve these bytes as — or null when they are NOT an image.
        ///
        /// ⚠️ Decided from the BYTES by the estate's one sniffer (<see cref="ES.Proto.ContentTypeSniffer"/>),
        /// never from the file name: a `.png` that is really something else must not reach a browser stamped
        /// `image/png`. PDF is refused here on purpose — the sniffer knows it, but this route shows IMAGES, and
        /// labelling a document as an image is exactly the lie to avoid.
        ///
        /// ⚠️ There is no octet-stream fallback either. Null makes the caller refuse in words; a silent
        /// `application/octet-stream` renders as a broken tile with nothing to explain it.
        /// </summary>
        public static string ImageViewType(byte[] bytes)
        {
            string mime = ES.Proto.ContentTypeSniffer.SniffMime(bytes);

            return ES.Proto.ContentTypeSniffer.IsImage(mime) ? mime : null;
        }

        /// <summary>
        /// Newest first: the modified time the service already formatted (`yyyy-MM-dd HH:mm`), with the name as
        /// the tie-break. Names are `<timestamp>-<n><ext>`, so both orderings agree — the timestamp is in the
        /// name, and a minute-granularity date sorts correctly as text.
        /// </summary>
        public static List<FileRow> NewestFirst(IEnumerable<FileRow> rows) =>
            (rows ?? Enumerable.Empty<FileRow>())
                .Where(row => row != null)
                .OrderByDescending(row => row.Modified ?? string.Empty, StringComparer.Ordinal)
                .ThenByDescending(row => row.Name ?? string.Empty, StringComparer.Ordinal)
                .ToList();

        /// <summary>
        /// Whether an exception from the file verbs means "this host has not wired that capability up" rather
        /// than "something failed" — i.e. the MAUI device console, whose ListDirectoryAsync and DeleteFileAsync
        /// throw NotSupportedException("… is not wired into the device host yet").
        ///
        /// ⚠️ NARROW ON PURPOSE, matched on wording as well as type: a NotSupportedException that says something
        /// else is still an ERROR, and dressing a real fault up as a missing feature is how a fault stops being
        /// reported. Pages ask this rather than each inventing their own test.
        /// </summary>
        public static bool IsNotWiredYet(Exception exc) =>
            exc is NotSupportedException
            && (exc.Message ?? string.Empty).Contains("not wired into the device host", StringComparison.OrdinalIgnoreCase);

        /// <summary>Human byte count. Here rather than copied out of Files.razor, so every place that shows a
        /// size reads it the same way.</summary>
        public static string SizeLabel(long bytes)
        {
            if (bytes < 1024)
                return $"{bytes} B";

            if (bytes < 1024 * 1024)
                return $"{bytes / 1024.0:0.#} KB";

            if (bytes < 1024L * 1024 * 1024)
                return $"{bytes / 1048576.0:0.#} MB";

            return $"{bytes / 1073741824.0:0.##} GB";
        }
    }
}
