using System.Collections.Concurrent;
using Authagonal.Core.Clustering;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Authagonal.Tests;

/// <summary>A host stopping while a re-check waits on DNS is a shutdown, and is not logged as a failure.</summary>
public sealed class OrganizationDomainRecheckShutdownTests
{
    private sealed class Leader : ILeaderElection
    {
        public bool IsLeader => true;
        public string NodeId => "node";
        public string? LeaderId => NodeId;
    }

    private sealed class Errors : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Messages { get; } = [];
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error) Messages.Enqueue($"{formatter(state, exception)} {exception}");
        }

        public void Dispose()
        {
        }
    }

    [Fact]
    public async Task AHostStoppingDuringALookup_LogsNoFailure()
    {
        // Takes every query and answers none.
        await using var server = new DnsTxtResolverOutcomeTests.FakeNameServer(null, [], []);
        var organizations = new WritableOrganizationStore();
        var verifiedAt = DateTimeOffset.UtcNow.AddDays(-400);
        await organizations.UpsertAsync(new Organization
        {
            Id = "org-a",
            Slug = "org-a",
            DisplayName = "Acme",
            Domains =
            [
                new OrganizationDomain
                {
                    Domain = "acme.com", VerificationToken = "tok", CreatedAt = verifiedAt, VerifiedAt = verifiedAt,
                },
            ],
        });
        var errors = new Errors();
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Logging.AddProvider(errors);
        builder.Services.Configure<OrganizationDomainRecheckOptions>(o => o.DelayMinutes = 0);
        builder.Services.AddSingleton<ILeaderElection>(new Leader());
        builder.Services.AddScoped(_ => new OrganizationOperations(
            organizations, new WritableOrganizationMembershipStore(), new InMemoryUserStore(),
            new RecordingAuditLogger(), DnsTxtResolverOutcomeTests.Resolver(server, TimeSpan.FromMinutes(1)),
            NullLogger<OrganizationOperations>.Instance));
        builder.Services.AddHostedService<OrganizationDomainRecheckService>();
        using var host = builder.Build();

        await host.StartAsync();
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (server.Queries == 0)
        {
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(30), "The domain was not looked up.");
            await Task.Delay(10);
        }

        var service = host.Services.GetServices<IHostedService>().OfType<OrganizationDomainRecheckService>().Single();
        await host.StopAsync();
        await Task.WhenAny(service.ExecuteTask!);

        Assert.False(service.ExecuteTask!.IsFaulted, service.ExecuteTask.Exception?.ToString());
        Assert.Empty(errors.Messages);
    }
}
