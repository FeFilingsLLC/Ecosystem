using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Fe.Core;

namespace ES.Engine.Service
{
    /// <summary>
    /// Puts a skill's credentials into the ENVIRONMENT of the script process that is about to run.
    ///
    /// Two files feed it, in this order: the box-wide <c>&lt;secrets&gt;/common.env</c>, then the
    /// skill's own <c>&lt;secrets&gt;/skills/&lt;id&gt;.env</c>. Later wins, so a skill can override one
    /// box-wide value without forking the whole set.
    ///
    /// Why an environment and not just the path: <c>ES_SKILL_SECRETS</c> still points at the file,
    /// and a script that wants to parse it keeps working. But a credential that every skill should
    /// have (an SSH key path, a registry token) otherwise has to be copied into every skill's file,
    /// which drifts. The environment is per-child and dies with the script.
    ///
    /// ⚠️ This is the ONLY place a value becomes an environment variable. The engine's own
    /// environment never carries one, and the terminal tool builds its child environment from an
    /// allow-list — so an agent's shell still gets none of this.
    /// </summary>
    internal static class SkillEnvironment
    {
        /// <summary>
        /// Names a credentials file may not set, whatever it says: these decide whether the
        /// interpreter, the loader and the shell behave, and a typo in common.env would otherwise
        /// break every skill at once.
        /// </summary>
        private static readonly HashSet<string> RESERVED = new HashSet<string>(StringComparer.Ordinal)
        {
            "PATH", "HOME", "SHELL", "IFS", "PWD", "OLDPWD",
            "LD_PRELOAD", "LD_LIBRARY_PATH", "PYTHONPATH", "PYTHONHOME",
            "ES_SKILL_ID", "ES_SKILL_SECRETS", "ES_AGENT_ID"
        };

        private static readonly Regex VALID_NAME =
            new Regex(@"^[A-Za-z_][A-Za-z0-9_]{0,63}$", RegexOptions.Compiled);

        /// <summary>
        /// True when an environment built this way would contain the given name. Used by tests and
        /// by nothing else — the engine never needs to ask.
        /// </summary>
        public static void Apply(IDictionary<string, string> environment, SkillConfigStore configs, string skillId)
        {
            if (environment == null || configs == null)
                return;

            ApplyFrom(environment, configs, SkillConfigStore.COMMON_ID, "box-wide");

            if (!string.IsNullOrEmpty(skillId))
                ApplyFrom(environment, configs, skillId, "skill");
        }

        private static void ApplyFrom(IDictionary<string, string> environment, SkillConfigStore configs,
                                      string id, string what)
        {
            Dictionary<string, string> values;

            try
            {
                values = configs.Values(id);
            }
            catch (Exception exc)
            {
                Logging.Warn($"Failed to read the {what} configuration for [{id}]: {exc.Message}");
                return;
            }

            foreach (KeyValuePair<string, string> pair in values)
            {
                if (!VALID_NAME.IsMatch(pair.Key) || RESERVED.Contains(pair.Key))
                    continue;

                if (pair.Value == null)
                    continue;

                environment[pair.Key] = pair.Value;
            }
        }
    }
}
