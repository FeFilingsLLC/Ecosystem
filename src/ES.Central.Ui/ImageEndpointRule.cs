using System;

namespace ES.Central.Ui
{
    /// <summary>
    /// Whether an address plainly names an IMAGE endpoint rather than a chat one (card #32).
    ///
    /// ⚠️ This is WEAKER evidence than a capability record and says so: it reads only the URL, so a provider that
    /// hides its image path behind something else is not caught. It exists because the console has to warn at the
    /// keyboard — the placeholder used to offer a single chat-shaped URL as though it were the only right one, and
    /// "fetch models" at an image address silently answers nothing. It mirrors the proxy's own
    /// ModelProbeEligibility.IsImageEndpoint, which declines such a fetch before any HTTP happens, so the console
    /// and the service agree about what an image address IS instead of each guessing separately.
    /// </summary>
    public static class ImageEndpointRule
    {
        public static bool IsImage(string url)
        {
            string trimmed = (url ?? string.Empty).Trim().TrimEnd('/');

            return trimmed.EndsWith("/images", StringComparison.OrdinalIgnoreCase)
                   || trimmed.EndsWith("/images/generations", StringComparison.OrdinalIgnoreCase)
                   || trimmed.EndsWith("/images/edits", StringComparison.OrdinalIgnoreCase);
        }
    }
}
