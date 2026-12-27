using ES.Proto.LLM;

namespace ES.Central.Ui
{
    /// <summary>
    /// The one capability mapping shared by every console host.
    ///
    /// ⚠️ A host-local copy lets a save erase a field the other host reads. Keep both directions here, including
    /// the independent output declaration: these flags are for recognition and display, never selection.
    /// </summary>
    public static class ProxyCapabilitiesMapper
    {
        public static Capabilities ToProto(ProxyCapabilities capabilities) => new()
        {
            Declared = capabilities?.Declared ?? false,
            Vision = capabilities?.Vision ?? false,
            Reasoning = capabilities?.Reasoning ?? false,
            Tools = capabilities?.Tools ?? false,
            JsonSchema = capabilities?.JsonSchema ?? false,
            GeneratesImages = capabilities?.GeneratesImages ?? false,
            OutputDeclared = capabilities?.OutputDeclared ?? false
        };

        public static ProxyCapabilities FromProto(Capabilities capabilities) => new()
        {
            Declared = capabilities?.Declared ?? false,
            Vision = capabilities?.Vision ?? false,
            Reasoning = capabilities?.Reasoning ?? false,
            Tools = capabilities?.Tools ?? false,
            JsonSchema = capabilities?.JsonSchema ?? false,
            GeneratesImages = capabilities?.GeneratesImages ?? false,
            OutputDeclared = capabilities?.OutputDeclared ?? false
        };
    }
}
