using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Services;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;

namespace Authagonal.Tests;

/// <summary>
/// The owed-compensation store on Azure Tables, against real Table semantics (Azurite): the same contract
/// the SQL and Dynamo stores keep, including row keys built from ids that hold characters a Table key
/// refuses.
/// </summary>
[Collection("Azurite")]
public class AzureOwedCompensationStoreTests(AzuriteFixture azurite)
{
    private readonly TableServiceClient _svc = new(azurite.ConnectionString);

    [Fact]
    public async Task OwedCompensation_RecordListRemove_AndIsNotAProvisionRecord()
    {
        // Tables of this test's own, so nothing another test wrote is listed.
        var prefix = $"m{Guid.NewGuid():N}"[..17];
        TableClient T(string name)
        {
            var c = _svc.GetTableClient($"{prefix}{name}");
            c.CreateIfNotExists();
            return c;
        }

        await OwedCompensationStoreContract.RecordListRemove_AndIsNotAProvisionRecord(
            new TableOwedCompensationStore(T("OwedCompensations"), EnvPartitioner.Live),
            new TableUserProvisionStore(T("UserProvisions"), EnvPartitioner.Live));
    }

    [Fact]
    public async Task OwedCompensation_ConditionalRemoveAndReplace_LeaveANewerDebt()
    {
        var prefix = $"m{Guid.NewGuid():N}"[..17];
        var c = _svc.GetTableClient($"{prefix}OwedCompensations");
        c.CreateIfNotExists();
        await OwedCompensationStoreContract.ConditionalRemoveAndReplace_LeaveANewerDebt(
            new TableOwedCompensationStore(c, EnvPartitioner.Live));
    }
}
