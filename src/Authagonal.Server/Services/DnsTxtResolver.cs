using Authagonal.Core.Services;
using DnsClient;
using DnsClient.Protocol;
using DnsClient.Protocol.Options;

namespace Authagonal.Server.Services;

/// <summary>Real DNS, via the system resolver, over DnsClient. The library's default <see cref="ITxtResolver"/>.</summary>
public sealed class DnsTxtResolver : ITxtResolver
{
    private readonly LookupClient _dns;

    public DnsTxtResolver() : this(new LookupClientOptions())
    {
    }

    /// <summary>For a test that answers the queries itself.</summary>
    internal DnsTxtResolver(LookupClientOptions options)
    {
        // A lookup has to ask DNS. DnsClient otherwise answers from its own cache for as long as the record's TTL
        // says, with no upper limit, so a record that had been deleted would go on being found.
        options.UseCache = false;
        _dns = new LookupClient(options);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> ResolveTxtAsync(string name, CancellationToken ct = default)
    {
        var result = await QueryAsync(name, ct);
        var records = result.Answers.TxtRecords().ToList();

        // DnsClient hands back a server's failure or refusal as a response without records, which is also what
        // a name without any looks like. Only "no error" and "name error" say anything about the name (RFC 1035
        // section 4.1.1); any other code is a lookup that failed. The header holds only the low four bits of the
        // code: the rest is in the reply's OPT record, when it has one (RFC 6891 section 6.1.3).
        var code = (DnsResponseCode)result.Header.ResponseCode;
        foreach (var opt in result.Additionals.OfType<OptRecord>())
            code |= opt.ResponseCodeEx;
        if (code is not (DnsResponseCode.NoError or DnsResponseCode.NotExistentDomain))
            throw new DnsResponseException(code, $"The DNS server answered {code} for {name}.");

        // A referral is "no error" without records too, from a server that does not know the answer: NS records
        // in the authority section and no SOA (RFC 2308 section 2.2).
        if (code == DnsResponseCode.NoError && records.Count == 0
            && result.Authorities.Any(r => r.RecordType == ResourceRecordType.NS)
            && !result.Authorities.Any(r => r.RecordType == ResourceRecordType.SOA))
        {
            throw new DnsResponseException(DnsResponseCode.Unassigned,
                $"The DNS server referred the query for {name} elsewhere instead of answering it.");
        }

        return JoinCharacterStrings(records);
    }

    // The library's exceptions are not passed on, and nothing of their messages: a caller logs what it catches,
    // and those messages can hold bytes that are not the reply's. The type and the response code say what went
    // wrong.
    private async Task<IDnsQueryResponse> QueryAsync(string name, CancellationToken ct)
    {
        try
        {
            return await _dns.QueryAsync(name, QueryType.TXT, cancellationToken: ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Cancelled, the library throws a DnsResponseException of its own, which a caller reads as a failed lookup.
            ct.ThrowIfCancellationRequested();
            var code = (ex as DnsResponseException)?.Code ?? DnsResponseCode.Unassigned;
            throw new DnsResponseException(code, $"The DNS lookup for {name} failed: {ex.GetType().Name}, {code}.");
        }
    }

    /// <summary>
    /// One value per record. A TXT record longer than 255 bytes arrives as several character-strings that
    /// together form one value (RFC 7208 section 3.3 uses the same rule), so each record's strings are
    /// joined, not split.
    /// </summary>
    internal static IReadOnlyList<string> JoinCharacterStrings(IEnumerable<TxtRecord> records) =>
        records.Select(r => string.Concat(r.Text)).ToList();
}
