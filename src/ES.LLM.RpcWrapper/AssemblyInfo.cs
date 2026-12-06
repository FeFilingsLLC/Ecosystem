using System.Runtime.CompilerServices;

// The request-shaping types in this assembly (OpenAIClient, LlmRequestOptions) are internal on purpose:
// nothing outside the proxy constructs them. Their behaviour is still worth a test — the difference
// between a Bearer header and an api-key header is the difference between a model that answers and a
// 401 that reads like a bad key — so the test assembly is admitted rather than the API widened.
//
// ⚠️ The public key is REQUIRED here: this assembly is strong-name signed through GlobalAssemblyInfo, and
// a friend declaration without it fails the build with CS1726. The hex is the assembly key's public key —
// the same one ES.Engine names for ES.Engine.UnitTests. Derive it from the key file; never type it.
[assembly: InternalsVisibleTo("ES.LLM.ProxyTests")]
