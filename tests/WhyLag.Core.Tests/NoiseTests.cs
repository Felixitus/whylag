using WhyLag.Core.Rules;

namespace WhyLag.Core.Tests;

/// <summary>Findings and incidents that only repeated what was already known or normal for the PC.</summary>
public class NoiseTests
{
    [Theory]
    [InlineData("mstsc")]
    [InlineData("msrdc")]
    [InlineData("claude")]
    public void Remote_desktops_and_desktop_apps_are_no_games(string app) => Assert.True(GamePrograms.IsNonGame(app));

    private static SystemEvent Error(DateTimeOffset at, string provider = "CUService", int id = 39805) =>
        new(at, "Application", provider, id, EventLevel.Error, "Hotfix cycle failed");

    [Fact]
    public void An_error_logged_every_few_minutes_is_found_as_recurring()
    {
        var events = Enumerable.Range(0, 5).Select(i => Error(TestData.Start.AddMinutes(i * 6))).ToList();
        Assert.Contains(("CUService", 39805), IncidentContext.FindRecurring(events, TestData.Start.AddHours(1)));
        // Three times within a few seconds is one burst, not a habit.
        var burst = Enumerable.Range(0, 3).Select(i => Error(TestData.Start.AddSeconds(i))).ToList();
        Assert.Empty(IncidentContext.FindRecurring(burst, TestData.Start.AddHours(1)));
    }

    [Fact]
    public void A_recurring_error_at_the_moment_of_the_lag_is_not_a_finding()
    {
        var data = new TestData();
        data.Events.Add(Error(data.End.AddSeconds(-5)));
        var ctx = new IncidentContext(data.Ticks, data.Events, data.End, TriggerKind.Hotkey) { RecurringEvents = new HashSet<(string, int)> { ("CUService", 39805) } };
        Assert.DoesNotContain(RuleEngine.Evaluate(ctx), f => f.RuleId.StartsWith("events.correlated"));

        // A known serious event still counts, even when it recurs.
        data.Events.Add(new SystemEvent(data.End.AddSeconds(-4), "System", "Display", 4101, EventLevel.Warning, "driver reset"));
        ctx = new IncidentContext(data.Ticks, data.Events, data.End, TriggerKind.Hotkey) { RecurringEvents = new HashSet<(string, int)> { ("CUService", 39805), ("Display", 4101) } };
        Assert.Contains(RuleEngine.Evaluate(ctx), f => f.RuleId == "events.correlated.tdr");
    }

    [Theory]
    [InlineData(32, 36, false)] // a busy graphics driver all through the game
    [InlineData(32, 50, true)]  // clearly more than just before
    [InlineData(5, 30, true)]
    public void Driver_time_on_a_core_counts_when_above_what_the_pc_did_before(double before, double during, bool reported)
    {
        var data = new TestData();
        foreach (var t in data.Ticks) t.Set(MetricKeys.DpcTimePct, before);
        data.Last(3, t => t.Set(MetricKeys.DpcTimePct, during));
        Assert.Equal(reported, data.Analyse().Findings.Any(f => f.RuleId == "driver.latency.core"));
    }

    [Fact]
    public void The_same_problem_in_the_same_program_is_counted_instead_of_stored_again()
    {
        var store = new IncidentStore(Directory.CreateTempSubdirectory("whylag-test").FullName);
        using var recorder = new Recorder(new WhyLagSettings { AutoDetect = false }, [], [], new MachineInfo(), store);
        var repeated = new List<Incident>();
        recorder.IncidentRepeated += repeated.Add;

        Incident CaptureStall(DateTimeOffset at)
        {
            recorder.Record(3500, at.AddSeconds(-5)); // the PC froze for 3.5 seconds
            return recorder.Capture(TriggerKind.Automatic, at: at);
        }

        var start = TestData.Start;
        var first = CaptureStall(start);
        Assert.Equal(first.Id, CaptureStall(start.AddMinutes(5)).Id);
        Assert.Equal(first.Id, CaptureStall(start.AddMinutes(20)).Id);
        Assert.Equal(2, store.Load(first.Id)!.Repeats.Count);
        Assert.Equal(2, repeated.Count);

        // After the window it is stored again; a hotkey is always stored.
        Assert.NotEqual(first.Id, CaptureStall(start.AddMinutes(45)).Id);
        Assert.NotEqual(first.Id, recorder.Capture(TriggerKind.Hotkey, at: start.AddMinutes(46)).Id);
        Assert.Equal(3, store.ListIds().Count);

        // Deleted meanwhile: stored as a new incident.
        store.Delete(store.ListIds()[1]);
        var after = CaptureStall(start.AddMinutes(50));
        Assert.NotNull(store.Load(after.Id));
        Assert.Empty(after.Repeats);
    }

    [Fact]
    public void Repeats_show_in_the_csv()
    {
        var incident = new Incident { Id = "a", TriggeredAt = TestData.Start, Repeats = [TestData.Start.AddMinutes(3), TestData.Start.AddMinutes(9)] };
        var lines = IncidentCsv.Build([incident], new HashSet<string>(), ",").TrimEnd().Split(Environment.NewLine);
        Assert.StartsWith("id,time,trigger,repeats,", lines[0]);
        Assert.Contains(",Hotkey,2,", lines[1]);
    }
}
