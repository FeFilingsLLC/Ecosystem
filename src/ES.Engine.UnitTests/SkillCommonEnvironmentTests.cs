using ES.Engine.Service;
using System;
using System.Collections.Generic;
using System.IO;
using Xunit;

namespace ES.Engine.UnitTests
{
    /// <summary>
    /// The box-wide credentials file, and how it reaches a skill's process.
    ///
    /// `common.env` exists so a credential every skill needs (an SSH key path, a registry token) is
    /// written once instead of copied into every skill's file and left to drift. What matters is the
    /// ORDER (skill overrides box-wide) and what a typo cannot do (break the interpreter).
    /// </summary>
    public class SkillCommonEnvironmentTests : IDisposable
    {
        private readonly string _root;
        private readonly SkillConfigStore _store;

        public SkillCommonEnvironmentTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "skills-" + Guid.NewGuid().ToString("n"));
            _store = new SkillConfigStore(Path.Combine(_root, "skills"));
            Directory.CreateDirectory(Path.Combine(_root, "skills"));
        }

        public void Dispose()
        {
            try { Directory.Delete(_root, true); } catch { /* best effort */ }
        }

        [Fact]
        public void The_box_wide_file_sits_beside_the_skills_directory()
        {
            Assert.Equal(Path.Combine(_root, "common.env"), _store.CommonPath);
            Assert.Equal(_store.CommonPath, _store.PathFor(SkillConfigStore.COMMON_ID));

            // …and not inside it, where it would be the configuration of a skill called "common".
            Assert.NotEqual(Path.Combine(_root, "skills", "common.env"), _store.CommonPath);
        }

        [Fact]
        public void A_box_wide_value_reaches_the_environment_and_a_skill_value_wins()
        {
            File.WriteAllText(_store.CommonPath, "EC2_PROD_KEY=/home/x/ec2.pem\nSHARED_TOKEN=common-value\n");
            File.WriteAllText(_store.PathFor("demo"), "SHARED_TOKEN=skill-value\nLOCAL_ONLY=yes\n");

            Dictionary<string, string> environment = new Dictionary<string, string>();

            SkillEnvironment.Apply(environment, _store, "demo");

            Assert.Equal("/home/x/ec2.pem", environment["EC2_PROD_KEY"]);
            Assert.Equal("skill-value", environment["SHARED_TOKEN"]);
            Assert.Equal("yes", environment["LOCAL_ONLY"]);
        }

        [Fact]
        public void A_skill_with_no_file_of_its_own_still_gets_the_box_wide_values()
        {
            File.WriteAllText(_store.CommonPath, "REGISTRY_TOKEN=abc123\n");

            Dictionary<string, string> environment = new Dictionary<string, string>();

            SkillEnvironment.Apply(environment, _store, "never-configured");

            Assert.Equal("abc123", environment["REGISTRY_TOKEN"]);
        }

        [Fact]
        public void A_typo_in_the_box_wide_file_cannot_break_the_interpreter()
        {
            // A credentials file that sets PATH or LD_PRELOAD would break every skill at once, which
            // is the one failure mode a shared file makes worse than a per-skill one.
            File.WriteAllText(_store.CommonPath, "PATH=/oops\nLD_PRELOAD=/tmp/evil.so\nES_SKILL_ID=spoofed\nOK_ONE=kept\n");

            Dictionary<string, string> environment = new Dictionary<string, string> { ["PATH"] = "/usr/bin" };

            SkillEnvironment.Apply(environment, _store, "demo");

            Assert.Equal("/usr/bin", environment["PATH"]);
            Assert.False(environment.ContainsKey("LD_PRELOAD"));
            Assert.False(environment.ContainsKey("ES_SKILL_ID"));
            Assert.Equal("kept", environment["OK_ONE"]);
        }

        [Fact]
        public void The_box_wide_id_is_addressable_but_never_a_skill_id()
        {
            Assert.True(SkillConfigStore.IsAddressable(SkillConfigStore.COMMON_ID));
            Assert.True(SkillConfigStore.IsAddressable("estate-board"));
            Assert.False(SkillConfigStore.IsAddressable("../etc/passwd"));
        }

        [Fact]
        public void Keys_of_the_box_wide_file_come_back_without_values()
        {
            File.WriteAllText(_store.CommonPath, "A_TOKEN=secret-one\nB_TOKEN=secret-two\n");

            var keys = _store.Keys(SkillConfigStore.COMMON_ID);

            Assert.Equal(2, keys.Count);
            Assert.All(keys, key => Assert.True(key.Isset));
            Assert.DoesNotContain(keys, key => key.Key.Contains("secret"));
        }
    }
}
