namespace DynamicDns.Providers;

internal sealed record AddressRecord(string Id, string Address, string Zone = "");
internal sealed record ContentEdit(string Content);

internal interface IDnsProvider
{
    Task<AddressRecord> ReadAsync(string name, CancellationToken token);
    Task UpdateAsync(AddressRecord record, string address, CancellationToken token);
}
