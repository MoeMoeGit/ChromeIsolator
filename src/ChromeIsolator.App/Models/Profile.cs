using System.Text.Json.Serialization;

namespace ChromeIsolator.Models;

public sealed class Profile : IJsonOnDeserialized
{
    private DateTime? _lastOpened;
    private bool _hasLastOpenedField;

    public string Folder { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Note { get; set; } = "";
    public bool EnableEnvironmentVariation { get; set; }
    public bool EnableCollectorDebug { get; set; }
    public DateTime? LastUsed { get; set; }

    public DateTime? LastOpened
    {
        get => _lastOpened;
        set
        {
            _lastOpened = value?.ToUniversalTime();
            _hasLastOpenedField = true;
        }
    }

    void IJsonOnDeserialized.OnDeserialized()
    {
        // Missing on legacy configs. Explicit null marks an environment with no opening record.
        if (!_hasLastOpenedField) LastOpened = LastUsed;
    }

    public static Profile NewEnvironment(string folder) => new() { Folder = folder, EnableCollectorDebug = true };

    public int InstanceNumber
    {
        get
        {
            if (!string.IsNullOrEmpty(Folder) && Folder.Length > 1 && Folder[0] is 'p' or 'P' &&
                Folder[1..].All(char.IsAsciiDigit) && int.TryParse(Folder[1..], out var value) && value > 0)
            {
                return value;
            }

            return 0;
        }
    }
}
