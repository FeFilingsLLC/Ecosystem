using System.Collections.Generic;

namespace ES.Central.Ui
{
    /// <summary>
    /// What a person asked the engine to generate. Count is the same flat text as the agent tool: blank means
    /// the existing default and every refusal comes from the engine's parser. A blank connection means fallback.
    /// </summary>
    public sealed record ImageGenerationRequest(string Prompt, string Size, string Count, string ConnectionId);

    /// <summary>A generated file REFERENCE and its metadata. Image bytes deliberately have no place here.</summary>
    public sealed record GeneratedImageFile(string Path, string Mime, long Bytes, string RevisedPrompt);

    /// <summary>
    /// The engine's answer, including partial writes. Ok is false when any requested image was refused, while
    /// Images still names every file that did land; Message is the engine's existing report or refusal verbatim.
    /// </summary>
    public sealed record ImageGenerationResult(bool Ok, string Message,
        IReadOnlyList<GeneratedImageFile> Images, string ConnectionId, string FallbackConnectionId,
        bool FallbackRead = false);
}
