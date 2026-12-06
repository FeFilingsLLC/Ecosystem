using System.Runtime.CompilerServices;

// The request-shaping types in this assembly (OpenAIClient, LlmRequestOptions) are internal on purpose:
// nothing outside the proxy constructs them. Their behaviour is still worth a test — the difference
// between a Bearer header and an api-key header is the difference between a model that answers and a
// 401 that reads like a bad key — so the test assembly is admitted rather than the API widened.
//
// ⚠️ The public key is REQUIRED here: this assembly is strong-name signed through GlobalAssemblyInfo, and
// a friend declaration without it fails the build with CS1726. The hex is the assembly key's public key —
// the same one ES.Engine names for ES.Engine.UnitTests. Derive it from the key file; never type it.
[assembly: InternalsVisibleTo("ES.LLM.ProxyTests, PublicKey=002400000480000094000000060200000024000052534131000400000100010061a3f6726477ffca947e3bb597f1296bf7e6e12515e5ac25d3b91253a5509196ae47cb09bb07e5f50a27546d8d2b891c129040681b2c6c945ba9f2aef823e4c6ac40910ac6a71dd9d7540a7c5960ac88c7aa8d04df61fc9bcd92ae894074851e6b1e834cfdfe281f8987c9770017f686e0977e2240ed5acf8997dbb230ce98ab")]
