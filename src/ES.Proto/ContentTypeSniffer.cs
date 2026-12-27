using System;

namespace ES.Proto
{
    /// <summary>
    /// What a file IS, decided from its BYTES and never from its name — **the one sniffer in the estate.**
    ///
    /// WHY IT LIVES HERE, of all places. Three components have to agree about what a byte sequence is: the
    /// engine (which writes generated images and resolves inbound attachments), the console's image route
    /// (which must serve an image with an image content type or the browser shows a broken tile), and the
    /// tests for both. `ES.Proto` is the only assembly the engine, the proxy and the console all reference —
    /// exactly the situation <see cref="EndpointLocality"/> was moved for — so the rule lives here once.
    ///
    /// ⚠️ `ES.Engine.Service.EngineAttachments.SniffMime` delegates here rather than keeping its own copy,
    /// and the console calls this directly. Do NOT write a second sniffer anywhere: a rule that exists twice
    /// drifts, and the copy that drifts is the one that stamps a PDF as an image.
    ///
    /// ⚠️ ES.KB's own media sniffers are deliberately LEFT ALONE. They answer a different question (which
    /// documents on the KB box can be shown) over HTTP JSON; folding them in would couple the KB to the
    /// contract assembly for no gain.
    /// </summary>
    public static class ContentTypeSniffer
    {
        /// <summary>
        /// The type taken from the bytes. Empty when nothing recognised starts with these bytes.
        ///
        /// A `.png` that is really a PDF is exactly the case an extension check gets wrong, and two callers
        /// decide something load-bearing from this answer: whether a model may be sent the file, and what
        /// content type a browser is told it received.
        /// </summary>
        public static string SniffMime(byte[] bytes)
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

            // RIFF....WEBP: four bytes of RIFF is the floor; the sub-type at offset 8 says which one it is.
            if (bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46)
                return "image/webp";

            if (bytes[0] == 0x25 && bytes[1] == 0x50 && bytes[2] == 0x44 && bytes[3] == 0x46)
                return "application/pdf";

            return string.Empty;
        }

        /// <summary>
        /// Whether a sniffed type is one a BROWSER can display inline. Narrower than "an attachment a model can
        /// be shown": PDF is sendable to a model and is not an image, so a viewer refuses it.
        /// </summary>
        public static bool IsImage(string mime) =>
            !string.IsNullOrEmpty(mime)
            && mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
    }
}
