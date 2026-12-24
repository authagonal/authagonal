using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Services;
using Azure.Data.Tables;

namespace Authagonal.Tests.Infrastructure;

/// <summary>The real Azure Table stores over their own freshly named tables.</summary>
internal static class AzureStores
{
    /// <summary>The tables <see cref="UserStore"/> keeps index rows in.</summary>
    public static readonly string[] UserIndexTables =
        ["Emails", "Logins", "ExtIds", "FirstNames", "LastNames", "EmailDomains", "EmailPrefixes"];

    public static TableClient Table(string connectionString, string name)
    {
        var table = new TableServiceClient(connectionString).GetTableClient(name);
        table.CreateIfNotExists();
        return table;
    }

    public static TableUserStore UserStore(
        string connectionString, string prefix, IFieldCipher? cipher = null, IIndexTokenizer? tokenizer = null,
        IChangeWriter? changes = null)
    {
        TableClient T(string name) => Table(connectionString, prefix + name);
        return new TableUserStore(T("Users"), T("Emails"), T("Logins"), T("ExtIds"), T("FirstNames"), T("LastNames"),
            EnvPartitioner.Live, changes, userEmailDomainsTable: T("EmailDomains"),
            userEmailLocalPrefixesTable: T("EmailPrefixes"), fieldCipher: cipher, indexTokenizer: tokenizer);
    }

    /// <summary>Every index row left in the user store's tables, as "table pk|rk".</summary>
    public static async Task<List<string>> UserIndexRowsAsync(string connectionString, string prefix)
    {
        var rows = new List<string>();
        foreach (var name in UserIndexTables)
        {
            await foreach (var row in Table(connectionString, prefix + name).QueryAsync<TableEntity>())
                rows.Add($"{name} {row.PartitionKey}|{row.RowKey}");
        }
        return rows;
    }
}
