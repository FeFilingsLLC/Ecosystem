using ES.LLM.RpcWrapper.Service;
using Xunit;

namespace ES.LLM.ProxyTests
{
    /// <summary>
    /// Reading a context window out of a provider's model list.
    ///
    /// The rule this pins: **identify the model by its ID, not by whichever quoted field happens to sit
    /// nearest the number.** OpenRouter's entries carry both — `"id":"deepseek/deepseek-v4.1-flash-1017"` and
    /// `"name":"DeepSeek: DeepSeek V4.1 Flash 1017"` — and the display name is the nearer of the two. The probe
    /// used to take the nearest of ANY of id/model/name, so it read the display name, found no match for the
    /// id the connection asked for, and answered "the endpoint did not report a context window" for a response
    /// that plainly carried 1,048,576. The console's refresh button failed on every OpenRouter connection.
    ///
    /// The other shapes must keep working: vLLM reports `max_model_len` with only an `id`, and Ollama's
    /// `/api/ps` puts `context_length` BEFORE the `model` name, so identification there relies on the fallback.
    /// </summary>
    public class ContextWindowProbeTests
    {
        // Structurally faithful to openrouter.ai/api/v1/models, including the long description between the
        // display name and the window — that field is why the anchor is looked up backwards, not forwards.
        const string OpenRouterBody = @"{
          ""data"": [
            {
              ""id"": ""deepseek/deepseek-v4.1-flash-1017"",
              ""canonical_slug"": ""deepseek/deepseek-v4.1-flash-1017"",
              ""hugging_face_id"": """",
              ""name"": ""DeepSeek: DeepSeek V4.1 Flash 1017"",
              ""created"": 1760000000,
              ""description"": ""DeepSeek V4.1 Flash is the fast tier of the V4.1 family. It is a model, and this description mentions model names freely."",
              ""context_length"": 1048576,
              ""architecture"": { ""input_modalities"": [""text""], ""output_modalities"": [""text""] },
              ""top_provider"": { ""context_length"": 1048576, ""max_completion_tokens"": 943718, ""is_moderated"": false },
              ""pricing"": { ""prompt"": ""0.00000019"", ""completion"": ""0.00000051"" }
            },
            {
              ""id"": ""meta/muse-glimmer"",
              ""name"": ""Meta: Muse Glimmer"",
              ""description"": ""Another model in the same list, with a different window."",
              ""context_length"": 131072,
              ""top_provider"": { ""context_length"": 131072 }
            }
          ]
        }";

        [Fact]
        public void An_openrouter_entry_is_found_by_its_id_even_though_its_display_name_is_nearer()
        {
            long window = ContextWindowProbe.ExtractContextWindow(OpenRouterBody, "deepseek/deepseek-v4.1-flash-1017");

            Assert.Equal(1048576, window);
        }

        [Fact]
        public void A_list_with_two_models_does_not_lend_one_model_s_window_to_another()
        {
            // The second entry names 131,072. Asking for it must give 131,072, and asking for the first must
            // not — the anchoring exists so a window cannot be borrowed across entries.
            Assert.Equal(131072, ContextWindowProbe.ExtractContextWindow(OpenRouterBody, "meta/muse-glimmer"));
            Assert.Equal(1048576, ContextWindowProbe.ExtractContextWindow(OpenRouterBody, "deepseek/deepseek-v4.1-flash-1017"));
        }

        [Fact]
        public void A_model_that_is_not_in_the_list_answers_zero_rather_than_a_neighbours_window()
        {
            Assert.Equal(0, ContextWindowProbe.ExtractContextWindow(OpenRouterBody, "openai/gpt-nonesuch"));
        }

        [Fact]
        public void vllm_reports_its_window_only_as_max_model_len()
        {
            const string body = @"{""object"":""list"",""data"":[{""id"":""Qwen3.8-27B"",""object"":""model"",""created"":1760000000,""owned_by"":""vllm"",""max_model_len"":32768,""root"":""Qwen3.8-27B""}]}";

            Assert.Equal(32768, ContextWindowProbe.ExtractContextWindow(body, "Qwen3.8-27B"));
        }

        [Fact]
        public void ollama_puts_the_window_before_the_name_so_the_fallback_carries_it()
        {
            const string body = @"{""models"":[{""name"":""Qwen3.8-27B"",""model"":""Qwen3.8-27B"",""size"":24000000000,""digest"":""abc"",""details"":{""family"":""qwen3"",""parameter_size"":""27B""},""context_length"":65537}]}";

            Assert.Equal(65537, ContextWindowProbe.ExtractContextWindow(body, "Qwen3.8-27B"));
        }

        [Fact]
        public void llama_cpp_reports_its_window_as_n_ctx_inside_meta()
        {
            // llm-server's /v1/models, verbatim from the inference host (2026-11-16), including the nested `meta`
            // object that also carries n_vocab — the nearest `n_ctx` after that field must still be ours.
            const string body = @"{""models"":[{""name"":""Qwen3.8-27B"",""model"":""Qwen3.8-27B"",""type"":""model"",""details"":{""format"":""gguf""}}],""object"":""list"",""data"":[{""id"":""Qwen3.8-27B"",""aliases"":[""Qwen3.8-27B""],""tags"":[],""object"":""model"",""architecture"":{""input_modalities"":[""text"",""image"",""video""],""output_modalities"":[""text""]},""created"":1794884336,""owned_by"":""llamacpp"",""meta"":{""vocab_type"":2,""n_vocab"":248320,""n_ctx"":262144,""n_embd"":5120}}]}";

            Assert.Equal(262144, ContextWindowProbe.ExtractContextWindow(body, "Qwen3.8-27B"));
        }

        [Fact]
        public void a_response_with_no_window_at_all_answers_zero()
        {
            const string body = @"{""data"":[{""id"":""some/model"",""object"":""model""}]}";

            Assert.Equal(0, ContextWindowProbe.ExtractContextWindow(body, "some/model"));
        }

        [Fact]
        public void an_empty_or_missing_body_answers_zero()
        {
            Assert.Equal(0, ContextWindowProbe.ExtractContextWindow(string.Empty, "any/model"));
        }
    }
}
