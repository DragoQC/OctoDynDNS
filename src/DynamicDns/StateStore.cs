using System.Text.Json;
using System.Text.Json.Serialization;

namespace DynamicDns;

internal sealed class StateStore(string directory)
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        RespectNullableAnnotations = true,
        WriteIndented = true
    };

    public const string ConfigFile = "settings.json";

    public Settings? LoadSettings()
    {
        string path = Path.Combine(directory, ConfigFile);
        if (!File.Exists(path)) return null;
        using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(path));
        JsonElement root = document.RootElement;
        Settings settings = root.Deserialize<Settings>(Options) ?? throw new SyncException(Problem.Settings);
        // A single-entry configuration from the prototype can be imported once.
        if (!root.TryGetProperty("entries", out _) && root.TryGetProperty("domain", out JsonElement domain) &&
            root.TryGetProperty("record", out JsonElement record))
        {
            settings.AddEntry(record.GetString() == "@" ? domain.GetString() ?? "" : $"{record}.{domain}");
            settings.Automatic = false;
        }
        // A legacy DynDNS2 profile has no API for verifying the exact record.
        if (settings.ResolverOnly) settings.Automatic = false;
        return settings.Prepare();
    }

    public T? Load<T>(string name) where T : class
    {
        string path = Path.Combine(directory, name);
        return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllBytes(path), Options) : null;
    }

    public void Save<T>(string name, T value)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, name);
        string temp = $"{path}.{Guid.NewGuid():N}";
        FileStreamOptions options = new() { Access = FileAccess.Write, Mode = FileMode.CreateNew };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            using (FileStream stream = new(temp, options))
                JsonSerializer.Serialize(stream, value, Options);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
