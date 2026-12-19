namespace DynamicDns;

internal sealed record EntryStatus(string Name, DateTimeOffset? LastSuccess, SyncResult[] History)
{
    public SyncResult? Latest => History.FirstOrDefault();

    public EntryStatus Append(SyncResult result) => new(Name,
        result.Outcome == Outcome.Failed ? LastSuccess : result.CheckedAt, [result, .. History.Take(9)]);
}

internal sealed record ServiceStatus(bool Automatic, string? PublicIp, DateTimeOffset? CheckedAt, EntryStatus[] Entries)
{
    public int Failures => Entries.Count((EntryStatus entry) => entry.Latest?.Outcome == Outcome.Failed);
    public bool Healthy => CheckedAt.HasValue && Entries.Length > 0 && Failures == 0;

    public ServiceStatus Configure(Settings settings, bool preserveHistory) => new(settings.Automatic, null, null,
        settings.Entries.Select((string name) => (preserveHistory ? Find(name) : null) ?? new EntryStatus(name, null, [])).ToArray());

    public ServiceStatus Append(CheckReport report) => new(Automatic, report.PublicIp, report.CheckedAt,
        report.Entries.Select((SyncResult result) =>
            (Find(result.Name) ?? new EntryStatus(result.Name, null, [])).Append(result)).ToArray());

    public EntryStatus? Find(string name) => Entries.FirstOrDefault((EntryStatus entry) => entry.Name == name);
}

internal sealed class DnsWorker(StateStore store, DnsUpdater updater, ILogger<DnsWorker> logger) : BackgroundService
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly SemaphoreSlim changed = new(0, 1);
    private volatile Settings? saved = store.LoadSettings();
    private volatile ServiceStatus status = new(false, null, null, []);

    public ServiceStatus Status => status;
    public Settings Edit() => saved?.ForEditing() ?? new Settings();
    public event Action? StatusChanged;

    public async Task<CheckReport> PreviewAsync(Settings draft, string? name, CancellationToken token)
    {
        Settings settings = draft.Prepare(saved);
        if (name is not null) settings.Entries = settings.Entries.Where((string entry) => entry == name).ToList();
        if (settings.Entries.Count == 0) throw new SyncException(Problem.NoEntries);
        return await updater.RunAsync(settings, true, token);
    }

    public async Task SaveAsync(Settings draft, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            Settings settings = draft.Prepare(saved);
            store.Save(StateStore.ConfigFile, settings);
            status = status.Configure(settings, saved is not null && saved.SameProvider(settings));
            saved = settings;
            if (changed.CurrentCount == 0) changed.Release();
        }
        finally
        {
            gate.Release();
        }
        StatusChanged?.Invoke();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (saved is Settings initial) status = status.Configure(initial, false);
        while (!stoppingToken.IsCancellationRequested)
        {
            TimeSpan delay = Timeout.InfiniteTimeSpan;
            await gate.WaitAsync(stoppingToken);
            try
            {
                // Coalesce changes saved while this worker was waiting for the lock.
                changed.Wait(0);
                if (saved is { Entries.Count: > 0 } settings)
                {
                    CheckReport report = await updater.RunAsync(settings, false, stoppingToken);
                    status = status.Append(report);
                    foreach (SyncResult result in report.Entries)
                    {
                        logger.Log(result.Problem == Problem.None ? LogLevel.Information : LogLevel.Warning,
                            "{Name} {Stage}: {Outcome} {DnsIp} -> {PublicIp} {Problem} {Code} {HttpStatus}",
                            result.Name, result.Stage, result.Outcome, result.DnsIp, result.PublicIp,
                            result.Problem, result.Code, result.HttpStatus);
                    }
                    delay = TimeSpan.FromMinutes(settings.Minutes);
                }
            }
            finally
            {
                gate.Release();
            }
            StatusChanged?.Invoke();
            await changed.WaitAsync(delay, stoppingToken);
        }
    }
}
