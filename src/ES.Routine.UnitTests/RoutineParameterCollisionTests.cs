using ES.Routine.Interfaces;
using ES.Routine.TaskHandlers.AgentRun;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace ES.Routine.UnitTests
{
    /// <summary>
    /// ⚠️ A handler's OUTPUT name goes on the RUN TAPE, and a handler reads its parameters FROM that tape with
    /// one pair per key and the newest value winning — so an output named the same as one of its own inputs
    /// satisfies that input in every LATER step, whatever the step's own wording says.
    ///
    /// Seen live 2026-10-09. <c>AgentRun</c> left the session id under <c>ThreadId</c>, which is also its
    /// optional input ("continue an existing session"). Every `Run Run` after the first therefore continued the
    /// FIRST step's session whatever <c>AgentId</c> it named: a five-agent routine — decide, implement, verify,
    /// deploy — implemented, verified and deployed a live site change from inside ONE operations-officer
    /// session, the verification reading the work it had just done.
    ///
    /// The output is <c>LastThreadId</c> now, and continuation is opt-in: a later step that means it writes
    /// <c>ThreadId={LastThreadId}</c>.
    ///
    /// ⚠️ <c>OutputKey</c> is declared in both directions and is NOT this bug: its outputs are a POINTER ("a
    /// value appears under the name this input selects"), not a value stored under the literal name. The rule
    /// this test pins is about a name a handler writes, not a name it points at.
    /// </summary>
    [Collection("routine")]
    public class RoutineParameterCollisionTests
    {
        [Fact]
        public void The_session_id_an_AgentRun_leaves_cannot_satisfy_its_own_input()
        {
            IDictionary<string, IList<TaskParameter>> declared = new AgentRunHandler().ParametersForCliArg;

            List<string> outputs = declared.Values
                .SelectMany(parameters => parameters)
                .Where(parameter => parameter.Direction == TaskParameterDirection.Out)
                .Select(parameter => parameter.Name)
                .ToList();

            List<string> inputs = declared.Values
                .SelectMany(parameters => parameters)
                .Where(parameter => parameter.Direction != TaskParameterDirection.Out)
                .Select(parameter => parameter.Name)
                .ToList();

            // The handle has to survive for a later step to use it...
            Assert.Contains("LastThreadId", outputs);

            // ...and it must not be the name of an input, or it satisfies itself.
            Assert.DoesNotContain("ThreadId", outputs);
            Assert.Contains("ThreadId", inputs);
        }
    }
}
