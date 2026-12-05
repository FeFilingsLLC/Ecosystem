using System;
using System.Collections.Generic;
using System.Text;

namespace ES.Routine.TaskHandlers.Git
{
    /// <summary>
    /// One repository as <c>git status --porcelain=v2 --branch</c> describes it.
    ///
    /// ⚠️ This is the PURE half of the Git handler, deliberately: every rule about whether a repository
    /// is safe to fast-forward lives here, so it can be tested without a repository, a network, or a
    /// run. The handler half only runs git and puts these facts on the tape.
    ///
    /// Why a repository needs a VERDICT rather than a yes/no: "is there nothing to do here?" has three
    /// answers that look alike and are not —
    ///
    /// <list type="bullet">
    /// <item><b>clean and level</b> — safe to take the remote. Nothing of anyone's is at stake.</item>
    /// <item><b>changed</b> — tracked edits, untracked files, or a merge/rebase left half-done. Taking
    /// the remote would DELETE work, so this must be a decision for a person or an agent.</item>
    /// <item><b>ahead</b> — the tree is clean but there are commits the remote has never seen. This is
    /// the trap in the middle: <c>git status</c> calls this repository clean, and a <c>reset --hard</c>
    /// would silently discard the very work that has not been pushed. So <c>ahead</c> is NOT "safe",
    /// and it is NOT "dirty" either — it is its own answer, and it escalates the same way.</item>
    /// </list>
    /// </summary>
    public class GitRepoState
    {
        #region Constants
        /// <summary>The verdicts. Strings rather than an enum because they travel on the tape and are read
        /// by a person in the run history.</summary>
        public const string VERDICT_CLEAN = "clean";
        public const string VERDICT_CHANGED = "changed";
        public const string VERDICT_AHEAD = "ahead";
        public const string VERDICT_CHANGED_AHEAD = "changed+ahead";
        public const string VERDICT_NO_UPSTREAM = "no-upstream";
        public const string VERDICT_UNREADABLE = "unreadable";
        #endregion

        #region Properties
        /// <summary>The repository's name — its directory name, which is what the owner calls it.</summary>
        public string Name { get; set; }

        /// <summary>Where it lives, so a report can name the directory an operator must look in.</summary>
        public string Path { get; set; }

        /// <summary>The checked-out branch, or <c>(detached)</c> as git reports it.</summary>
        public string Branch { get; set; }

        /// <summary>The upstream it tracks, empty when it tracks nothing — which is its own answer, because
        /// "level with the remote" cannot be known without one.</summary>
        public string Upstream { get; set; }

        /// <summary>Commits the upstream has not seen. NOT "clean": see the class remarks.</summary>
        public int Ahead { get; set; }

        /// <summary>Commits the upstream has that this checkout does not.</summary>
        public int Behind { get; set; }

        /// <summary>How many paths git reports as not-committed: tracked edits, untracked files, and
        /// unmerged entries from a merge or rebase left half-done.</summary>
        public int ChangedCount { get; set; }

        /// <summary>The first few changed paths, for a report that has to be actionable without a second
        /// command. Capped so one repository with 4,000 build artefacts cannot fill the tape.</summary>
        public List<string> ChangedSample { get; set; } = new List<string>();

        /// <summary>False when git could not be read at all (not a repository, a broken gitdir). A
        /// repository nobody could read is never "fine to take the remote".</summary>
        public bool Readable { get; set; } = true;

        /// <summary>Why it could not be read.</summary>
        public string Error { get; set; }
        #endregion

        #region Derived
        /// <summary>Local work git would report as uncommitted — tracked edits, untracked files, or a
        /// merge/rebase in progress.</summary>
        public bool HasChanges
        {
            get { return ChangedCount > 0; }
        }

        /// <summary>Commits the remote has never seen. Separate from <see cref="HasChanges"/> on purpose.</summary>
        public bool HasUnpushedCommits
        {
            get { return Ahead > 0; }
        }

        /// <summary>Whether this repository holds anything that is somebody's work.</summary>
        public bool HoldsWork
        {
            get { return HasChanges || HasUnpushedCommits; }
        }

        /// <summary>
        /// ⚠️ The only condition under which taking the remote cannot lose anything: readable, tracking an
        /// upstream, no changed paths, no unpushed commits. Anything else is a decision for a person or an
        /// agent — this is the exact guard the whole handler exists to hold.
        /// </summary>
        public bool SafeToFastForward
        {
            get { return Readable && !string.IsNullOrEmpty(Upstream) && !HasChanges && !HasUnpushedCommits; }
        }

        /// <summary>The one-word answer, for the tape and the report.</summary>
        public string Verdict
        {
            get
            {
                if (!Readable)
                    return VERDICT_UNREADABLE;
                if (string.IsNullOrEmpty(Upstream))
                    return VERDICT_NO_UPSTREAM;
                if (HasChanges && HasUnpushedCommits)
                    return VERDICT_CHANGED_AHEAD;
                if (HasChanges)
                    return VERDICT_CHANGED;
                if (HasUnpushedCommits)
                    return VERDICT_AHEAD;
                return VERDICT_CLEAN;
            }
        }
        #endregion

        #region Parsing
        /// <summary>
        /// Read <c>git status --porcelain=v2 --branch</c>.
        ///
        /// One command answers every question this handler has — branch, upstream, ahead/behind, and the
        /// changed paths — which is why the format is pinned to v2: the v1 output cannot say how far ahead
        /// of the upstream a branch is, and that is the fact that keeps unpushed commits from being
        /// mistaken for a clean tree.
        ///
        /// ⚠️ A merge or rebase left half-done needs no special case: git reports its unmerged entries as
        /// changed paths, so such a repository is <c>changed</c> and escalates rather than being reset.
        /// That is the safe direction, and it is deliberately the cheap one.
        /// </summary>
        public static GitRepoState Parse(string name, string path, string porcelain)
        {
            GitRepoState state = new GitRepoState() { Name = name, Path = path };

            if (porcelain == null)
            {
                state.Readable = false;
                state.Error = "git produced no output";

                return state;
            }

            string[] lines = porcelain.Replace("\r\n", "\n").Split('\n');

            foreach (string line in lines)
            {
                if (line.Length == 0)
                    continue;

                if (line.StartsWith("# branch.head ", StringComparison.Ordinal))
                {
                    state.Branch = line.Substring("# branch.head ".Length).Trim();
                }
                else if (line.StartsWith("# branch.upstream ", StringComparison.Ordinal))
                {
                    state.Upstream = line.Substring("# branch.upstream ".Length).Trim();
                }
                else if (line.StartsWith("# branch.ab ", StringComparison.Ordinal))
                {
                    // "# branch.ab +3 -2"
                    string[] parts = line.Substring("# branch.ab ".Length).Trim()
                                         .Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);

                    foreach (string part in parts)
                    {
                        if (part.Length < 2)
                            continue;

                        int count;

                        if (!int.TryParse(part.Substring(1), out count))
                            continue;

                        if (part[0] == '+')
                            state.Ahead = count;
                        else if (part[0] == '-')
                            state.Behind = count;
                    }
                }
                else if (line.StartsWith("1 ", StringComparison.Ordinal)
                      || line.StartsWith("2 ", StringComparison.Ordinal)
                      || line.StartsWith("u ", StringComparison.Ordinal)
                      || line.StartsWith("? ", StringComparison.Ordinal))
                {
                    // Changed in the index, changed in the work tree, a rename, an unmerged entry, or an
                    // untracked file. All of them are somebody's work: none may be reset without a decision.
                    state.ChangedCount++;
                    state.AddSample(DescribeChangedPath(line));
                }
            }

            return state;
        }

        /// <summary>The path from a porcelain v2 entry, for a report a person can act on.</summary>
        private static string DescribeChangedPath(string line)
        {
            char kind = line[0];

            if (kind == '?' || kind == '!')
                return line.Substring(1).Trim();

            // ⚠️ The shapes have DIFFERENT field counts, and the path is the last one in each:
            //   "1" (ordinary) and "2" (renamed) carry two hashes before the path  → 9 fields
            //   "u" (unmerged) carries THREE                                        → 11 fields
            // Splitting both with one limit slides the boundary and puts a hash — or half a filename — into
            // the report, which is the one detail an operator would then have to go and guess at.
            int fields = kind == 'u' ? 11 : 9;
            string[] parts = line.Split(new char[] { ' ' }, fields);

            if (parts.Length < fields)
                return line;

            string path = parts[fields - 1].Replace('\t', ' ').Trim();

            return kind == 'u' ? "conflict: " + path : path;
        }

        private void AddSample(string path)
        {
            if (ChangedSample.Count < SAMPLE_LIMIT)
                ChangedSample.Add(path);
        }

        /// <summary>How many changed paths a report carries before it summarises instead. Enough to see what
        /// kind of change it is, few enough that a repository full of generated files cannot flood the tape.</summary>
        public const int SAMPLE_LIMIT = 6;
        #endregion

        #region Reporting
        /// <summary>One repository as one line, in the shape the run history wants: name, verdict, and the
        /// numbers behind it.</summary>
        public string Describe()
        {
            if (!Readable)
                return string.Format("{0}: UNREADABLE — {1}", Name, Error);

            List<string> facts = new List<string>();

            facts.Add(HasChanges ? string.Format("{0} changed", ChangedCount) : "no changes");
            facts.Add(Ahead > 0 ? string.Format("{0} to push", Ahead) : "nothing to push");

            if (Behind > 0)
                facts.Add(string.Format("{0} behind", Behind));

            string detail = string.Join(", ", facts);

            if (ChangedSample.Count > 0)
                detail += " (" + string.Join(", ", ChangedSample) + (ChangedCount > ChangedSample.Count ? ", …" : "") + ")";

            return string.Format("{0}: {1} [{2}] on {3}",
                                 Name, Verdict, detail,
                                 string.IsNullOrEmpty(Branch) ? "?" : Branch);
        }
        #endregion
    }
}
