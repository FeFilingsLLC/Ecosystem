using System.Runtime.CompilerServices;

// The folder rules are internal: a contract for this assembly rather than part of its surface, so the
// tests reach them through this grant instead of the rules being made public.
//
// ⚠️ Declared here rather than as an <InternalsVisibleTo> item in the csproj, because this project has
// GenerateAssemblyInfo=False and an item in that mode is silently ignored — which is exactly how the
// first attempt at this failed.
[assembly: InternalsVisibleTo("ES.Vault.UnitTests")]
