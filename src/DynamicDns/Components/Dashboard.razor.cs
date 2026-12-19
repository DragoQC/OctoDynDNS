using Microsoft.JSInterop;

namespace DynamicDns.Components;

public partial class Dashboard
{
    private readonly CancellationTokenSource lifetime = new();
    private Settings draft = new();
    private Settings original = new();
    private ServiceStatus status = new(false, null, null, []);
    private CheckReport? preview;
    private string pending = "";
    private Problem problem;
    private bool saved;
    private bool testing;
    private bool saving;
    private bool Busy => testing || saving;
    private bool dark;
    private bool french;

    protected override void OnInitialized()
    {
        Worker.StatusChanged += Refresh;
        status = Worker.Status;
        draft = Worker.Edit();
        original = draft.ForEditing();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender) return;
        bool[] preferences = await JS.InvokeAsync<bool[]>("preferences.read");
        dark = preferences[0];
        french = preferences[1];
        StateHasChanged();
    }

    private void Refresh() => _ = InvokeAsync(() =>
    {
        status = Worker.Status;
        preview = null;
        StateHasChanged();
    });

    private async Task ToggleLanguage() => await JS.InvokeVoidAsync("preferences.save", dark, french = !french);
    private async Task ToggleTheme() => await JS.InvokeVoidAsync("preferences.save", dark = !dark, french);
    private string T(string en, string fr) => french ? fr : en;

    private void ChangeApi()
    {
        draft.Endpoint = draft.RecordUrl = draft.Key = draft.Secret = "";
        draft.Automatic = false;
    }

    private void ChangeRecordUrl()
    {
        draft.Key = draft.Secret = "";
        draft.Automatic = false;
    }

    private void SetSource(IpSource source)
    {
        if (source == draft.Source) return;
        ClearNotice();
        draft.Source = source;
        draft.Automatic = false;
    }

    private void ClearRouterKey() => draft.RouterKey = "";

    private void AddEntry()
    {
        ClearNotice();
        try
        {
            draft.AddEntry(pending);
            pending = "";
        }
        catch (SyncException error)
        {
            problem = error.Reason;
        }
    }

    private void RemoveEntry(string name)
    {
        ClearNotice();
        draft.Entries.Remove(name);
    }

    private void ClearNotice()
    {
        problem = Problem.None;
        preview = null;
        saved = false;
    }

    private Task Preview() => SubmitAsync(true);
    private Task Save() => SubmitAsync(false);
    private Task TestEntry(string name) => SubmitAsync(true, name);

    private async Task SubmitAsync(bool test, string? name = null)
    {
        if (Busy) return;
        ClearNotice();
        testing = test;
        saving = !test;
        try
        {
            if (name is null && !string.IsNullOrWhiteSpace(pending))
            {
                AddEntry();
                if (problem != Problem.None) return;
            }
            if (test)
            {
                preview = await Worker.PreviewAsync(draft, name, lifetime.Token);
            }
            else
            {
                await Worker.SaveAsync(draft, lifetime.Token);
                draft = Worker.Edit();
                original = draft.ForEditing();
                saved = true;
            }
        }
        catch (SyncException exception)
        {
            problem = exception.Reason;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            problem = Problem.Storage;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        finally
        {
            testing = saving = false;
        }
    }

    private string EndpointExample => draft.Api switch
    {
        DnsApi.JsonV3 => "https://dns.test/api/json/v3",
        DnsApi.RestV4 => "https://dns.test/client/v4",
        _ => "https://dns.test/nic/update"
    };

    private string KeyHintSaved => original.Endpoint == "" ? "" : T("Saved · leave blank to keep", "Enregistré · laisser vide pour conserver");
    private string KeyHint => draft.SameProvider(original) ? KeyHintSaved : "";
    private string SecretLabel => draft.Api switch
    {
        DnsApi.JsonV3 => T("Secret API key", "Clé API secrète"),
        DnsApi.RestV4 => T("API token", "Jeton API"),
        _ => T("Password or token", "Mot de passe ou jeton")
    };

    private bool HasDifferences => status.Entries.Any((EntryStatus entry) => entry.Latest?.Outcome == Outcome.WouldUpdate);
    private bool HasWarnings => status.Entries.Any((EntryStatus entry) => entry.Latest?.Problem == Problem.Warning);
    private string SummaryClass => status.CheckedAt is null ? "" : status.Failures > 0 ? "failure" : HasDifferences || HasWarnings ? "warning" : "healthy";
    private string Summary => status.Entries.Length == 0 ? T("No entries", "Aucune entrée") :
        status.CheckedAt is null ? T("Checking…", "Vérification…") :
        status.Failures > 0 ? T($"{status.Failures} failed", $"{status.Failures} en échec") :
        HasWarnings ? T("Check warnings", "Avertissements") :
        HasDifferences ? T("IP differs", "IP différente") : T("In sync", "Synchronisé");

    private static string ResultClass(SyncResult? result) => result?.Problem == Problem.Warning ? "warning" : result?.Outcome switch
    {
        Outcome.Failed => "failure",
        Outcome.WouldUpdate => "warning",
        Outcome.Updated or Outcome.Unchanged => "healthy",
        _ => ""
    };

    private string ResultLabel(SyncResult? result) => result?.Problem == Problem.Warning
        ? T("Updated with warning", "Mise à jour avec avertissement") : result?.Outcome switch
        {
            Outcome.Failed => T("Check failed", "Échec"),
            Outcome.WouldUpdate => T("IP differs", "IP différente"),
            Outcome.Updated => T("Updated", "À jour"),
            Outcome.Unchanged => T("In sync", "Synchronisé"),
            _ => T("Pending", "En attente")
        };

    private string Describe(SyncResult check)
    {
        List<string> details = [check.CheckedAt.ToString("yyyy-MM-dd HH:mm:ss 'UTC'")];
        if (check.DnsIp is not null)
            details.Add(check.DnsIp == check.PublicIp ? check.DnsIp : $"{check.DnsIp} → {check.PublicIp}");
        if (check.Problem != Problem.None)
        {
            details.Add(check.Stage switch
            {
                Stage.Source => T("IP detection", "Détection IP"),
                Stage.Lookup => T("DNS lookup", "Lecture DNS"),
                _ => T("DNS update", "Mise à jour DNS")
            });
            if (check.HttpStatus is int code) details.Add($"HTTP {code}");
            if (check.Code is not null) details.Add(check.Code);
        }
        return string.Join(" · ", details);
    }

    private string Explain(Problem issue) => issue switch
    {
        Problem.Hostname => T("Enter a full name such as example.org or *.example.org.", "Saisissez un nom complet comme example.org ou *.example.org."),
        Problem.Duplicate => T("This name is already in the list.", "Ce nom est déjà dans la liste."),
        Problem.NoEntries => T("Add a DNS entry to test.", "Ajoutez une entrée DNS à tester."),
        Problem.Endpoint => T("Enter the provider’s HTTPS URL without credentials or query parameters.", "Saisissez l’URL HTTPS du fournisseur sans identifiants ni paramètres."),
        Problem.RecordUrl => T("Updates require a separate HTTPS record lookup URL on the same host and port.", "Les mises à jour nécessitent une URL de lecture HTTPS distincte sur le même hôte et le même port."),
        Problem.Zone => T("No matching DNS zone is visible to this API key.", "Aucune zone DNS correspondante n’est visible avec cette clé API."),
        Problem.Missing => T("No A record found. Create it at the provider or check the spelling.", "Entrée A introuvable. Créez-la chez le fournisseur ou vérifiez le nom."),
        Problem.AccessDisabled => T("API access is disabled for this domain. Enable it in the provider’s domain settings.", "L’accès API est désactivé pour ce domaine. Activez-le chez le fournisseur."),
        Problem.DomainDenied => T("This key is not allowed to manage this domain.", "Cette clé ne peut pas gérer ce domaine."),
        Problem.IpDenied => T("The provider does not allow requests from this IP.", "Le fournisseur refuse les demandes de cette IP."),
        Problem.Scope => T("The key lacks permission for this operation.", "La clé ne permet pas cette opération."),
        Problem.Unauthorized => T("The DNS credentials were rejected.", "Les identifiants DNS ont été refusés."),
        Problem.Inactive => T("This domain is inactive or expired.", "Ce domaine est inactif ou expiré."),
        Problem.RateLimit => T("The provider’s request limit was reached.", "La limite de requêtes du fournisseur est atteinte."),
        Problem.Wildcard => T("DynDNS2 cannot verify wildcard entries. No update sent.", "DynDNS2 ne peut pas vérifier les entrées génériques. Aucune mise à jour envoyée."),
        Problem.Credentials => T("Enter the credentials for this DNS endpoint.", "Saisissez les identifiants de cette API DNS."),
        Problem.SourceUrl => T("Use an HTTPS lookup URL without credentials or query parameters.", "Utilisez une URL HTTPS de détection sans identifiants ni paramètres."),
        Problem.RouterKey => T("Enter the router key or token.", "Saisissez la clé ou le jeton du routeur."),
        Problem.Path => T("Check the JSON path and WAN status.", "Vérifiez le chemin JSON et l’état du WAN."),
        Problem.Certificate => T("Use a 64-digit hexadecimal SHA-256 fingerprint.", "Utilisez une empreinte SHA-256 de 64 caractères hexadécimaux."),
        Problem.Address => T("Expected a public IPv4 address. Check the source, NAT and CGNAT.", "IPv4 publique attendue. Vérifiez la source, le NAT et le CGNAT."),
        Problem.Record => T("Expected exactly one existing A record for this hostname.", "Un seul enregistrement A doit exister pour ce nom d’hôte."),
        Problem.Provider => T("The DNS API rejected the request. Check permissions.", "L’API DNS a refusé la demande. Vérifiez les autorisations."),
        Problem.Warning => T("Edit accepted with a warning. Check nameserver delegation.", "Modification acceptée avec avertissement. Vérifiez la délégation DNS."),
        Problem.Wait => T("Waiting up to 30 minutes before another update attempt.", "Délai maximal de 30 minutes avant une nouvelle tentative."),
        Problem.Rejected => T("Update rejected. Check the hostname and credentials.", "Mise à jour refusée. Vérifiez le nom et les identifiants."),
        Problem.SourceConnection => T("IP lookup failed. Check the URL, TLS and response format.", "Détection impossible. Vérifiez l’URL, le TLS et le format de réponse."),
        Problem.DnsConnection => T("DNS lookup or update failed. Check the hostname, API and access.", "Échec de lecture ou de mise à jour DNS. Vérifiez le nom, l’API et les accès."),
        Problem.Timeout => T("The request timed out.", "La demande a expiré."),
        Problem.Storage => T("Cannot access the local state directory.", "Impossible d’accéder au dossier de configuration."),
        _ => T("Check the configuration.", "Vérifiez la configuration.")
    };

    public void Dispose()
    {
        Worker.StatusChanged -= Refresh;
        lifetime.Cancel();
        lifetime.Dispose();
    }
}
