using System;
using System.Collections.Generic;
using System.IO;
using Fe.Core;

namespace ES.Routine.Manager
{
    /// <summary>
    /// Who is allowed to do what on the routine manager's HTTP surface.
    ///
    /// ⚠️ Three keys, three SCOPES — not one shared secret with rules written down somewhere. The owner's call
    /// (2026-11-21): the key in the header decides what a request may do, so the guard is mechanical:
    ///
    ///   trigger    POST /trigger/{id} only. The key other boxes already hold, unchanged, so the EC2/PHP
    ///              callers keep working and cannot become authoring credentials by accident.
    ///   authoring  read everything; create and update DRAFTS; delete a draft. What an agent gets.
    ///   owner      everything above, plus enable/disable, delete a live routine, and start a run.
    ///
    /// A key that is not configured disables its scope rather than failing the whole listener: a manager whose
    /// trigger key is set and whose owner key is not must still fire routines.
    /// </summary>
    internal sealed class RoutineKeys
    {
        public enum Scope
        {
            None = 0,
            Trigger = 1,
            Authoring = 2,
            Owner = 3
        }

        #region Constants

        public const string TRIGGER_ENV = "ROUTINETRIGGERKEY";
        public const string AUTHORING_ENV = "ROUTINEAUTHORINGKEY";
        public const string OWNER_ENV = "ROUTINEOWNERKEY";

        public static readonly string TriggerFile = SecretFile("routine-trigger.key");
        public static readonly string AuthoringFile = SecretFile("routine-authoring.key");
        public static readonly string OwnerFile = SecretFile("routine-owner.key");

        #endregion

        #region Members

        public string Trigger { get; private set; }
        public string Authoring { get; private set; }
        public string Owner { get; private set; }

        #endregion

        #region Construction

        static string SecretFile(string name) => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".secrets", name);

        /// <summary>
        /// Read all three, from the environment first (how a container carries them) and then from 0600 files
        /// (a systemd unit's Environment= is visible to anyone who can run `systemctl show`).
        /// </summary>
        public static RoutineKeys Resolve()
        {
            RoutineKeys keys = new RoutineKeys
            {
                Trigger = Read(TRIGGER_ENV, TriggerFile),
                Authoring = Read(AUTHORING_ENV, AuthoringFile),
                Owner = Read(OWNER_ENV, OwnerFile)
            };

            // ⚠️ Two scopes sharing one secret silently widens the narrower one. Say so once, at start-up, where
            // an operator will see it — not per request, where it would scroll.
            WarnIfDuplicated(keys);

            return keys;
        }

        static void WarnIfDuplicated(RoutineKeys keys)
        {
            List<string> pairs = new List<string>();

            if (Same(keys.Trigger, keys.Authoring)) pairs.Add("trigger=authoring");
            if (Same(keys.Trigger, keys.Owner)) pairs.Add("trigger=owner");
            if (Same(keys.Authoring, keys.Owner)) pairs.Add("authoring=owner");

            if (pairs.Count > 0)
                Logging.Error($"Routine HTTP keys are not distinct ({string.Join(", ", pairs)}). One secret is "
                              + "acting as more than one scope; the widest match wins, which is not what the "
                              + "files are for. Give each scope its own value.");
        }

        static bool Same(string left, string right) =>
            !string.IsNullOrEmpty(left) && !string.IsNullOrEmpty(right) && SafeEquals(left, right);

        static string Read(string variable, string file)
        {
            try
            {
                string fromEnv = Environment.GetEnvironmentVariable(variable);

                if (!string.IsNullOrWhiteSpace(fromEnv))
                    return fromEnv.Trim();

                if (File.Exists(file))
                {
                    string fromFile = File.ReadAllText(file).Trim();

                    if (!string.IsNullOrWhiteSpace(fromFile))
                        return fromFile;
                }
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to read the routine key [{variable}] / [{file}]", exc);
            }

            return null;
        }

        #endregion

        #region Methods

        /// <summary>Which scope, if any, this presented key holds. Wider wins; ambiguity is logged at start-up.</summary>
        public Scope ScopeOf(string presented)
        {
            if (string.IsNullOrEmpty(presented))
                return Scope.None;

            if (SafeEquals(presented, Owner))
                return Scope.Owner;

            if (SafeEquals(presented, Authoring))
                return Scope.Authoring;

            if (SafeEquals(presented, Trigger))
                return Scope.Trigger;

            return Scope.None;
        }

        /// <summary>Constant-time-ish compare: length first, then every byte, so a caller cannot time its way in.</summary>
        public static bool SafeEquals(string left, string right)
        {
            if (left == null || right == null)
                return false;

            if (left.Length != right.Length)
                return false;

            int difference = 0;

            for (int index = 0; index < left.Length; index++)
                difference |= left[index] ^ right[index];

            return difference == 0;
        }

        public bool AnyConfigured => !string.IsNullOrEmpty(Trigger) || !string.IsNullOrEmpty(Authoring) || !string.IsNullOrEmpty(Owner);

        #endregion
    }
}
