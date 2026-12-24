using System.Reflection;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.Core.Services;

namespace Authagonal.Tests;

/// <summary>
/// The records and holds that decide a DELETE are read back right after they are written, which an eventually
/// consistent query does not promise and a local DynamoDB cannot show.
/// </summary>
public sealed class DynamoUserProvisionConsistencyTests
{
    public class QueryRecorder : DispatchProxy
    {
        public List<QueryRequest> Queries { get; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name != nameof(IAmazonDynamoDB.QueryAsync))
                throw new NotSupportedException(targetMethod.Name);
            Queries.Add((QueryRequest)args![0]!);
            return Task.FromResult(new QueryResponse { Items = [] });
        }
    }

    [Fact]
    public async Task RecordsAndHolds_AreReadConsistently()
    {
        var client = DispatchProxy.Create<IAmazonDynamoDB, QueryRecorder>();
        var queries = ((QueryRecorder)(object)client).Queries;
        var store = new DynamoUserProvisionStore(new DynamoTable(client, "UserProvisions"), EnvPartitioner.Live);

        await store.GetByUserAsync("user-1");
        await store.GetHoldsAsync("user-1");
        await store.RemoveAllByUserAsync("user-1");

        Assert.NotEmpty(queries);
        Assert.All(queries, query => Assert.True(query.ConsistentRead));
    }
}
