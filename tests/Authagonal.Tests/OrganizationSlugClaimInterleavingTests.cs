using Authagonal.Core.Services;

namespace Authagonal.Tests;

/// <summary>
/// The claim protocol the durable organisation stores share, run over in-memory rows under every order of
/// their steps (two creates) and many random ones (three), with failed and unacknowledged writes.
/// </summary>
public sealed class OrganizationSlugClaimInterleavingTests
{
    public enum Fault
    {
        None, OrganizationWriteFails, OrganizationWriteFailsAfterStoring, ReplaceFails, ReplaceUnacknowledged,
        InsertUnacknowledged,
    }

    /// <summary>Holds every storage step until the schedule picks it. Completing a step runs its caller, on
    /// the same thread, up to that caller's next step.</summary>
    private sealed class Scheduler
    {
        private readonly List<TaskCompletionSource> _waiting = [];

        public Task Step()
        {
            var source = new TaskCompletionSource();
            _waiting.Add(source);
            return source.Task;
        }

        public void Run(Func<int, int> pick)
        {
            while (_waiting.Count > 0)
            {
                var index = pick(_waiting.Count);
                var source = _waiting[index];
                _waiting.RemoveAt(index);
                source.SetResult();
            }
        }
    }

    private sealed class Rows
    {
        public (string OrganizationId, string Token)? Slug;
        public readonly HashSet<string> Organizations = [];
        public int Version;
    }

    private sealed class Creator(Scheduler scheduler, Rows rows, string id, Fault fault) : IOrganizationSlugRows
    {
        private Fault _fault = fault;

        private bool Take(Fault wanted)
        {
            if (_fault != wanted) return false;
            _fault = Fault.None;
            return true;
        }

        private string Claim()
        {
            var token = (++rows.Version).ToString();
            rows.Slug = (id, token);
            return token;
        }

        public async Task<string?> TryAddSlugAsync(CancellationToken ct)
        {
            await scheduler.Step();
            if (rows.Slug is not null) return null;
            var token = Claim();
            return Take(Fault.InsertUnacknowledged) ? null : token;
        }

        public async Task<(string OrganizationId, string Token)?> ReadSlugAsync(CancellationToken ct)
        {
            await scheduler.Step();
            return rows.Slug;
        }

        public async Task<string?> TryReplaceSlugAsync(string token, CancellationToken ct)
        {
            await scheduler.Step();
            if (Take(Fault.ReplaceFails)) throw new IOException("injected");
            if (rows.Slug?.Token != token) return null;
            var next = Claim();
            return Take(Fault.ReplaceUnacknowledged) ? null : next;
        }

        public async Task<bool> TryDeleteSlugAsync(string token, CancellationToken ct)
        {
            await scheduler.Step();
            if (rows.Slug?.Token != token) return false;
            rows.Slug = null;
            return true;
        }

        public async Task<bool> OrganizationExistsAsync(string organizationId, CancellationToken ct)
        {
            await scheduler.Step();
            return rows.Organizations.Contains(organizationId);
        }

        public async Task WriteOrganizationAsync(CancellationToken ct)
        {
            await scheduler.Step();
            if (Take(Fault.OrganizationWriteFails)) throw new IOException("injected");
            rows.Organizations.Add(id);
            if (Take(Fault.OrganizationWriteFailsAfterStoring)) throw new IOException("injected");
        }

        public async Task DeleteOrganizationAsync(CancellationToken ct)
        {
            await scheduler.Step();
            rows.Organizations.Remove(id);
        }

        public Task CreateAsync()
            => OrganizationSlugClaim.CreateAsync(this, "org", id, "slug", "acme", null, CancellationToken.None);
    }

    /// <summary>Runs one schedule and checks what it left behind.</summary>
    private static void RunSchedule(Fault[] faults, Func<int, int> pick, string description)
    {
        var scheduler = new Scheduler();
        var rows = new Rows();
        var tasks = faults.Select((fault, i) => new Creator(scheduler, rows, $"org_{i}", fault).CreateAsync()).ToArray();
        scheduler.Run(pick);

        Assert.All(tasks, t => Assert.True(t.IsCompleted, description));
        var winners = tasks.Select((t, i) => (t, i)).Where(x => x.t.IsCompletedSuccessfully).Select(x => $"org_{x.i}").ToList();
        var failures = faults.Count(f =>
            f is Fault.OrganizationWriteFails or Fault.OrganizationWriteFailsAfterStoring or Fault.ReplaceFails);

        Assert.True(winners.Count <= 1, $"two owners: {description}");
        Assert.True(failures > 0 || winners.Count == 1, $"no owner: {description}");
        Assert.True(rows.Organizations.SetEquals(winners), $"stray organisation rows: {description}");
        if (winners.Count == 1)
            Assert.True(rows.Slug?.OrganizationId == winners[0], $"the slug does not resolve to the owner: {description}");
        else
            Assert.True(rows.Slug is null || !rows.Organizations.Contains(rows.Slug.Value.OrganizationId), description);
    }

    /// <summary>Runs <see cref="CreateAsync"/> outside xunit's synchronization context, where a completed
    /// step continues inline and a schedule is therefore exact.</summary>
    private static Task Deterministically(Action run) => Task.Run(run);

    [Theory]
    [InlineData(Fault.None, Fault.None)]
    [InlineData(Fault.OrganizationWriteFails, Fault.None)]
    [InlineData(Fault.OrganizationWriteFailsAfterStoring, Fault.None)]
    [InlineData(Fault.ReplaceFails, Fault.None)]
    [InlineData(Fault.ReplaceUnacknowledged, Fault.None)]
    [InlineData(Fault.InsertUnacknowledged, Fault.None)]
    public Task Two_creates_in_every_order_leave_one_owner(Fault first, Fault second) => Deterministically(() =>
    {
        // Depth-first over the choices: each run records how many it had at each step, and the next run
        // advances the last step that still has one left.
        var choices = new List<(int Chosen, int Of)>();
        var schedules = 0;
        while (true)
        {
            var depth = 0;
            RunSchedule([first, second], count =>
            {
                if (depth == choices.Count) choices.Add((0, count));
                return choices[depth++].Chosen;
            }, $"schedule {schedules}: {string.Join("", choices.Select(c => c.Chosen))}");
            schedules++;

            while (choices.Count > 0 && choices[^1].Chosen == choices[^1].Of - 1) choices.RemoveAt(choices.Count - 1);
            if (choices.Count == 0) break;
            choices[^1] = (choices[^1].Chosen + 1, choices[^1].Of);
        }
        Assert.True(schedules > 20, $"only {schedules} schedules");
    });

    [Theory]
    [InlineData(Fault.None)]
    [InlineData(Fault.OrganizationWriteFails)]
    [InlineData(Fault.OrganizationWriteFailsAfterStoring)]
    [InlineData(Fault.ReplaceFails)]
    [InlineData(Fault.ReplaceUnacknowledged)]
    [InlineData(Fault.InsertUnacknowledged)]
    public Task Three_creates_in_random_orders_leave_one_owner(Fault first) => Deterministically(() =>
    {
        for (var seed = 0; seed < 20_000; seed++)
        {
            var random = new Random(seed);
            RunSchedule([first, Fault.None, Fault.None], random.Next, $"seed {seed}");
        }
    });
}
