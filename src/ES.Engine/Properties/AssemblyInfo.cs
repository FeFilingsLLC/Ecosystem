using System.Runtime.CompilerServices;

// The estate policy lives in engine code so the model cannot step around it, which means the rules
// are internal. The tests need to reach them: a rule that is only asserted by the comment above it
// is a rule nobody has checked.
//
// ES.Engine is strong-name signed (Data/Shared/SNK/AssemblyKey/ecosystem_assembly_key.snk), and the
// test project is signed with that same key — so the friend assembly has to be named with its public
// key. This hex IS that key file's public key: derive it from the key, never by hand.
//
// ⚠️ Provenance (2026-10-07). The key the repo had been signed with since c16291b was a 2048-bit
// replacement (public key token c085c3814f93d331) — the owner's original having been overwritten by
// accident. The ORIGINAL 1024-bit key (token 53f9ed0b6d05a19b) is the one in use now, and this hex is
// its public key. Replace the key file and this hex changes with it; until it does, every build fails
// loudly at CS0281 — which is the only spelling that can be wrong in a way the build catches.
[assembly: InternalsVisibleTo("ES.Engine.UnitTests, PublicKey=002400000480000094000000060200000024000052534131000400000100010061a3f6726477ffca" +
                             "947e3bb597f1296bf7e6e12515e5ac25d3b91253a5509196ae47cb09bb07e5f50a27546d8d2b891c" +
                             "129040681b2c6c945ba9f2aef823e4c6ac40910ac6a71dd9d7540a7c5960ac88c7aa8d04df61fc9b" +
                             "cd92ae894074851e6b1e834cfdfe281f8987c9770017f686e0977e2240ed5acf8997dbb230ce98ab")]
