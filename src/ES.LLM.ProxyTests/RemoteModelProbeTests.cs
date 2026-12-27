using ES.LLM.RpcWrapper.Service;
using ES.Proto.LLM;
using Xunit;

namespace ES.LLM.ProxyTests
{
    /// <summary>
    /// Provider modality answers keep input and output as separate declarations. In particular, an
    /// input answer must not turn output silence into "text-only", and an output-only image answer
    /// must not set either the shared input bit or vision.
    /// </summary>
    public class RemoteModelProbeTests
    {
        [Fact]
        public void An_openrouter_chat_entry_declares_text_output_without_changing_input_capabilities()
        {
            RemoteModel model = RemoteModelProbe.ParseModel(
                @"{""id"":""openai/chat"",""architecture"":{""input_modalities"":[""text""],""output_modalities"":[""text""]}}");

            Capabilities capabilities = model.Capabilities;

            Assert.True(capabilities.Declared);
            Assert.False(capabilities.Vision);
            Assert.False(capabilities.Reasoning);
            Assert.False(capabilities.Tools);
            Assert.False(capabilities.JsonSchema);
            Assert.True(capabilities.OutputDeclared);
            Assert.False(capabilities.GeneratesImages);
        }

        [Fact]
        public void An_output_only_image_entry_does_not_declare_input_capabilities()
        {
            RemoteModel model = RemoteModelProbe.ParseModel(
                @"{""id"":""openai/images"",""architecture"":{""output_modalities"":[""image""]}}");

            Capabilities capabilities = model.Capabilities;

            Assert.False(capabilities.Declared);
            Assert.False(capabilities.Vision);
            Assert.False(capabilities.Reasoning);
            Assert.False(capabilities.Tools);
            Assert.False(capabilities.JsonSchema);
            Assert.True(capabilities.OutputDeclared);
            Assert.True(capabilities.GeneratesImages);
        }

        [Fact]
        public void An_input_answer_with_no_output_answer_leaves_output_undetermined()
        {
            RemoteModel model = RemoteModelProbe.ParseModel(
                @"{""id"":""openai/chat"",""architecture"":{""input_modalities"":[""text""]}}");

            Assert.True(model.Capabilities.Declared);
            Assert.False(model.Capabilities.OutputDeclared);
            Assert.False(model.Capabilities.GeneratesImages);
        }

        [Fact]
        public void An_arrow_forms_output_image_is_not_vision_input()
        {
            RemoteModel model = RemoteModelProbe.ParseModel(
                @"{""id"":""local/images"",""modality"":""text->image""}");

            Assert.True(model.Capabilities.Declared);
            Assert.False(model.Capabilities.Vision);
            Assert.True(model.Capabilities.OutputDeclared);
            Assert.True(model.Capabilities.GeneratesImages);
        }

        [Fact]
        public void The_llama_cpp_fixture_keeps_vision_and_declares_text_output()
        {
            RemoteModel model = RemoteModelProbe.ParseModel(
                @"{""id"":""Qwen3.8-27B"",""architecture"":{""input_modalities"":[""text"",""image"",""video""],""output_modalities"":[""text""]},""meta"":{""n_ctx"":262144}}");

            Assert.True(model.Capabilities.Declared);
            Assert.True(model.Capabilities.Vision);
            Assert.True(model.Capabilities.OutputDeclared);
            Assert.False(model.Capabilities.GeneratesImages);
            Assert.Equal(262144, model.Contextwindow);
        }

        [Fact]
        public void The_older_vision_arrow_form_keeps_its_input_and_output_meanings()
        {
            RemoteModel model = RemoteModelProbe.ParseModel(
                @"{""id"":""local/vision"",""modality"":""text+image->text""}");

            Assert.True(model.Capabilities.Declared);
            Assert.True(model.Capabilities.Vision);
            Assert.True(model.Capabilities.OutputDeclared);
            Assert.False(model.Capabilities.GeneratesImages);
        }
    }
}
