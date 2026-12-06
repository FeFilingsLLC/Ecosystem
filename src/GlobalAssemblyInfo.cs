using System;
using System.Reflection;
using System.Runtime.InteropServices;

[assembly: AssemblyCompany("FeFilings LLC")]
[assembly: AssemblyProduct("Ecosystem")]
[assembly: AssemblyCopyright("© FeFilings LLC 2026")]
[assembly: AssemblyVersion("0.0.0.1")]
[assembly: AssemblyFileVersion("0.0.0.1")]
// Deliberately unsigned. The private tree signs with a key that lives outside it; a public repository
// cannot carry a private signing key, and a throwaway key per build buys nothing for source consumers.
// If signed assemblies are ever needed, generate the key in CI and pass it with /p:AssemblyOriginatorKeyFile.
