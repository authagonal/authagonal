using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;

namespace Authagonal.AwsProvider.Dynamo;

/// <summary>
/// Creates the pk(HASH)+sk(RANGE) on-demand tables the AWS stores need, mirroring how the Azure
/// package eagerly calls <c>CreateIfNotExists</c> at registration. Idempotent: when the table already
/// exists (e.g. provisioned by Terraform) it just confirms it's ACTIVE and returns. Newly created
/// tables are polled until ACTIVE so the first request after boot doesn't race table creation.
/// </summary>
public static class DynamoTableProvisioner
{
    /// <summary>The attribute DynamoDB reads for time-to-live: epoch seconds, per the API.</summary>
    public const string TtlAttribute = "ttl";

    /// <param name="expiring">
    /// Enable DynamoDB TTL on <see cref="TtlAttribute"/> for this table.
    /// </param>
    /// <remarks>
    /// No table had TTL and the package ships no reaper, so every transient security row — OIDC
    /// federation state (written by an anonymous endpoint on every hit), MFA challenges, the
    /// revocation list, upstream refresh tokens — was retained forever. Every read path already fails
    /// closed on age, so this was never a replay hole; it is unbounded retention of sensitive rows,
    /// including upstream refresh tokens, which are live credentials for another IdP.
    ///
    /// The SAML replay table is included: each row's TTL is set from the row's own expiry, which for an
    /// assertion id is the last instant the assertion can be accepted.
    /// </remarks>
    public static Task EnsureTableAsync(
        IAmazonDynamoDB db, string tableName, bool expiring = false, CancellationToken ct = default) =>
        EnsureReportingTtlAsync(db, tableName, expiring, ct);

    /// <summary>Why an expiring table may keep its rows past their expiry.</summary>
    internal abstract record TtlProblem;

    /// <summary>TTL is on, on an attribute other than <see cref="TtlAttribute"/>.</summary>
    internal sealed record TtlOnAnotherAttribute(string Attribute) : TtlProblem;

    /// <summary>TTL could not be read or turned on.</summary>
    internal sealed record TtlUnconfirmed(string Reason) : TtlProblem;

    /// <summary>
    /// <see cref="EnsureTableAsync"/>, returning what is wrong with an expiring table's TTL, or null for nothing.
    /// </summary>
    internal static async Task<TtlProblem?> EnsureReportingTtlAsync(
        IAmazonDynamoDB db, string tableName, bool expiring, CancellationToken ct = default)
    {
        if (await IsActiveAsync(db, tableName, ct).ConfigureAwait(false))
        {
            // Applied to pre-existing tables too (Terraform, a previous version of this code), because
            // the tables that need it were created without it.
            return expiring ? await EnableTtlAsync(db, tableName, ct).ConfigureAwait(false) : null;
        }

        try
        {
            await db.CreateTableAsync(new CreateTableRequest
            {
                TableName = tableName,
                BillingMode = BillingMode.PAY_PER_REQUEST,
                KeySchema =
                [
                    new KeySchemaElement(Dyn.Pk, KeyType.HASH),
                    new KeySchemaElement(Dyn.Sk, KeyType.RANGE),
                ],
                AttributeDefinitions =
                [
                    new AttributeDefinition(Dyn.Pk, ScalarAttributeType.S),
                    new AttributeDefinition(Dyn.Sk, ScalarAttributeType.S),
                ],
            }, ct).ConfigureAwait(false);
        }
        catch (ResourceInUseException)
        {
            // Created concurrently by another pod — fall through to the ACTIVE wait.
        }

        // Newly created tables take a few seconds to become ACTIVE.
        for (var i = 0; i < 60; i++)
        {
            if (await IsActiveAsync(db, tableName, ct).ConfigureAwait(false))
                return expiring ? await EnableTtlAsync(db, tableName, ct).ConfigureAwait(false) : null;
            await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
        }

        return null;
    }

    /// <summary>
    /// Idempotently turns TTL on. Reads the current setting first, because UpdateTimeToLive throws
    /// when the requested state is the one already in force. TTL already on another attribute is left as it is
    /// and reported: a table has one, and changing it is the operator's decision.
    /// </summary>
    private static async Task<TtlProblem?> EnableTtlAsync(IAmazonDynamoDB db, string tableName, CancellationToken ct)
    {
        try
        {
            var current = await DescribeTtlAsync(db, tableName, ct).ConfigureAwait(false);
            if (IsOn(current)) return ProblemWithTtlThatIsOn(current!);

            try
            {
                await db.UpdateTimeToLiveAsync(new UpdateTimeToLiveRequest
                {
                    TableName = tableName,
                    TimeToLiveSpecification = new TimeToLiveSpecification { AttributeName = TtlAttribute, Enabled = true },
                }, ct).ConfigureAwait(false);
            }
            catch (AmazonDynamoDBException)
            {
                // Two pods starting together can both read TTL as off, and the second update then fails.
                TimeToLiveDescription? now = null;
                try
                {
                    now = await DescribeTtlAsync(db, tableName, ct).ConfigureAwait(false);
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    // The update's failure is the one to report.
                }

                if (IsOn(now)) return ProblemWithTtlThatIsOn(now!);
                throw;
            }
        }
        catch (Exception ex) when (ex is AmazonDynamoDBException or NotSupportedException)
        {
            // A deployment whose credentials cannot alter table settings, or a local emulator that
            // does not implement the TTL API, must still start, so this is returned for the caller to report.
            // The stores write the attribute regardless, so enabling TTL later takes effect immediately.
            return new TtlUnconfirmed(ex.Message);
        }

        return null;
    }

    private static async Task<TimeToLiveDescription?> DescribeTtlAsync(
        IAmazonDynamoDB db, string tableName, CancellationToken ct)
    {
        var response = await db.DescribeTimeToLiveAsync(new DescribeTimeToLiveRequest { TableName = tableName }, ct)
            .ConfigureAwait(false);
        return response.TimeToLiveDescription;
    }

    private static bool IsOn(TimeToLiveDescription? ttl) =>
        ttl?.TimeToLiveStatus == TimeToLiveStatus.ENABLED || ttl?.TimeToLiveStatus == TimeToLiveStatus.ENABLING;

    private static TtlProblem? ProblemWithTtlThatIsOn(TimeToLiveDescription ttl) =>
        string.IsNullOrEmpty(ttl.AttributeName) || ttl.AttributeName == TtlAttribute
            ? null
            : new TtlOnAnotherAttribute(ttl.AttributeName);

    private static async Task<bool> IsActiveAsync(IAmazonDynamoDB db, string tableName, CancellationToken ct)
    {
        try
        {
            var resp = await db.DescribeTableAsync(tableName, ct).ConfigureAwait(false);
            return resp.Table?.TableStatus == TableStatus.ACTIVE;
        }
        catch (ResourceNotFoundException)
        {
            return false;
        }
    }
}
