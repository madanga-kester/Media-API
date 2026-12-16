using System.Text.Json;
using Media.Application;
using Xunit;

public sealed class EditFieldRegistryTests
{
    [Fact]
    public void Registry_contains_every_supported_top_level_edit_field()
    {
        var json = JsonDocument.Parse("{\"trim\":{},\"crop\":{},\"rotate\":0,\"flip\":\"horizontal\",\"adjust\":{},\"fade\":{},\"speed\":1,\"overlays\":[],\"audio\":{},\"output\":{}}" ).RootElement;
        Assert.Empty(EditFieldRegistry.Unsupported(json));
    }

    [Fact]
    public void Registry_reports_unsupported_fields_without_silent_ignore()
    {
        var json = JsonDocument.Parse("{\"audio\":{},\"futureFilter\":{}}" ).RootElement;
        Assert.Equal("futureFilter", Assert.Single(EditFieldRegistry.Unsupported(json)));
    }
}
