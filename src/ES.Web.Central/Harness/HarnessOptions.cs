namespace ES.Web.Central.Harness
{
    /// <summary>
    /// Where the three harness services live. Bound from the "Harness" section of
    /// appsettings.json so the app can be pointed at another host without a rebuild.
    /// </summary>
    public class HarnessOptions
    {
        /// <summary>Engine (agent loop + execution) gRPC endpoint.</summary>
        public string EngineHost { get; set; } = "127.0.0.1";
        public int EnginePort { get; set; } = 9797;

        /// <summary>LLMProxy (LLM + MCP wrapper) gRPC endpoint.</summary>
        public string LlmProxyHost { get; set; } = "127.0.0.1";
        public int LlmProxyPort { get; set; } = 59898;

        /// <summary>RoutineManager (cron-style scheduler) gRPC endpoint.</summary>
        public string RoutineHost { get; set; } = "127.0.0.1";
        public int RoutinePort { get; set; } = 59797;

        /// <summary>
        /// Project board (HTTP+JSON). Used to SEED the board row on a fresh install: a container stack
        /// needs esprojects:59796, because 127.0.0.1 inside the console container is the console itself —
        /// which made the Board page report an empty board on every delivered stack.
        /// </summary>
        public string BoardHost { get; set; } = "127.0.0.1";
        public int BoardPort { get; set; } = 59796;

        /// <summary>
        /// Knowledge base (HTTP+JSON). Seeds the KB row on a fresh install, the same way BoardHost seeds the
        /// board row — a container stack declares eskb:8711 because 127.0.0.1 in the console container is the
        /// console. This replaced a row hardcoded to the estate's knowledge base, which shipped to customers.
        /// </summary>
        public string KbHost { get; set; } = "127.0.0.1";
        public int KbPort { get; set; } = 8711;
    }
}
