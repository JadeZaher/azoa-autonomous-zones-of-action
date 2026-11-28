using System.Text.Json;
using AZOA.WebAPI.Models.Kyc;
using AZOA.WebAPI.Observability;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Providers.Stores.Surreal;
using AZOA.WebAPI.Services.Kyc;
using FluentAssertions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using SurrealForge.Client;
using SurrealForge.Client.Connection;
using SurrealForge.Client.Query;

namespace AZOA.WebAPI.IntegrationTests.Persistence.Surreal;

/// <summary>
/// Migration 20261127_120000 over a POPULATED pre-PR database (the CI schema job only proves an empty one), the
/// readiness gate on both sides of it, and the writer self-heal for rows an older build writes during a rolling deploy.
/// </summary>
public sealed class KycScreeningSequenceMigrationTests : IAsyncLifetime
{
    private const string Migration = "20261127_120000__add_didit_provider_and_aml_screening_source.surql";
    private readonly string _namespace = $"test{Guid.NewGuid():N}";
    private readonly string _user = Guid.NewGuid().ToString("N");
    private ISurrealConnection _connection = null!;
    private ISurrealExecutor _executor = null!;

    public async Task InitializeAsync()
    {
        // The pre-PR schema: the frozen goldens of the tables this migration evolves.
        var baselines = string.Join(";\n", new[] { "kyc_submission", "kyc_identity", "kyc_screening_result", "kyc_screening_monitor" }
            .Select(table => File.ReadAllText(Path.Combine(SurrealDir(), "CompatibilityBaselines", table + ".surql"))));
        await SurrealTestSchema.BootstrapWithExtraAsync(_namespace, baselines, "kyc_authority_guard");
        _connection = new SurrealDbNetConnection(new SurrealConnectionOptions { Endpoint = SurrealTestDefaults.Endpoint,
            Namespace = _namespace, Database = "test", User = SurrealTestDefaults.User, Password = SurrealTestDefaults.Password });
        _executor = new DefaultSurrealExecutor(_connection);
    }

    public async Task DisposeAsync() { _connection.Dispose(); await SurrealTestSchema.DropAsync(_namespace); }

    [Fact]
    public async Task Migration_over_populated_pre_PR_data_succeeds_is_rerunnable_and_keeps_the_old_order()
    {
        (await Readiness()).Status.Should().Be(HealthStatus.Unhealthy, "this build must not serve on the pre-PR schema");
        var at = new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);
        // Lineage-less rows (operator queries): several, all (NONE, NONE) in the new index.
        foreach (var id in new[] { "free1", "free2", "free3" }) await Row(id, null, at, at, "NO_HIT", "v1");
        // L1: an Identomat history with an operator verdict and a screened_at tie broken by created_date.
        await Row("l1a", "L1", at, at, "NO_HIT", "v1");
        await Row("l1c", "L1", at.AddHours(1), at.AddHours(2), "MANUAL_REVIEW", "v1");
        await Row("l1b", "L1", at.AddHours(1), at.AddHours(1), "HIT", "v1");
        await Row("l1d", "L1", at.AddHours(2), at.AddHours(2), "NO_HIT", KycAmlStreams.OperatorPolicyVersion);
        // L2: a full tie on screened_at AND created_date, broken by id.
        await Row("l2y", "L2", at, at, "NO_HIT", "v1");
        await Row("l2x", "L2", at, at, "HIT", "v1");

        await ApplyMigrationAsync();
        // Re-runnable. The second pass runs WITH the new UNIQUE index, where SurrealDB 3.2.0 answers `lineage_key != NONE`
        // with NONE rows too (index planner); the migration uses type::is_string, which this pass proves.
        await ApplyMigrationAsync();

        (await Sequences("L1")).Should().Equal(("l1a", 1L), ("l1b", 2L), ("l1c", 3L), ("l1d", 4L));
        (await Sequences("L2")).Should().Equal(("l2x", 1L), ("l2y", 2L));
        var free = await RunScriptAsync("SELECT VALUE [id, sequence] FROM kyc_screening_result WHERE lineage_key = NONE");
        free.Should().Contain("free1").And.Contain("free2").And.Contain("free3");
        free.Should().NotMatchRegex(@"free\d"",\s*\d", free);
        var operatorRow = await _executor.QuerySingleAsync<KycScreeningResult>(SurrealQuery<KycScreeningResult>.Key("l1d"));
        operatorRow!.ScreeningSource.Should().BeNull("an operator verdict is not Identomat evidence");
        (await _executor.QuerySingleAsync<KycScreeningResult>(SurrealQuery<KycScreeningResult>.Key("l1a")))!.ScreeningSource.Should().Be("identomat");
        (await Readiness()).Status.Should().Be(HealthStatus.Healthy);
    }

    [Fact]
    public async Task An_old_build_row_written_after_the_migration_is_healed_by_the_next_write_and_by_the_maintenance_script()
    {
        var at = DateTimeOffset.UtcNow;
        await Row("old1", "L3", at, at, "NO_HIT", "v1");
        await ApplyMigrationAsync();
        // Rolling-deploy window: the previous build writes without a sequence into a sequenced lineage.
        await Row("straggler", "L3", at.AddMinutes(-30), at, "HIT", "v1");
        (await Sequences("L3")).Should().Contain(("straggler", 0L), "unsequenced until healed");

        var store = new SurrealKycScreeningStore(_executor);
        var saved = await store.SaveResultAsync(new KycScreeningResult { Id = "new1", SubjectUserId = _user, LineageKey = "L3",
            Decision = KycScreeningDecision.NO_HIT, PolicyVersion = "v1", ScreeningSource = "didit", ScreenedAt = at, CreatedDate = at });

        saved.IsError.Should().BeFalse(saved.Message);
        (await Sequences("L3")).Should().Equal(("old1", 1L), ("straggler", 2L), ("new1", 3L));
        (await Marked("straggler")).Should().BeTrue("it is older than the sequenced head it was numbered above");

        await Row("straggler2", "L3", at, at, "HIT", "v1");
        await RunScriptAsync(File.ReadAllText(Path.Combine(SurrealDir(), "Maintenance", "resequence_kyc_screening_result.surql")));
        await RunScriptAsync(File.ReadAllText(Path.Combine(SurrealDir(), "Maintenance", "resequence_kyc_screening_result.surql")));
        (await Sequences("L3")).Should().Equal(("old1", 1L), ("straggler", 2L), ("new1", 3L), ("straggler2", 4L));
        (await Marked("straggler2")).Should().BeFalse("it is not older than the head it was numbered above");
    }

    [Fact]
    public async Task A_decision_over_a_moved_lineage_head_aborts_inside_the_transaction()
    {
        await ApplyMigrationAsync();
        var store = new SurrealKycScreeningStore(_executor);
        var at = DateTimeOffset.UtcNow;
        var first = await store.SaveResultAsync(new KycScreeningResult { Id = "h1", SubjectUserId = _user, LineageKey = "L4",
            Decision = KycScreeningDecision.MANUAL_REVIEW, PolicyVersion = "v1", ScreenedAt = at, CreatedDate = at });
        (await store.SaveResultAsync(new KycScreeningResult { Id = "h2", SubjectUserId = _user, LineageKey = "L4",
            Decision = KycScreeningDecision.HIT, PolicyVersion = "didit-aml-status-v1", ScreeningSource = "didit", ScreenedAt = at, CreatedDate = at })).IsError.Should().BeFalse();

        var clear = await store.SaveResultIfLineageHeadAsync(new KycScreeningResult { Id = "op", SubjectUserId = _user, LineageKey = "L4",
            Decision = KycScreeningDecision.NO_HIT, PolicyVersion = KycAmlStreams.OperatorPolicyVersion, ScreenedAt = at, CreatedDate = at },
            first.Result!.Sequence!.Value);

        clear.Code.Should().Be(KycScreeningErrorCodes.LineageChanged);
        (await Sequences("L4")).Select(row => row.Id).Should().Equal("h1", "h2");
    }

    [Fact]
    public async Task An_unseen_unsequenced_vendor_hit_aborts_an_operator_clear_until_the_operator_reloads()
    {
        await ApplyMigrationAsync();
        var store = new SurrealKycScreeningStore(_executor);
        var at = DateTimeOffset.UtcNow;
        var review = await store.SaveResultAsync(new KycScreeningResult { Id = "r1", SubjectUserId = _user, LineageKey = "L5",
            Decision = KycScreeningDecision.MANUAL_REVIEW, PolicyVersion = "v1", ScreenedAt = at, CreatedDate = at });
        var seenHead = review.Result!.Sequence!.Value;
        await Row("oldpodhit", "L5", at, at, "HIT", "didit-aml-status-v1"); // an older build: no sequence

        var stale = await store.SaveResultIfLineageHeadAsync(OperatorClear("op1", at), seenHead);

        stale.Code.Should().Be(KycScreeningErrorCodes.LineageChanged);
        var userId = Guid.ParseExact(_user, "N");

        // The refusal itself healed the unseen row, so the reload shows it and the operator can decide over it.
        var reloaded = await KycAmlStreams.ReadAsync(store, userId, null, "L5", default);
        reloaded.Result.Effective.Should().Be(KycScreeningDecision.HIT);
        reloaded.Result.Latest!.Id.Should().EndWith("oldpodhit");
        (await store.SaveResultIfLineageHeadAsync(OperatorClear("op2", at), reloaded.Result.Latest!.Sequence!.Value)).IsError.Should().BeFalse();
        (await KycAmlStreams.ReadAsync(store, userId, null, "L5", default)).Result.Effective.Should().Be(KycScreeningDecision.NO_HIT);
    }

    [Fact]
    public async Task An_in_flight_old_pod_clear_healed_above_a_newer_hit_does_not_clear_the_gate()
    {
        await ApplyMigrationAsync();
        var store = new SurrealKycScreeningStore(_executor);
        var at = DateTimeOffset.UtcNow;
        (await store.SaveResultAsync(new KycScreeningResult { Id = "hit", SubjectUserId = _user, LineageKey = "L6", Decision = KycScreeningDecision.HIT,
            PolicyVersion = "didit-aml-status-v1", ScreeningSource = "didit", ScreenedAt = at, CreatedDate = at })).IsError.Should().BeFalse();
        // The old pod's operator Clear was decided a minute EARLIER (over older evidence) but commits after the HIT, unsequenced.
        await Row("oldclear", "L6", at.AddMinutes(-1), at, "NO_HIT", KycAmlStreams.OperatorPolicyVersion);
        (await store.SaveResultAsync(new KycScreeningResult { Id = "next", SubjectUserId = _user, LineageKey = "L6", Decision = KycScreeningDecision.HIT,
            PolicyVersion = "didit-aml-status-v1", ScreeningSource = "didit", ScreenedAt = at, CreatedDate = at })).IsError.Should().BeFalse();

        (await Marked("oldclear")).Should().BeTrue();
        var lineage = (await store.GetLineageResultsAsync(Guid.ParseExact(_user, "N"), null, "L6")).Result!;
        lineage.Select(row => row.Id.Split(':').Last()).Should().Equal("hit", "oldclear", "next");
        KycAmlStreams.Effective(lineage).Should().NotBe(KycScreeningDecision.NO_HIT);
        KycAmlStreams.Effective(lineage.Take(2).ToList()).Should().Be(KycScreeningDecision.MANUAL_REVIEW,
            "even as the newest row, a clear healed above newer evidence is not a clear");
    }

    private async Task<bool> Marked(string id)
        => (await _executor.QuerySingleAsync<KycScreeningResult>(SurrealQuery<KycScreeningResult>.Key(id)))!.HealedOutOfOrder == true;

    private KycScreeningResult OperatorClear(string id, DateTimeOffset at) => new()
    {
        Id = id, SubjectUserId = _user, LineageKey = "L5", Decision = KycScreeningDecision.NO_HIT,
        PolicyVersion = KycAmlStreams.OperatorPolicyVersion, ScreenedAt = at, CreatedDate = at,
    };

    private async Task<HealthCheckResult> Readiness()
        => await new KycSchemaReadinessHealthCheck(_executor).CheckHealthAsync(new HealthCheckContext());

    private Task<string> Row(string id, string? lineage, DateTimeOffset screened, DateTimeOffset created, string decision, string policy)
        => RunScriptAsync($"CREATE kyc_screening_result:{id} SET subject_user_id = type::record('user', '{_user}'), lineage_key = "
            + (lineage is null ? "NONE" : $"'{lineage}'")
            + $", score_threshold = 0, decision = '{decision}', top_score = 0, hit_count = 0, policy_version = '{policy}', results_truncated = false,"
            + $" screened_at = d'{screened.UtcDateTime:O}', created_date = d'{created.UtcDateTime:O}'");

    private async Task ApplyMigrationAsync() => await RunScriptAsync(File.ReadAllText(Path.Combine(SurrealDir(), "Migrations", Migration)));

    private async Task RunAsync(string surql) => (await _executor.ExecuteAsync(SurrealQuery.Of(surql))).EnsureAllOk();

    // Whole files go through /sql exactly as the deploy tool sends them (multi-statement, LET/FOR/transactions).
    private async Task<string> RunScriptAsync(string surql)
    {
        using var client = new HttpClient { BaseAddress = new Uri(SurrealTestDefaults.Endpoint) };
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{SurrealTestDefaults.User}:{SurrealTestDefaults.Password}")));
        client.DefaultRequestHeaders.Add("Surreal-NS", _namespace);
        client.DefaultRequestHeaders.Add("Surreal-DB", "test");
        client.DefaultRequestHeaders.Add("Accept", "application/json");
        using var response = await client.PostAsync("/sql", new StringContent(surql, System.Text.Encoding.UTF8, "text/plain"));
        var body = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue(body);
        body.Should().NotContain("\"status\":\"ERR\"", body);
        return body;
    }

    private async Task<List<(string Id, long Sequence)>> Sequences(string lineage)
        => (await _executor.QueryAsync<KycScreeningResult>(SurrealQuery<KycScreeningResult>.From().Where(row => row.LineageKey == lineage)))
            .Select(row => (row.Id.Contains(':') ? row.Id[(row.Id.IndexOf(':') + 1)..] : row.Id, row.Sequence ?? 0L))
            .OrderBy(row => row.Item2 == 0 ? long.MaxValue : row.Item2).ThenBy(row => row.Item1, StringComparer.Ordinal).ToList();

    private static string SurrealDir()
    {
        for (var dir = AppContext.BaseDirectory; dir != null; dir = Directory.GetParent(dir)?.FullName)
        {
            var candidate = Path.Combine(dir, "Persistence", "SurrealDb");
            if (Directory.Exists(Path.Combine(candidate, "Migrations"))) return candidate;
        }
        throw new DirectoryNotFoundException("Persistence/SurrealDb not found from " + AppContext.BaseDirectory);
    }
}
