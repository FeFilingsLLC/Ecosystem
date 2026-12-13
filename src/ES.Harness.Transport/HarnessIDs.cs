namespace ES.Harness.Transport
{
    /// <summary>
    /// The strings the harness itself depends on — registry keys and service identities — in one place.
    ///
    /// ⚠️ Why this exists. These names were literals scattered across three services: the engine carried its
    /// own <c>ESENGINE_RPC_PORT_KEY</c>, the routine manager carried a different constant for the same idea, and
    /// the proxy read its port through a FeCore <c>AttributeIDs</c> member while its TLS port came from a local
    /// literal. That is how a rename becomes a silent misconfiguration: one site is updated, the others keep
    /// looking for a key nobody writes.
    ///
    /// A registry key is a WIRE NAME — it is written into /etc/ecosystem/registry.json, into a deployment's
    /// /data/reg/LinuxRegistry.cfg, and into packaging scripts that cannot reference C# at all. So changing a
    /// value here is a breaking change for every install, not a refactor. Add names; do not rename them.
    /// </summary>
    public static class HarnessIDs
    {
        // ---- registry keys -------------------------------------------------
        // ⚠️ `packaging/build-deb.sh` writes the same names into the registry it creates. Keep them in step;
        // the script cannot include this class.

        /// <summary>Plaintext gRPC port for the engine. Remove it to serve TLS only.</summary>
        public const string ENGINE_RPC_PORT = "ESEngineRPCPort";

        /// <summary>Keyed (client-certificate) gRPC port for the engine.</summary>
        public const string ENGINE_TLS_PORT = "ESEngineTLSPort";

        public const string LLM_PROXY_SERVICE_PORT = "LLMProxyServicePort";
        public const string LLM_PROXY_TLS_PORT = "LLMProxyTLSPort";

        public const string ROUTINE_MANAGER_SERVICE_PORT = "RoutineManagerServicePort";
        public const string ROUTINE_MANAGER_TLS_PORT = "RoutineManagerTLSPort";

        public const string KB_SERVICE_PORT = "KBServicePort";
        public const string PROJECT_BOARD_SERVICE_PORT = "ProjectBoardServicePort";


        // ---- environment variable names --------------------------------------
        // The same idea under three names is how a package points at one registry while the service reads
        // another. These are the names; the legacy aliases stay supported so an existing install keeps working.

        /// <summary>Path to the port registry. The one every service should read.</summary>
        public const string ENV_REGISTRY = "HARNESS_REGISTRY";

        /// <summary>Directory holding the keyring (service certificates, authorized/known lists, deny list).</summary>
        public const string ENV_KEY_DIR = "HARNESS_KEY_DIR";

        /// <summary>Legacy registry variable the project board used; honoured as a fallback, not a peer.</summary>
        public const string ENV_BOARD_REGISTRY = "BOARD_REGISTRY";

        // ---- service identities --------------------------------------------
        // The name a service answers to in the keyring (<name>.crt/.key/.authorized/.known) and in the deny
        // list (/rt/keys/denied.txt). A certificate's CN and these literals must agree or revocation silently
        // fails to match.

        public const string SERVICE_ENGINE = "engine";
        public const string SERVICE_LLM_PROXY = "llmproxy";
        public const string SERVICE_ROUTINE = "esroutine";
        public const string SERVICE_KB = "eskb";
        public const string SERVICE_VAULT = "vault";
        public const string SERVICE_PROJECTS = "esprojects";
        public const string SERVICE_CONSOLE = "escentral";
    }
}
