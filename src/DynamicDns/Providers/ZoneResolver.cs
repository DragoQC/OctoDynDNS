namespace DynamicDns.Providers;

// Cache only successful API lookups for this check. Never infer the zone from a TLD.
internal sealed class ZoneResolver(Func<string, CancellationToken, Task<string?>> lookup)
{
    private readonly Dictionary<string, string?> zones = new(StringComparer.Ordinal);

    public async Task<string> ResolveAsync(string name, CancellationToken token)
    {
        string candidate = name.StartsWith("*.", StringComparison.Ordinal) ? name[2..] : name;
        while (candidate.Contains('.'))
        {
            if (!zones.TryGetValue(candidate, out string? zone))
            {
                zone = await lookup(candidate, token);
                zones.Add(candidate, zone);
            }
            if (zone is not null) return zone;
            candidate = candidate[(candidate.IndexOf('.') + 1)..];
        }
        throw new SyncException(Problem.Zone);
    }
}
