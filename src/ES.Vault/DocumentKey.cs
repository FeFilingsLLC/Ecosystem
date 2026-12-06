using System.Globalization;
using System.Text;

namespace ES.Vault;

/// <summary>
/// The vault's filing scheme: where a document goes, and what it is called once it is there.
///
/// A key is `&lt;collection&gt;/&lt;entity&gt;/&lt;category&gt;/&lt;yyyy-MM-dd&gt;__&lt;slug&gt;[__v&lt;n&gt;].&lt;ext&gt;`, e.g.
/// `company/fefilings/tax/2026-08-29__form-2553-s-corp-election.pdf`.
///
/// ⚠️ Why the shape is fixed rather than "the filename the browser sent": a flat bucket with
/// arbitrary names answers "what is in here" with an alphabetical wall, and answers "when" with
/// nothing. The date leads so a category sorts chronologically; the double underscore is the
/// separator because single underscores are already in real filenames (`form_2553.pdf`).
///
/// ⚠️ Why the ENTITY is in the path: two LLCs now file into the same bucket, and both will hold an
/// operating agreement, articles of organization and an annual report. Without the entity a
/// same-named document of the other company lands as `__v2` — a version of somebody else's record —
/// and the key stops saying whose document it is.
/// </summary>
internal static class DocumentKey
{
    // The folder list used to be a hard-coded array here: every deployment's filing scheme was
    // whatever this file happened to say, and it named two real companies. Folders are data now -
    // see Folders.cs - and a key is just "<folder>/<date>__<slug>.ext".

    /// <summary>The category part of a key, or empty for a key that predates the scheme.</summary>
    internal static string CategoryOf(string key)
    {
        int slash = key.LastIndexOf('/');

        return slash > 0 ? key.Substring(0, slash) : "";
    }

    /// <summary>The document's own name — the key without its category prefix.</summary>
    internal static string NameOf(string key)
    {
        int slash = key.LastIndexOf('/');

        return slash >= 0 && slash < key.Length - 1 ? key.Substring(slash + 1) : key;
    }

    /// <summary>
    /// Build the key for a given version. Version 1 carries no suffix, so the common case reads
    /// like a filename rather than like a database row.
    /// </summary>
    internal static string Build(string category, DateOnly date, string title, string extension, int version)
        => string.Create(CultureInfo.InvariantCulture,
            $"{category}/{date:yyyy-MM-dd}__{Slug(title)}{(version <= 1 ? "" : $"__v{version}")}{extension}");

    /// <summary>
    /// A filename-safe slug: lower-case ASCII words joined by single hyphens.
    ///
    /// ⚠️ Accents and punctuation are DROPPED rather than transliterated, and the result is capped:
    /// a key is a path in an object store, and long unicode names are the thing that eventually
    /// breaks a signature, a shell loop or a person's patience. Falling back to `document` keeps a
    /// blank title from producing `2026-03-01__.pdf`.
    /// </summary>
    internal static string Slug(string title)
    {
        StringBuilder slug = new StringBuilder(title?.Length ?? 0);
        bool lastWasDash = true;

        foreach (char c in (title ?? string.Empty).Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
                continue;

            if (c < 128 && char.IsLetterOrDigit(c))
            {
                slug.Append(char.ToLowerInvariant(c));
                lastWasDash = false;
            }
            else if (!lastWasDash && slug.Length > 0)
            {
                slug.Append('-');
                lastWasDash = true;
            }

            if (slug.Length >= 60)
                break;
        }

        string result = slug.ToString().Trim('-');

        return result.Length == 0 ? "document" : result;
    }

    /// <summary>
    /// The extension to keep, lower-cased, or empty. Whitelisted by shape rather than by a list of
    /// types, so a `.heic` scan and a `.eml` export both survive without a code change.
    /// </summary>
    internal static string Extension(string fileName)
    {
        string extension = Path.GetExtension(fileName ?? string.Empty).ToLowerInvariant();

        if (extension.Length < 2 || extension.Length > 11)
            return "";

        for (int i = 1; i < extension.Length; i++)
            if (!char.IsAsciiLetterOrDigit(extension[i]))
                return "";

        return extension;
    }

    /// <summary>Parse the `document date` field; a blank or malformed value falls back to today.</summary>
    internal static DateOnly Date(string raw, out bool parsed)
    {
        parsed = DateOnly.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                                        DateTimeStyles.None, out DateOnly value);

        return parsed ? value : DateOnly.FromDateTime(DateTime.Now);
    }
}
