using System.Net;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace DynamicDns;

internal enum DnsApi { JsonV3, RestV4, DynDns2 }
internal enum IpSource { Public, Router }
internal enum RouterAuth { None, ApiKey, Bearer }

internal sealed class Settings
{
    public DnsApi Api { get; set; }
    public string Endpoint { get; set; } = "";
    public string RecordUrl { get; set; } = "";
    public List<string> Entries { get; set; } = [];
    public string Key { get; set; } = "";
    public string Secret { get; set; } = "";
    public IpSource Source { get; set; }
    public string PublicUrl { get; set; } = "https://api.ipify.org";
    public string RouterUrl { get; set; } = "";
    public string JsonPath { get; set; } = "wan.ip";
    public RouterAuth Auth { get; set; }
    public string RouterKey { get; set; } = "";
    public string Fingerprint { get; set; } = "";
    public int Minutes { get; set; } = 5;
    public bool Automatic { get; set; }

    public Settings ForEditing()
    {
        Settings draft = (Settings)MemberwiseClone();
        draft.Entries = [.. Entries];
        draft.Key = draft.Secret = draft.RouterKey = "";
        return draft;
    }

    public static string NormalizeEntry(string input)
    {
        string name = input.Trim().ToLowerInvariant();
        if (name.EndsWith('.')) name = name[..^1];
        string host = name.StartsWith("*.", StringComparison.Ordinal) ? name[2..] : name;
        if (name.Length > 253 || !host.Contains('.') || IPAddress.TryParse(host, out _) ||
            host.Split('.').Any((string label) => !Regex.IsMatch(label, @"\A[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\z")))
            throw new SyncException(Problem.Hostname);
        return name;
    }

    public void AddEntry(string input)
    {
        string name = NormalizeEntry(input);
        if (Entries.Contains(name, StringComparer.OrdinalIgnoreCase))
            throw new SyncException(Problem.Duplicate);
        Entries.Add(name);
    }

    [JsonIgnore]
    public bool ResolverOnly => Api == DnsApi.DynDns2 && string.IsNullOrWhiteSpace(RecordUrl);

    public bool SameProvider(Settings other) =>
        Api == other.Api && Endpoint == other.Endpoint && RecordUrl == other.RecordUrl;
    public bool SameRouter(Settings other) =>
        Source == other.Source && RouterUrl == other.RouterUrl && Auth == other.Auth && Fingerprint == other.Fingerprint;

    public Settings Prepare(Settings? saved = null)
    {
        Settings copy = (Settings)MemberwiseClone();
        copy.Entries = [];
        foreach (string name in Entries) copy.AddEntry(name);
        copy.Endpoint = Api == DnsApi.DynDns2 ? Endpoint.Trim() : Endpoint.Trim().TrimEnd('/');
        copy.RecordUrl = Api == DnsApi.DynDns2 ? RecordUrl.Trim() : "";
        copy.Fingerprint = Fingerprint.Trim().Replace(":", "");
        if (saved is not null && copy.SameProvider(saved))
        {
            if (copy.Key == "") copy.Key = saved.Key;
            if (copy.Secret == "") copy.Secret = saved.Secret;
        }
        if (saved is not null && copy.SameRouter(saved) && copy.RouterKey == "")
            copy.RouterKey = saved.RouterKey;
        if (Api == DnsApi.RestV4) copy.Key = "";
        if (copy.ResolverOnly) copy.Endpoint = copy.Key = copy.Secret = "";
        if (Source != IpSource.Router || Auth == RouterAuth.None) copy.RouterKey = "";
        copy.Validate();
        return copy;
    }

    private void Validate()
    {
        if (!Enum.IsDefined(Api) || !Enum.IsDefined(Source) || !Enum.IsDefined(Auth) || Minutes is < 1 or > 1440)
            throw new SyncException(Problem.Settings);
        if (ResolverOnly)
        {
            if (Automatic) throw new SyncException(Problem.RecordUrl);
        }
        else
        {
            if (!Https(Endpoint)) throw new SyncException(Problem.Endpoint);
            if (Api == DnsApi.DynDns2 && !SeparateRecordApi()) throw new SyncException(Problem.RecordUrl);
            if (!Credential(Secret) || (Api != DnsApi.RestV4 && !Credential(Key)) ||
                (Api == DnsApi.DynDns2 && Key.Contains(':')))
                throw new SyncException(Problem.Credentials);
        }
        if (Source == IpSource.Public)
        {
            if (!Https(PublicUrl)) throw new SyncException(Problem.SourceUrl);
            return;
        }

        if (!Https(RouterUrl)) throw new SyncException(Problem.SourceUrl);
        if (Auth != RouterAuth.None && !Credential(RouterKey)) throw new SyncException(Problem.RouterKey);
        if (!Regex.IsMatch(JsonPath, @"\A[\w-]+(\.[\w-]+)*\z")) throw new SyncException(Problem.Path);
        if (Fingerprint != "" && (Fingerprint.Length != 64 || !Fingerprint.All(Uri.IsHexDigit)))
            throw new SyncException(Problem.Certificate);
    }

    private bool SeparateRecordApi()
    {
        if (!Https(RecordUrl)) return false;
        Uri read = new(RecordUrl);
        Uri write = new(Endpoint);
        return read.Authority == write.Authority &&
            !string.Equals(read.LocalPath.TrimEnd('/'), write.LocalPath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
    }

    private static bool Https(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) && uri.Scheme == Uri.UriSchemeHttps &&
        uri.UserInfo == "" && uri.Query == "" && uri.Fragment == "" && uri.IsWellFormedOriginalString();

    private static bool Credential(string value) =>
        value.Length is > 0 and <= 4096 && value.All((char c) => c is >= '!' and <= '~');
}
