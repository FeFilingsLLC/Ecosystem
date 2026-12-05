using ES.Proto.Chat;
using ES.LLM.Shared;
using ES.Routine.Interfaces;
using Fe.Core;
using Fe.Core.ClassFactory;
using Fe.Core.Interfaces.FileSystem;
using Fe.Proto.Config;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;

namespace ES.Routine.TaskHandlers.LLMQuery
{
    public class LLMQueryHandler : IRoutineTaskHandler
    {
        #region Constants
        const string LLM_QUERY_COMMAND = "LLMQuery";

        const string CHAT_COMPLETION_COMMAND = "Chat";

        const string PROMPT_PARAM = "Prompt";
        const string SYSTEM_PROMPT_PARAM = "SystemPrompt";
        const string MODEL_NAME_PARAM = "ModelName";
        const string FORMAT_TEXT_PARAM = "FormatedTextParams";
        const string OUTPUT_PARAM_KEY = "OutputKey";

        const string CONFIG_FILE_NAME = "LLMQueryHandlerConfig.cfg";
        #endregion

        #region Members
        string _apiKey = "";
        string _queryURL = "";

        IList<string> _availableCliArgs = new List<string>()
        {
            CHAT_COMPLETION_COMMAND
        };

        Dictionary<string, IList<TaskParameter>> _parametersForCliArg = new Dictionary<string, IList<TaskParameter>>()
        {
            { CHAT_COMPLETION_COMMAND, new List<TaskParameter>()
                {
                    TaskParameter.In(PROMPT_PARAM, "The question. A one-shot call, not an agent run — it cannot "
                                     + "use tools.", "Summarise these commit messages in one line each."),
                    // ⚠️ The default is the model THIS handler's endpoint serves. It posts straight to an
                    // OpenAI-compatible URL (LLMQueryHandlerConfig.cfg → the inference host chat tenant on :11435),
                    // so a name from the estate's LLM-proxy catalogue — the old default here was
                    // `deepseek/deepseek-v4.1-flash` — arrives as an unknown model and the task fails.
                    TaskParameter.In(MODEL_NAME_PARAM, "Which model answers.",
                                     "Inkling-2-Mini", TaskParameterKind.Reference, "models"),
                    TaskParameter.In(SYSTEM_PROMPT_PARAM, "Standing instruction for the answer.",
                                     "Answer with one line, no preamble."),
                    TaskParameter.Optional(FORMAT_TEXT_PARAM, "Values to substitute into the prompt."),

                    TaskParameter.Out(OUTPUT_PARAM_KEY, "The name the answer goes onto the tape under.")
                }
            }
        };
        #endregion

        #region Constructor
        public LLMQueryHandler()
        {
            if (!LoadConfig())
            {
                Logging.Error($"Failed to load config for {nameof(LLMQueryHandler)}. Task handler may not function correctly.");

                SaveDefaultConfig();
            }

            _httpClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _apiKey);

            // A missing or empty QueryURL used to reach `new Uri(_queryURL)` and throw
            // UriFormatException out of this constructor. Handlers are instantiated
            // through ClassRegistry.RegisterImplementation during startup, so that
            // exception took the whole Routine Manager service down rather than just
            // disabling this one handler.
            if (!string.IsNullOrWhiteSpace(_queryURL) && Uri.TryCreate(_queryURL, UriKind.Absolute, out Uri queryUri))
            {
                _httpClient.BaseAddress = queryUri;
            }
            else
            {
                Logging.Warn($"{nameof(LLMQueryHandler)} has no valid QueryURL configured; LLMQuery tasks will fail until one is set in {CONFIG_FILE_NAME}.");
            }
        }
        #endregion

        #region Properties
        public string TaskCommandId => LLM_QUERY_COMMAND;

        public IList<string> AvailableCliArgs => _availableCliArgs;

        public IDictionary<string, IList<TaskParameter>> ParametersForCliArg => _parametersForCliArg;
        #endregion

        public bool ExecuteTask(string taskCommandString, Configuration config)
        {
            try
            {
                // Get the prompt and format
                //  text from the config, if needed
                bool hasTextToInsert = false;
                string[] textToInsert = null;
                string prompt = string.Empty;
                string outputParamKey = string.Empty;
                string modelName = string.Empty;
                string systemPrompt = string.Empty;
                foreach (ConfigPair pair in config.Pairs)
                {
                    switch (pair.Key)
                    {
                        case PROMPT_PARAM:
                            prompt = pair.Value;
                            break;
                        case FORMAT_TEXT_PARAM:
                            hasTextToInsert = true;
                            textToInsert = pair.Value.Split(',');
                            break;
                        case OUTPUT_PARAM_KEY:
                            outputParamKey = pair.Value;
                            break;
                        case MODEL_NAME_PARAM:
                            modelName = pair.Value;
                            break;
                        case SYSTEM_PROMPT_PARAM:
                            systemPrompt = pair.Value;
                            break;
                        default:
                            break;
                    }
                }

                if (hasTextToInsert)
                    prompt = string.Format(prompt, textToInsert);

                return SendLLMQuery(prompt, outputParamKey, modelName, systemPrompt, config);
            }
            catch (Exception exc)
            {
                Logging.Error($"Exception while executing task command '{taskCommandString}' in {nameof(LLMQueryHandler)}", exc);

                return false;
            }
        }

        // messages=[
        //    {"role": "system", "content": "You are a helpful assistant."},
        //    {"role": "user", "content": "Hello!"}
        // ]

        HttpClient _httpClient = new HttpClient();
        private bool SendLLMQuery(string prompt, string outputParamKey, string modelName, string systemPrompt, Configuration config)
        {
            try
            {
                // Create request text
                OpenAIChatRequest chatRequest = new OpenAIChatRequest()
                {
                    Model = modelName
                };
                chatRequest.Messages.Add(new ChatMessage() { Role = "system", Content = systemPrompt });
                chatRequest.Messages.Add(new ChatMessage() { Role = "user", Content = prompt });

                Logging.Info($"Sending LLM query. Prompt: {prompt}, Model: {modelName}, System Prompt: {systemPrompt}");
                var response = _httpClient.PostAsync(_queryURL, new StringContent(chatRequest.ToString(), Encoding.UTF8, "application/json")).Result;

                string llmResponse = response.Content.ReadAsStringAsync().Result;
                Logging.Info("LLM response -> " + llmResponse);

                OpenAIChatResponse chatResponse = OpenAIResponseNormalizer.ParseChatResponse(llmResponse);

                if (chatResponse.Choices.Count > 0)
                {
                    llmResponse = chatResponse.Choices[0].Message.Content;
                }
                else
                {
                    Logging.Warn($"LLM response did not contain any choices. Full response: {llmResponse}");
                    llmResponse = string.Empty;
                }

                config.Pairs.Add(new ConfigPair() { Key = outputParamKey, Value = llmResponse });
            }
            catch (Exception exc)
            {
                Logging.Error($"Exception while sending LLM query in {nameof(LLMQueryHandler)}", exc);

                return false;
            }

            return true;
        }

        private bool LoadConfig()
        {
            try
            {
                IFileSystem fs = ClassRegistry.GetStaticInstance<IFileSystem>();
                if (fs == null)
                {
                    Logging.Error($"Failed to get file system instance in {nameof(LLMQueryHandler)}");
                    return false;
                }

                string fullPath = Path.Combine(fs.LocalAppData, CONFIG_FILE_NAME);

                if (File.Exists(fullPath))
                {
                    string configText = File.ReadAllText(fullPath);
                    Configuration config = Configuration.Parser.ParseJson(configText);
                    foreach (ConfigPair pair in config.Pairs)
                    {
                        switch (pair.Key)
                        {
                            case "ApiKey":
                                _apiKey = pair.Value;
                                break;
                            case "QueryURL":
                                _queryURL = pair.Value;
                                break;
                            default:
                                break;
                        }
                    }
                }
                else
                {
                    Logging.Error($"Config file '{CONFIG_FILE_NAME}' not found for {nameof(LLMQueryHandler)} at expected path: {fullPath}");

                    return false;
                }
            }
            catch (Exception exc)
            {
                Logging.Error($"Exception while loading config for {nameof(LLMQueryHandler)}", exc);

                return false;
            }

            return true;
        }

        private void SaveDefaultConfig()
        {
            try
            {
                Configuration configuration = new Configuration();
                configuration.Pairs.Add(new ConfigPair()
                {
                    Key = "ApiKey",
                    Value = "Your API key here"
                });

                configuration.Pairs.Add(new ConfigPair()
                {
                    Key = "QueryURL",
                    Value = "Your query URL here"
                });

                IFileSystem fs = ClassRegistry.GetStaticInstance<IFileSystem>();
                if (fs == null)
                {
                    Logging.Error($"Failed to get file system instance in {nameof(LLMQueryHandler)}");
                    return;
                }

                string fullPath = Path.Combine(fs.LocalAppData, CONFIG_FILE_NAME);
                File.WriteAllText(fullPath, configuration.ToString());
            }
            catch (Exception exc)
            {
                Logging.Error($"Exception while saving default config for {nameof(LLMQueryHandler)}", exc);
            }
        }
    }
}
