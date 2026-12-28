using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ES.Central.Ui;
using ES.Proto.Engine;
using Fe.Proto.Clients;
using Fe.Proto.TimeKeeping;

namespace ES.Web.Central.Harness
{
    /// <summary>
    /// The web console's answer to <see cref="IEngineGlobalPromptHost"/>: the three global-prompt RPCs,
    /// mirrored one-for-one and never re-derived here.
    ///
    /// ⚠️ Every method THROWS with the engine's own Status.Messages on a refusal rather than returning a
    /// half-answer, so a conflict or a write failure arrives at the page in the engine's words. Same
    /// convention as <see cref="ServerEngineAgentHost"/>'s memory calls.
    ///
    /// ⚠️ There is no cap argument anywhere in this class and there must not be: the global prompt is
    /// uncapped, so nothing here bounds it and nothing here needs to report a ceiling.
    /// </summary>
    public sealed class ServerEngineGlobalPromptHost : IEngineGlobalPromptHost
    {
        private readonly HarnessClients _clients;

        public ServerEngineGlobalPromptHost(HarnessClients clients) => _clients = clients;

        private static ClientId NewClient() => new() { Id = "es-web-central" };

        private static TimeStamp Now() => new() { Unixtime = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds() };

        private static void Require(Fe.Proto.Clients.Status status, string what)
        {
            if (status == null)
                throw new InvalidOperationException($"{what}: the engine sent no status");

            if (!status.Success)
                throw new InvalidOperationException(string.Join("; ", status.Messages));
        }

        public async Task<GlobalPromptState> ReadAsync()
        {
            GlobalPromptReply reply = await Task.Run(() => _clients.Engine.GetGlobalPrompt(
                new GlobalPromptRequest { Clientid = NewClient(), Timestamp = Now() }));

            Require(reply?.Status, "read the global system prompt");

            return ToState(reply);
        }

        public async Task<GlobalPromptState> WriteAsync(ES.Central.Ui.GlobalPromptWriteRequest request)
        {
            if (request == null)
                throw new InvalidOperationException("write the global system prompt: nothing to write");

            GlobalPromptReply reply = await Task.Run(() => _clients.Engine.WriteGlobalPrompt(
                new ES.Proto.Engine.GlobalPromptWriteRequest
                {
                    Clientid = NewClient(),
                    Timestamp = Now(),
                    Text = request.Text ?? string.Empty,

                    // ⚠️ Always sent, EMPTY INCLUDED. An empty base sha means "this writer read nothing"
                    // and is refused when a custom prompt has since appeared — which is the case that
                    // matters most, because it is the first state a person sees.
                    BaseSha = request.BaseSha ?? string.Empty,
                    Actor = request.Actor ?? string.Empty
                }));

            Require(reply?.Status, "write the global system prompt");

            return ToState(reply);
        }

        public async Task<GlobalPromptState> RevertAsync(string baseSha, string actor)
        {
            GlobalPromptReply reply = await Task.Run(() => _clients.Engine.RevertGlobalPrompt(
                new GlobalPromptRevertRequest
                {
                    Clientid = NewClient(),
                    Timestamp = Now(),
                    BaseSha = baseSha ?? string.Empty,
                    Actor = actor ?? string.Empty
                }));

            Require(reply?.Status, "revert the global system prompt");

            return ToState(reply);
        }

        /// <summary>The wire reply as a page-side copy: same fields, no proto type on a page.</summary>
        private static GlobalPromptState ToState(GlobalPromptReply reply) => new()
        {
            Text = reply.Text ?? string.Empty,
            Bytes = reply.Bytes,
            Sha = reply.Sha ?? string.Empty,
            State = reply.State ?? string.Empty,
            IsCustom = reply.IsCustom,
            DefaultText = reply.DefaultText ?? string.Empty,
            DefaultBytes = reply.DefaultBytes,
            DefaultKind = reply.DefaultKind ?? string.Empty,
            DefaultEvidence = reply.DefaultEvidence ?? string.Empty,
            LastChanged = reply.LastChanged ?? string.Empty,
            LastActor = reply.LastActor ?? string.Empty,

            // The trail row type is shared with the agent memory history on purpose: the four fields are
            // the same whatever wrote, and two copies of one shape drift apart.
            History = reply.History.Select(h => new AgentMemoryWrite
            {
                At = h.At ?? string.Empty,
                Actor = h.Actor ?? string.Empty,
                Bytes = h.Bytes,
                Sha = h.Sha ?? string.Empty
            }).ToList()
        };
    }
}
