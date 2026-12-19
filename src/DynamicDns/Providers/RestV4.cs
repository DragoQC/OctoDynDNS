using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DynamicDns.Providers;

internal sealed class RestV4 : IDnsProvider
{
    private readonly HttpClient http;
    private readonly Settings settings;
    private readonly ZoneResolver zones;

    public RestV4(HttpClient http, Settings settings)
    {
        this.http = http;
        this.settings = settings;
        zones = new ZoneResolver(FindZoneAsync);
    }

    private async Task<string?> FindZoneAsync(string candidate, CancellationToken token)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, $"{settings.Endpoint}/zones?name={candidate}");
        Reply<Zone?[]> reply = await SendAsync<Zone?[]>(request, token);
        if (reply.Result is []) return null;
        if (reply.Info?.TotalCount > 1 || reply.Result is not [{ Id: { Length: > 0 } id } zone] ||
            !id.All(char.IsAsciiLetterOrDigit) || !string.Equals(zone.Name, candidate, StringComparison.OrdinalIgnoreCase))
            throw new SyncException(Problem.Zone);
        if (zone.Status != "active") throw new SyncException(Problem.Inactive);
        return id;
    }

    public async Task<AddressRecord> ReadAsync(string name, CancellationToken token)
    {
        string zone = await zones.ResolveAsync(name, token);
        using HttpRequestMessage request = new(HttpMethod.Get,
            $"{settings.Endpoint}/zones/{zone}/dns_records?type=A&name={Uri.EscapeDataString(name)}&per_page=2");
        Reply<Row?[]> reply = await SendAsync<Row?[]>(request, token);
        if (reply.Result is []) throw new SyncException(Problem.Missing);
        if (reply.Info?.TotalCount > 1 || reply.Result is not [{ Type: "A", Id: { Length: > 0 } id } row] ||
            !id.All(char.IsAsciiLetterOrDigit) || !string.Equals(row.Name, name, StringComparison.OrdinalIgnoreCase))
            throw new SyncException(Problem.Record);
        return new AddressRecord(id, row.Content, zone);
    }

    public async Task<EditResult> UpdateAsync(AddressRecord record, string address, CancellationToken token)
    {
        using HttpRequestMessage request = new(HttpMethod.Patch,
            $"{settings.Endpoint}/zones/{record.Zone}/dns_records/{record.Id}");
        request.Content = JsonContent.Create(new ContentEdit(address));
        Reply<Row> reply = await SendAsync<Row>(request, token);
        if (reply.Result?.Id != record.Id || reply.Result.Content != address)
            throw new SyncException(Problem.Provider);
        return EditResult.Accepted;
    }

    private async Task<Reply<T>> SendAsync<T>(HttpRequestMessage request, CancellationToken token)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.Secret);
        using HttpResponseMessage response = await http.SendAsync(request, token);
        Reply<T>? reply;
        try
        {
            reply = await response.Content.ReadFromJsonAsync<Reply<T>>(token);
        }
        catch (JsonException) when (!response.IsSuccessStatusCode)
        {
            response.EnsureSuccessStatusCode();
            throw;
        }
        if (response.IsSuccessStatusCode && reply?.Success == true) return reply;
        Problem problem = (int)response.StatusCode switch
        {
            401 => Problem.Unauthorized,
            403 => Problem.Scope,
            429 => Problem.RateLimit,
            _ => Problem.Provider
        };
        int? code = reply?.Errors?.FirstOrDefault()?.Code;
        throw new SyncException(problem, (int)response.StatusCode, code?.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private sealed record Zone(string Id, string Name, string Status);
    private sealed record Row(string Id, string Name, string Type, string Content);
    private sealed record Page([property: JsonPropertyName("total_count")] int TotalCount);
    private sealed record Error(int Code);
    private sealed record Reply<T>(bool Success, T? Result, Error?[]? Errors, [property: JsonPropertyName("result_info")] Page? Info);
}
