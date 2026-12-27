using ES.Proto.Engine;
using Fe.Core;
using Fe.Proto.Config;
using Grpc.Core;
using System;
using System.Threading.Tasks;
using FPC = Fe.Proto.Clients;

namespace ES.Engine.Service
{
    /// <summary>
    /// Direct image generation for the Images tab. This is a transport shell around
    /// <see cref="EngineImageGeneration.RunDirect"/>: the engine, not the console, resolves the connection and
    /// chooses the destination. A refusal is an ordinary reply in the engine's own words, never a thrown RPC.
    /// </summary>
    public partial class ESEngineImpl
    {
        public override Task<GenerateImagesReply> GenerateImages(GenerateImagesRequest request,
            ServerCallContext context)
        {
            GenerateImagesReply reply = new GenerateImagesReply()
            {
                Status = new FPC.Status()
            };

            try
            {
                Configuration inputs = new Configuration();
                inputs.Pairs.Add(new ConfigPair()
                {
                    Key = EngineImageGeneration.PROMPT_PARAM,
                    Value = request?.Prompt ?? string.Empty
                });
                inputs.Pairs.Add(new ConfigPair()
                {
                    Key = EngineImageGeneration.SIZE_PARAM,
                    Value = request?.Size ?? string.Empty
                });

                // Keep n as flat text so TryParseInputs owns the default and every refusal, including an
                // explicit zero or a non-number. The console does not get a second, slightly different parser.
                inputs.Pairs.Add(new ConfigPair()
                {
                    Key = EngineImageGeneration.COUNT_PARAM,
                    Value = request?.N ?? string.Empty
                });

                string fallback = ConfigurationValue(AGENT_IMAGE_FALLBACK, string.Empty);
                EngineImageGeneration.DirectImageResult result = EngineImageGeneration.RunDirect(
                    request?.Connectionid, fallback, inputs, Proxies);

                reply.Output = result.Run.Output ?? string.Empty;
                reply.Connectionid = result.ConnectionId ?? string.Empty;
                reply.Fallbackconnectionid = result.FallbackConnectionId ?? string.Empty;
                reply.Status.Success = result.Run.Success;

                if (!result.Run.Success)
                    reply.Status.Messages.Add(reply.Output);

                foreach (EngineImageGeneration.ImageFileResult image in result.Run.ProducedImages)
                {
                    reply.Images.Add(new DirectGeneratedImage()
                    {
                        Path = image.Path,
                        Mime = image.Mime,
                        Bytes = image.Bytes,
                        Revisedprompt = image.RevisedPrompt ?? string.Empty
                    });
                }
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to generate images for the Images tab", exc);
                reply.Status.Success = false;
                reply.Status.Messages.Add($"Failed to generate images: {exc.Message}");
                reply.Output = reply.Status.Messages[0];
            }

            return Task.FromResult(reply);
        }
    }
}
