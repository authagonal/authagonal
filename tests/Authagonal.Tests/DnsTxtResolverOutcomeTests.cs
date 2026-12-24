using System.Net;
using System.Net.Sockets;
using System.Text;
using Authagonal.Server.Services;
using DnsClient;

namespace Authagonal.Tests;

/// <summary>
/// Which answers <see cref="DnsTxtResolver"/> reports as "this name has these records, or none" and which as
/// a lookup that failed, against a name server on the loopback interface. The difference decides whether
/// the re-check of a verified domain counts a miss.
/// </summary>
public sealed class DnsTxtResolverOutcomeTests
{
    private const string Name = "_authagonal-org.acme.com";

    // Response codes (RFC 1035 section 4.1.1) and record types (section 3.2.2).
    private const int NoError = 0, FormatError = 1, ServerFailure = 2, NameError = 3, NotImplemented = 4, Refused = 5;
    private const int Ns = 2, Soa = 6, Txt = 16, Opt = 41;

    internal static DnsTxtResolver Resolver(FakeNameServer server, TimeSpan? timeout = null) =>
        new(new LookupClientOptions(server.EndPoint)
        {
            Retries = 0,
            Timeout = timeout ?? TimeSpan.FromSeconds(10),
        });

    [Fact]
    public async Task ARecordIsReturned()
    {
        var value = "authagonal-org-verify=tok";
        byte[] text = [(byte)value.Length, .. Encoding.ASCII.GetBytes(value)];
        await using var server = new FakeNameServer(NoError, [Record(Txt, text)], []);

        Assert.Equal([value], await Resolver(server).ResolveTxtAsync(Name));
    }

    [Fact]
    public async Task ANameThatDoesNotExistHasNoRecords()
    {
        await using var server = new FakeNameServer(NameError, [], [SoaRecord()]);

        Assert.Empty(await Resolver(server).ResolveTxtAsync(Name));
    }

    [Fact]
    public async Task ANameWithoutTxtRecordsHasNoRecords()
    {
        await using var server = new FakeNameServer(NoError, [], [SoaRecord()]);

        Assert.Empty(await Resolver(server).ResolveTxtAsync(Name));
    }

    [Fact]
    public async Task ANameWithoutTxtRecords_AnsweredWithNothingElse_HasNoRecords()
    {
        await using var server = new FakeNameServer(NoError, [], []);

        Assert.Empty(await Resolver(server).ResolveTxtAsync(Name));
    }

    [Fact]
    public async Task ANameWithoutTxtRecords_AnsweredWithTheZonesServersToo_HasNoRecords()
    {
        await using var server = new FakeNameServer(NoError, [], [SoaRecord(), Record(Ns, [0xC0, 0x0C])]);

        Assert.Empty(await Resolver(server).ResolveTxtAsync(Name));
    }

    [Fact]
    public async Task AReferralIsAFailedLookup()
    {
        await using var server = new FakeNameServer(NoError, [], [Record(Ns, [0xC0, 0x0C])]);

        await Assert.ThrowsAsync<DnsResponseException>(() => Resolver(server).ResolveTxtAsync(Name));
    }

    [Theory]
    [InlineData(FormatError)]
    [InlineData(ServerFailure)]
    [InlineData(NotImplemented)]
    [InlineData(Refused)]
    public async Task AServersErrorIsAFailedLookup(int responseCode)
    {
        await using var server = new FakeNameServer(responseCode, [], []);

        var failure = await Assert.ThrowsAsync<DnsResponseException>(() => Resolver(server).ResolveTxtAsync(Name));

        Assert.Equal((DnsResponseCode)responseCode, failure.Code);
    }

    [Theory]
    [InlineData(NoError, 16)] // BADVERS, whose low four bits are those of "no error"
    [InlineData(NameError, 19)]
    public async Task AnExtendedErrorInTheOptRecordIsAFailedLookup(int headerCode, int fullCode)
    {
        await using var server = new FakeNameServer(headerCode, [], [], [OptRecord(extendedCode: 1)]);

        var failure = await Assert.ThrowsAsync<DnsResponseException>(() => Resolver(server).ResolveTxtAsync(Name));

        Assert.Equal((DnsResponseCode)fullCode, failure.Code);
    }

    [Fact]
    public async Task AnOptRecordWithoutAnExtendedCodeLeavesTheAnswerAsItIs()
    {
        var value = "authagonal-org-verify=tok";
        byte[] text = [(byte)value.Length, .. Encoding.ASCII.GetBytes(value)];
        await using var server = new FakeNameServer(NoError, [Record(Txt, text)], [], [OptRecord(extendedCode: 0)]);

        Assert.Equal([value], await Resolver(server).ResolveTxtAsync(Name));
    }

    [Fact]
    public async Task NoAnswerAtAllIsAFailedLookup()
    {
        await using var server = new FakeNameServer(null, [], []);

        await Assert.ThrowsAsync<DnsResponseException>(
            () => Resolver(server, TimeSpan.FromMilliseconds(300)).ResolveTxtAsync(Name));
    }

    [Theory]
    [InlineData("a reply that cannot be read", "DnsResponseParseException")]
    [InlineData("no reply", "DnsResponseException")]
    public async Task AFailureTheDnsLibraryRaisesIsReportedByItsTypeWithNoneOfItsText(string failure, string type)
    {
        // An answer whose owner name is a compression pointer to itself. It starts where the question ends, at
        // byte 42 of a reply to a query for this name.
        byte[] ownsItself = [0xC0, 42, 0, Txt, 0, 1, 0, 0, 0, 0, 0, 2, 1, (byte)'a'];
        await using var server = new FakeNameServer(failure == "no reply" ? null : NoError, [ownsItself], []);

        var thrown = await Xunit.Record.ExceptionAsync(
            () => Resolver(server, TimeSpan.FromMilliseconds(500)).ResolveTxtAsync(Name));

        var reported = Assert.IsType<DnsResponseException>(thrown);
        Assert.Null(reported.InnerException);
        Assert.StartsWith($"The DNS lookup for {Name} failed: {type}", reported.Message);
        Assert.DoesNotContain("Max recursion", reported.ToString());
        Assert.DoesNotContain("parser error", reported.ToString());
        Assert.DoesNotContain("transient error", reported.ToString());
    }

    [Fact]
    public async Task EveryLookupAsksTheServer_HoweverLongTheRecordsTimeToLive()
    {
        var value = "authagonal-org-verify=tok";
        byte[] text = [(byte)value.Length, .. Encoding.ASCII.GetBytes(value)];
        await using var server = new FakeNameServer(NoError, [Record(Txt, text, ttl: 365 * 24 * 60 * 60)], []);
        var resolver = Resolver(server);

        Assert.Equal([value], await resolver.ResolveTxtAsync(Name));
        server.Answers = [];

        Assert.Empty(await resolver.ResolveTxtAsync(Name));
        Assert.Equal(2, server.Queries);
    }

    // ---- the server ---------------------------------------------------------------------------------

    private static void Add16(List<byte> bytes, int value)
    {
        bytes.Add((byte)(value >> 8));
        bytes.Add((byte)value);
    }

    /// <summary>A resource record owned by the question's name (a pointer to it, RFC 1035 section 4.1.4).</summary>
    private static byte[] Record(int type, byte[] data, int ttl = 60)
    {
        List<byte> record = [0xC0, 0x0C];
        Add16(record, type);
        Add16(record, 1); // class IN
        Add16(record, ttl >> 16); // TTL, 32 bits
        Add16(record, ttl);
        Add16(record, data.Length);
        record.AddRange(data);
        return [.. record];
    }

    /// <summary>
    /// An OPT record (RFC 6891 section 6.1): the root name, the payload size where the class goes, then the
    /// extended response code, version and flags where the TTL goes, and no data.
    /// </summary>
    private static byte[] OptRecord(byte extendedCode)
    {
        List<byte> record = [0];
        Add16(record, Opt);
        Add16(record, 4096);
        record.AddRange([extendedCode, 0, 0, 0]);
        Add16(record, 0);
        return [.. record];
    }

    /// <summary>MNAME and RNAME as pointers, then SERIAL, REFRESH, RETRY, EXPIRE and MINIMUM.</summary>
    private static byte[] SoaRecord() => Record(Soa, [0xC0, 0x0C, 0xC0, 0x0C, .. new byte[20]]);

    /// <summary>
    /// Answers every query the same way, bar the one name it may be told to fail; a null response code means it
    /// never answers.
    /// </summary>
    internal sealed class FakeNameServer : IAsyncDisposable
    {
        private readonly UdpClient _udp = new(new IPEndPoint(IPAddress.Loopback, 0));
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _serving;
        private int _queries;

        public FakeNameServer(int? responseCode, byte[][] answers, byte[][] authorities, byte[][]? additionals = null)
        {
            Answers = answers;
            _serving = ServeAsync(responseCode, authorities, additionals ?? []);
        }

        public IPEndPoint EndPoint => (IPEndPoint)_udp.Client.LocalEndPoint!;

        /// <summary>The answer records of the replies still to be sent.</summary>
        public byte[][] Answers { get; set; }

        /// <summary>A name whose queries are answered with a server failure and nothing else.</summary>
        public string? ServerFailureFor { get; set; }

        /// <summary>How many queries have arrived.</summary>
        public int Queries => Volatile.Read(ref _queries);

        private async Task ServeAsync(int? responseCode, byte[][] authorities, byte[][] additionals)
        {
            try
            {
                while (true)
                {
                    var query = await _udp.ReceiveAsync(_stop.Token);
                    Interlocked.Increment(ref _queries);
                    if (responseCode is not { } code) continue;
                    var reply = string.Equals(QuestionName(query.Buffer), ServerFailureFor, StringComparison.OrdinalIgnoreCase)
                        ? Reply(query.Buffer, ServerFailure, [], [], [])
                        : Reply(query.Buffer, code, Answers, authorities, additionals);
                    await _udp.SendAsync(reply, query.RemoteEndPoint, _stop.Token);
                }
            }
            catch (OperationCanceledException)
            {
                // Disposed.
            }
        }

        private static string QuestionName(byte[] query)
        {
            var labels = new List<string>();
            for (var at = 12; query[at] != 0; at += query[at] + 1)
                labels.Add(Encoding.ASCII.GetString(query, at + 1, query[at]));
            return string.Join('.', labels);
        }

        private static byte[] Reply(
            byte[] query, int responseCode, byte[][] answers, byte[][] authorities, byte[][] additionals)
        {
            var end = 12;
            while (query[end] != 0) end += query[end] + 1;
            end += 5; // the root label, QTYPE and QCLASS

            // ID, then QR and RD, then RA and the response code, then the four section counts.
            List<byte> reply = [query[0], query[1], 0x81, (byte)(0x80 | responseCode)];
            Add16(reply, 1);
            Add16(reply, answers.Length);
            Add16(reply, authorities.Length);
            Add16(reply, additionals.Length);
            reply.AddRange(query[12..end]);
            foreach (var record in answers.Concat(authorities).Concat(additionals)) reply.AddRange(record);
            return [.. reply];
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await _serving;
            _udp.Dispose();
            _stop.Dispose();
        }
    }
}
