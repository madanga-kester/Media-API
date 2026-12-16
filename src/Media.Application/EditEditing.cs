using System.Text.Json;

namespace Media.Application;

public static class EditFieldRegistry
{
    public static readonly IReadOnlySet<string> TopLevel = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "trim", "crop", "rotate", "flip", "adjust", "fade", "speed", "overlays", "audio", "output"
    };

    public static bool IsSupported(string field) => TopLevel.Contains(field);

    public static IEnumerable<string> Unsupported(JsonElement edits)
    {
        foreach (var property in edits.EnumerateObject())
            if (!IsSupported(property.Name)) yield return property.Name;
    }
}

public sealed partial class EditOptions
{
    public int MaxAudioTracks { get; set; } = 4;
    public bool DuckMusicUnderVoiceover { get; set; } = true;
}
