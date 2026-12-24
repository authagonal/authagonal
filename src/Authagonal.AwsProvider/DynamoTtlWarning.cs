using Authagonal.AwsProvider.Dynamo;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Authagonal.AwsProvider;

/// <summary>
/// Says at startup which tables with transient rows may keep them past their expiry: TTL is on an attribute the
/// stores do not write, or it could not be read or turned on.
/// </summary>
internal sealed class DynamoTtlWarning(
    IReadOnlyList<(string Table, DynamoTableProvisioner.TtlProblem Problem)> tables,
    ILogger<DynamoTtlWarning> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var (table, problem) in tables)
        {
            switch (problem)
            {
                case DynamoTableProvisioner.TtlOnAnotherAttribute other:
                    logger.LogWarning(
                        "DynamoDB table {Table} has time-to-live on attribute '{Attribute}'. The expiry written to it is in "
                        + "'{Expected}', which DynamoDB is therefore not reading, so it does not remove expired rows. The "
                        + "setting is left as it is.",
                        table, other.Attribute, DynamoTableProvisioner.TtlAttribute);
                    break;
                case DynamoTableProvisioner.TtlUnconfirmed unconfirmed:
                    logger.LogWarning(
                        "DynamoDB table {Table}: time-to-live could not be read or turned on ({Reason}). It has to be "
                        + "on the attribute '{Expected}', and unless it already is, expired rows are therefore kept.",
                        table, unconfirmed.Reason, DynamoTableProvisioner.TtlAttribute);
                    break;
            }
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
