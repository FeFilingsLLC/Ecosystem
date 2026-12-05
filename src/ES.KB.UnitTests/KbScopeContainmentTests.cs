using ES.KB.Repo;
using Xunit;

namespace ES.KB.UnitTests;

/// <summary>
/// The containment check the two scopes share.
///
/// This caught a REAL bug rather than a hypothetical one: a prefix test against
/// root + DirectorySeparatorChar looks for "//" when the root is "/", so IsEligible() —
/// which passes "/" precisely so it need not touch the filesystem — answered FALSE for
/// every path, always. The symptom was an image listing that came back empty while the
/// image was demonstrably on disk, which no upload test would ever have noticed.
/// </summary>
public class KbScopeContainmentTests
{
    [Fact]
    public void Media_eligibility_is_true_for_a_path_that_is_really_eligible()
    {
        Assert.True(KbMediaScope.IsEligible("media/diagram.png"));
        Assert.True(KbMediaScope.IsEligible("media/infrastructure/topology.png"));
        Assert.False(KbMediaScope.IsEligible("operations/diagram.png"));
    }

    [Fact]
    public void Write_eligibility_is_true_for_a_path_that_is_really_eligible()
    {
        Assert.True(KbWriteScope.IsEligible("operations/agent-entry.md"));
        Assert.True(KbWriteScope.IsEligible("START_HERE.md"));
        Assert.False(KbWriteScope.IsEligible("tools/kb_web.py"));
        Assert.False(KbWriteScope.IsEligible("operations/notes.txt"));
    }

    [Fact]
    public void The_fix_did_not_open_the_thing_it_guards()
    {
        Assert.NotNull(KbMediaScope.Resolve("/kb", "media/../../etc/passwd.png").Reason);
        Assert.NotNull(KbWriteScope.Resolve("/kb", "operations/../../etc/passwd.md").Reason);
        Assert.NotNull(KbWriteScope.Resolve("/kb", "operations/notes.txt").Reason);
    }
}
