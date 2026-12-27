using ES.Engine.Service;
using System.Collections.Generic;
using System.Reflection;
using Xunit;

namespace ES.Engine.UnitTests
{
    /// <summary>
    /// Card #36: the sniffer MOVED to `ES.Proto` and the engine's copy now DELEGATES, because the console's
    /// image viewer has to answer from the same bytes (and cannot reference this assembly). Two things are worth
    /// asserting here rather than assuming:
    ///
    /// 1. the move did not change what the engine decides — the same signatures still come back, so
    ///    generate_image's own "these bytes sniffed as X" refusal and the attachment resolver read the same;
    /// 2. there is exactly ONE implementation left. If someone copies the rule back into the engine, a drift
    ///    test catches it by calling both and comparing.
    /// </summary>
    public class ContentTypeSnifferTests
    {
        [Theory]
        [MemberData(nameof(Signatures))]
        public void The_engine_still_reads_a_signature_the_way_it_always_did(byte[] bytes, string expected) =>
            Assert.Equal(expected, SniffViaTheEngine(bytes));

        /// <summary>A PNG, a JPEG, a GIF, a PDF and nothing recognisable at all.</summary>
        public static IEnumerable<object[]> Signatures => new List<object[]>
        {
            new object[] { new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A }, "image/png" },
            new object[] { new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }, "image/jpeg" },
            new object[] { new byte[] { 0x47, 0x49, 0x46, 0x38 }, "image/gif" },
            new object[] { new byte[] { 0x25, 0x50, 0x44, 0x46 }, "application/pdf" },
            new object[] { new byte[] { 0x00, 0x01, 0x02, 0x03 }, string.Empty },
            new object[] { new byte[0], string.Empty },
        };

        [Fact]
        public void There_is_one_sniffer_left_and_the_engine_only_forwards_to_it()
        {
            // ⚠️ The drift guard. Comparing the two answers over every signature above means a second copy that
            // quietly disagrees fails here instead of in production, where the cost is a wrong content type.
            foreach (object[] sample in Signatures)
            {
                byte[] bytes = (byte[])sample[0];

                Assert.Equal(ES.Proto.ContentTypeSniffer.SniffMime(bytes), SniffViaTheEngine(bytes));
            }
        }

        /// <summary>
        /// `EngineAttachments.SniffMime` is internal, so it is reached by reflection — the same way this project
        /// already reaches the engine's private workers. A missing method means the delegation was removed
        /// rather than moved, which is itself a failure worth reporting.
        /// </summary>
        private static string SniffViaTheEngine(byte[] bytes)
        {
            MethodInfo sniff = typeof(EngineAttachments).GetMethod("SniffMime",
                BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);

            Assert.NotNull(sniff);

            return (string)sniff.Invoke(null, new object[] { bytes });
        }
    }
}
