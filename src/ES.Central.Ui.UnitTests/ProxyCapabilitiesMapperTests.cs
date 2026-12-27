using ES.Proto.LLM;
using Google.Protobuf;
using Xunit;

namespace ES.Central.Ui.UnitTests;

/// <summary>
/// The console save/reload contract at the mapping boundary every host uses. These are the tests
/// that would catch a host omitting OutputDeclared or GeneratesImages and silently erasing them.
/// </summary>
public sealed class ProxyCapabilitiesMapperTests
{
    [Fact]
    public void An_image_connections_output_modality_round_trips_through_save_and_reload()
    {
        var added = new ProxyCapabilities
        {
            Declared = false,
            OutputDeclared = true,
            GeneratesImages = true
        };

        Capabilities saved = ProxyCapabilitiesMapper.ToProto(added);
        ProxyCapabilities reloaded = ProxyCapabilitiesMapper.FromProto(saved);

        Assert.False(saved.Declared);
        Assert.True(saved.OutputDeclared);
        Assert.True(saved.GeneratesImages);
        Assert.False(reloaded.Declared);
        Assert.True(reloaded.OutputDeclared);
        Assert.True(reloaded.GeneratesImages);
        Assert.Equal(saved.ToByteArray(), ProxyCapabilitiesMapper.ToProto(reloaded).ToByteArray());
    }

    [Fact]
    public void A_plain_chat_connections_declared_capabilities_round_trip_unchanged()
    {
        var chat = new ProxyCapabilities
        {
            Declared = true,
            Vision = false,
            Reasoning = false,
            Tools = false,
            JsonSchema = false,
            OutputDeclared = true,
            GeneratesImages = false
        };

        var expected = new Capabilities
        {
            Declared = true,
            Vision = false,
            Reasoning = false,
            Tools = false,
            JsonSchema = false,
            OutputDeclared = true,
            GeneratesImages = false
        };

        Capabilities saved = ProxyCapabilitiesMapper.ToProto(chat);
        ProxyCapabilities reloaded = ProxyCapabilitiesMapper.FromProto(saved);

        Assert.Equal(expected, saved);
        Assert.Equal(expected.ToByteArray(), saved.ToByteArray());
        Assert.Equal(expected.ToByteArray(), ProxyCapabilitiesMapper.ToProto(reloaded).ToByteArray());
    }

    [Fact]
    public void A_legacy_chat_connection_keeps_output_unknown_through_save_and_reload()
    {
        var legacyChat = new ProxyCapabilities { Declared = true };

        Capabilities saved = ProxyCapabilitiesMapper.ToProto(legacyChat);
        ProxyCapabilities reloaded = ProxyCapabilitiesMapper.FromProto(saved);

        Assert.True(reloaded.Declared);
        Assert.False(reloaded.OutputDeclared);
        Assert.False(reloaded.GeneratesImages);
        Assert.Equal(saved.ToByteArray(), ProxyCapabilitiesMapper.ToProto(reloaded).ToByteArray());
    }
}
