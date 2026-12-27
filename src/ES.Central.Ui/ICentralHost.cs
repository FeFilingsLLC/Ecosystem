using System.Collections.Generic;
using System.Threading.Tasks;

namespace ES.Central.Ui
{
    /// <summary>
    /// Everything a page may ask of its host. The pages never see a transport: the web console answers from
    /// its server-side Harness clients, and the MAUI app answers from gRPC/HTTPS straight off the device.
    ///
    /// ⚠️ ONE METHOD PER CAPABILITY, NOT ONE PER RPC. A page asks "which services of this kind exist" and
    /// "is this one up"; it does not ask for a channel. That is what lets the same page run in a browser and
    /// on a phone.
    ///
    /// ⚠️ UNREACHABLE IS A STATE, NOT AN EXCEPTION. A host that cannot reach a service returns a
    /// <see cref="ProbeResult"/> saying so; it does not throw, because a phone with flippy Wi-Fi must still
    /// render the page.
    /// </summary>
    public interface ICentralHost
    {
        // ---- the service directory (the mesh the console knows about) ----

        IReadOnlyList<ConsoleService> Services(ServiceKind kind);

        ConsoleService Active(ServiceKind kind);

        void Select(ServiceKind kind, string id);

        void Add(ServiceKind kind, ConsoleService service);

        void Remove(ServiceKind kind, string id);

        /// <summary>Persist the directory. Called after a mutation the page made directly on a row.</summary>
        void Save();

        /// <summary>Drop any cached channel for this service, so the next call dials again.</summary>
        void Invalidate(ConsoleService service);

        /// <summary>Ask a service whether it is there, as its own kind. Never throws.</summary>
        Task<ProbeResult> ProbeAsync(ServiceKind kind, ConsoleService service);

        /// <summary>
        /// How many of the active engine's skills have credentials, counting only after the mesh is known to
        /// be up (it costs one call per skill). Null when it cannot be known — never a false zero.
        /// </summary>
        Task<SkillSecretsSummary> GetSkillSecretsSummaryAsync();

        // ---- files (the engine's file manager surface) ----

        /// <summary>One directory per call: the service never walks a tree nobody asked to see.</summary>
        Task<FileListing> ListDirectoryAsync(string path);

        Task<FileOpResult> UploadFileAsync(string path, byte[] content);

        Task<FileOpResult> DeleteFileAsync(string path);

        /// <summary>
        /// Generate through the engine's image pipeline. The engine resolves the connection and chooses the
        /// directory; the result carries file references and metadata only, never image bytes. A refusal is a
        /// result in the engine's words, not an exception.
        /// </summary>
        Task<ImageGenerationResult> GenerateImagesAsync(ImageGenerationRequest request);

        // ---- the project board ----

        /// <summary>
        /// Open the ACTIVE board. Throws with the service's own words when it cannot be reached — the board's
        /// refusals are sentences meant for a person, and the page renders the first line of them.
        /// </summary>
        IBoardHost OpenBoard();

        // ---- the LLM proxy, as far as a page needs it ----

        /// <summary>Resolve a connection's URL and whether the estate considers it local. Null URL = unknown.</summary>
        Task<ConnectionLocality> DescribeConnectionAsync(string connectionId);

        // ---- skills ----

        Task<List<SkillRow>> ListSkillsAsync();
        Task<SkillDetail> GetSkillAsync(string id);
        Task<SkillOpResult> UpdateSkillAsync(SkillDetail skill);
        Task<SkillOpResult> DeleteSkillAsync(string id);

        /// <summary>
        /// What importing this package would do — nothing is written. A package is somebody else's
        /// file, so the person sees the id, the scripts and which agents a replace would disturb
        /// before anything lands.
        /// </summary>
        Task<SkillPackageView> InspectSkillPackageAsync(byte[] package);

        /// <summary>
        /// Import a package into the library. ⚠️ Grants nothing: the skill is available to no agent
        /// until an agent's own grant list names it.
        /// </summary>
        Task<SkillOpResult> ImportSkillPackageAsync(byte[] package, string onConflict, string confirm);

        /// <summary>The keys a skill has configured, without their values.</summary>
        Task<SkillConfigView> GetSkillConfigAsync(string skillId);
        Task<SkillOpResult> SetSkillConfigAsync(string skillId, string key, string value);
        Task<SkillOpResult> DeleteSkillConfigAsync(string skillId, string key);

        // ---- sessions ----

        Task<List<SessionRow>> ListSessionsAsync(string agentId, bool includeHidden, IEnumerable<string> tags);
        Task<SessionDetail> GetSessionAsync(string id);
        Task<SessionOpResult> DeleteSessionAsync(string id);
        Task<SessionOpResult> DeleteSessionsByTagAsync(string tag);
        Task<List<TagCountRow>> ListSessionTagsAsync();
        Task<SessionOpResult> SetSessionTagsAsync(string sessionId, IEnumerable<string> tags);

        Task<List<AgentRow>> ListAgentsAsync();
        Task<AgentRow> GetAgentAsync(string agentId);

        /// <summary>
        /// Start (or resume) an agent run and stream its updates. An iterator rather than a channel: the page
        /// consumes it in a loop, and the MAUI host will do the same over its own transport.
        /// </summary>
        IAsyncEnumerable<RunUpdate> StartAgentAsync(string agentId, string prompt,
                                                    IReadOnlyList<string> attachmentPaths, string threadId,
                                                    CancellationToken cancellationToken);

        Task<SessionOpResult> StopOperationAsync(string operationId);

        // ---- the board's bearer token (write-only) ----

        BoardTokenStatus ReadBoardToken(string secret);
        BoardTokenStatus SaveBoardToken(string secret, string token);
        BoardTokenStatus ClearBoardToken(string secret);
    }
}
