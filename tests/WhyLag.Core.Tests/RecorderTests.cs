namespace WhyLag.Core.Tests;

public class RecorderTests
{
    private sealed class Source(int failFirst = 0) : IMetricSource
    {
        public int Calls { get; private set; }
        public string Name => "test source";
        public void Start() { }
        public void Dispose() { }

        public void Collect(Tick tick)
        {
            if (++Calls <= failFirst) throw new InvalidOperationException("broken");
            tick.Set(MetricKeys.CpuTotal, 10);
        }
    }

    private static readonly DateTimeOffset T0 = TestData.Start;

    private static Recorder Create(IMetricSource source, IncidentStore? store = null) =>
        new(new WhyLagSettings { AutoDetect = true }, [source], [], new MachineInfo(), store);

    private static string TempDir() => Directory.CreateTempSubdirectory("whylag-test").FullName;

    [Fact]
    public void Sleep_is_not_a_freeze()
    {
        using var recorder = Create(new Source());
        recorder.Record(3_600_000, T0);
        Assert.Equal(0, recorder.LatestTick!.Get(MetricKeys.TickGapMs));
    }

    [Fact]
    public void Short_gap_is_recorded()
    {
        using var recorder = Create(new Source());
        recorder.Record(2500, T0);
        Assert.Equal(2500, recorder.LatestTick!.Get(MetricKeys.TickGapMs));
    }

    [Fact]
    public void Failing_source_is_tried_again_and_recovers()
    {
        var source = new Source(failFirst: 6);
        using var recorder = Create(source);
        for (var i = 0; i < 5; i++) recorder.Record(0, T0.AddSeconds(i));
        Assert.Equal(5, source.Calls);

        // Stopped for now, but not for good.
        for (var i = 5; i < 200; i++) recorder.Record(0, T0.AddSeconds(i));
        Assert.True(source.Calls > 6);
        Assert.Equal(10, recorder.LatestTick!.Get(MetricKeys.CpuTotal));
    }

    [Fact]
    public async Task Recording_survives_an_exception_in_a_listener()
    {
        var errors = 0;
        using var recorder = Create(new Source());
        recorder.TickRecorded += _ => throw new InvalidOperationException("listener");
        recorder.Failed += _ => Interlocked.Increment(ref errors);
        recorder.Start();
        await Task.Delay(TimeSpan.FromSeconds(3.5));
        Assert.True(recorder.BufferedSeconds >= 2, $"only {recorder.BufferedSeconds} seconds recorded");
        Assert.True(errors >= 2);
    }

    [Fact]
    public async Task Automatic_capture_that_cannot_write_is_reported_and_recording_goes_on()
    {
        var blocked = Path.Combine(TempDir(), "file");
        File.WriteAllText(blocked, "not a folder");
        var failed = new TaskCompletionSource<Exception>();
        using var recorder = Create(new Source(), new IncidentStore(blocked));
        recorder.Failed += ex => failed.TrySetResult(ex);

        recorder.Record(2500, T0); // a stall starts an automatic incident after a short delay
        for (var i = 1; i <= 12; i++) recorder.Record(0, T0.AddSeconds(i));

        await failed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        recorder.Record(0, T0.AddSeconds(13));
        Assert.Equal(T0.AddSeconds(13), recorder.LatestTick!.Timestamp);
    }

    [Fact]
    public void Paused_recorder_reports_it()
    {
        using var recorder = Create(new Source());
        recorder.Paused = true;
        Assert.True(recorder.Paused);
    }
}

public class StoreTests
{
    private static Incident Saved(IncidentStore store, string id, DateTimeOffset at)
    {
        var data = new TestData(30);
        var incident = new Incident { Id = id, TriggeredAt = at, Ticks = data.Ticks, Note = "note", Findings = [new Finding { RuleId = "r", Title = "t" }] };
        store.Save(incident);
        return incident;
    }

    [Fact]
    public void Prune_removes_automatic_incidents_first()
    {
        var store = new IncidentStore(Directory.CreateTempSubdirectory("whylag-test").FullName);
        foreach (var id in new[] { "20260101-100000-hotkey", "20260102-100000-automatic", "20260103-100000-automatic", "20260104-100000-manual", "20260105-100000-automatic" })
            Saved(store, id, TestData.Start);

        store.Prune(3);

        Assert.Equal(["20260105-100000-automatic", "20260104-100000-manual", "20260101-100000-hotkey"], store.ListIds());
    }

    [Fact]
    public void Prune_touches_personal_reports_when_nothing_else_is_left()
    {
        var store = new IncidentStore(Directory.CreateTempSubdirectory("whylag-test").FullName);
        foreach (var id in new[] { "20260101-100000-hotkey", "20260102-100000-hotkey" }) Saved(store, id, TestData.Start);
        store.Prune(1);
        Assert.Equal(["20260102-100000-hotkey"], store.ListIds());
    }

    [Fact]
    public void Summaries_contain_findings_but_no_recorded_data()
    {
        var store = new IncidentStore(Directory.CreateTempSubdirectory("whylag-test").FullName);
        Saved(store, "20260101-100000-hotkey", TestData.Start);

        var summary = Assert.Single(store.LoadSummaries());

        Assert.Equal("note", summary.Note);
        Assert.Equal("t", Assert.Single(summary.Findings).Title);
        Assert.Equal("game", summary.Ticks[^1].ForegroundProcess);
        Assert.Empty(summary.Ticks[^1].Metrics);
        Assert.Empty(summary.Ticks[^1].TopProcesses);
    }

    [Fact]
    public void Broken_files_are_skipped_in_summaries()
    {
        var store = new IncidentStore(Directory.CreateTempSubdirectory("whylag-test").FullName);
        Saved(store, "20260101-100000-hotkey", TestData.Start);
        File.WriteAllText(store.PathFor("20260102-100000-hotkey"), "{ broken");
        Assert.Single(store.LoadSummaries());
    }

    [Fact]
    public void Session_names_become_safe_file_names_and_the_folder_stays_bounded()
    {
        var dir = Directory.CreateTempSubdirectory("whylag-test").FullName;
        var store = new SessionStore(dir);
        store.Save(new GameSession { Id = @"20260101-100000-..\..\evil", App = "x" });
        Assert.Equal(dir, Path.GetDirectoryName(Assert.Single(Directory.GetFiles(dir))));

        for (var i = 0; i < 310; i++) store.Save(new GameSession { Id = $"20260102-{i:000000}-game", App = "x" });
        Assert.Equal(300, Directory.GetFiles(dir).Length);
    }

    [Fact]
    public void Broken_session_files_are_skipped()
    {
        var dir = Directory.CreateTempSubdirectory("whylag-test").FullName;
        File.WriteAllText(Path.Combine(dir, "x.json"), "{ broken");
        Assert.Empty(new SessionStore(dir).LoadAll());
    }
}

public class DetectionTests
{
    private static Tick Ping(int second, double ms, double idle, bool? fullscreen = false)
    {
        var t = new Tick { Timestamp = TestData.Start.AddSeconds(second), ForegroundFullscreen = fullscreen };
        t.Set(MetricKeys.PingTargetMs, ms);
        t.Set(MetricKeys.InputIdleSeconds, idle);
        return t;
    }

    private static SpikeSignal? SpikeAfterCalm(double idle, bool? fullscreen)
    {
        var detector = new SpikeDetector();
        for (var i = 0; i < 40; i++) detector.Feed(Ping(i, 30 + i % 5, idle, fullscreen));
        return detector.Feed(Ping(40, 220, idle, fullscreen));
    }

    [Fact]
    public void Ping_spike_counts_while_someone_is_at_the_pc() => Assert.NotNull(SpikeAfterCalm(idle: 10, fullscreen: false));

    [Fact]
    public void Ping_spike_is_ignored_when_nobody_is_there() => Assert.Null(SpikeAfterCalm(idle: 3600, fullscreen: false));

    [Fact]
    public void Ping_spike_counts_during_a_game_played_with_a_controller() => Assert.NotNull(SpikeAfterCalm(idle: 3600, fullscreen: true));

    [Fact]
    public void Stall_counts_even_when_nobody_is_there()
    {
        var t = Ping(0, 30, 3600);
        t.Set(MetricKeys.TickGapMs, 2500);
        Assert.Equal(MetricKeys.TickGapMs, new SpikeDetector().Feed(t)?.Metric);
    }

    private static Tick Frame(int second, string app)
    {
        var t = new Tick { Timestamp = TestData.Start.AddSeconds(second), FrameApp = app, ForegroundProcess = app, ForegroundFullscreen = true };
        t.Set(MetricKeys.FramesFps, 60);
        t.Set(MetricKeys.FramesMedianMs, 16);
        t.Set(MetricKeys.FramesMaxMs, 20);
        return t;
    }

    private static GameSession? Played(string app)
    {
        var tracker = new SessionTracker();
        for (var i = 0; i < 600; i++) tracker.Feed(Frame(i, app));
        var idle = new Tick { Timestamp = TestData.Start.AddSeconds(800) };
        return tracker.Feed(idle);
    }

    [Theory]
    [InlineData("brave")]
    [InlineData("Discord")]
    public void Browsers_and_chat_programs_are_no_gaming_sessions(string app) => Assert.Null(Played(app));

    [Fact]
    public void Games_are_sessions() => Assert.Equal("deadlock", Played("deadlock")?.App);
}

public class ReportSafetyTests
{
    [Theory]
    [InlineData(@"Faulting file C:\Users\Jo\AppData\app.dll", @"Faulting file C:\Users\<redacted>\AppData\app.dll")]
    [InlineData(@"c:\users\Some One\x", @"c:\users\<redacted>\x")]
    [InlineData(@"D:\Games\x", @"D:\Games\x")]
    public void Profile_paths_lose_the_account(string text, string expected) => Assert.Equal(expected, ReportBuilder.Anonymize(text));

    [Fact]
    public void Current_user_and_machine_are_removed()
    {
        var text = ReportBuilder.Anonymize($"{Environment.MachineName} {Environment.UserName}".ToUpperInvariant());
        if (Environment.MachineName.Length >= 3) Assert.DoesNotContain(Environment.MachineName.ToUpperInvariant(), text);
    }

    [Fact]
    public void Html_report_cannot_run_anything_from_incident_text()
    {
        var incident = new TestData().Analyse();
        incident.Note = "<script>alert(1)</script>";
        incident.Events.Add(new SystemEvent(TestData.Start, "System", "<img src=x onerror=alert(1)>", 1, EventLevel.Error, "\"><script>"));

        var html = HtmlReport.Build(incident);

        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<img", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("default-src 'none'", html);
    }

    private static Incident Remote(string id, DateTimeOffset at, string rule = ProviderReport.RemoteRule) => new()
    {
        Id = id,
        TriggeredAt = at,
        Findings = [new Finding { RuleId = rule, Title = "t", Evidence = [new Evidence("E1", at, $@"Ping 200 ms C:\Users\Jo\x")] }],
    };

    [Fact]
    public void Provider_report_lists_only_moments_behind_the_router()
    {
        var now = TestData.Start;
        var text = ProviderReport.Markdown(
        [
            Remote("a", now.AddDays(-1)),
            Remote("b", now.AddDays(-1).AddHours(-1)),
            Remote("c", now.AddDays(-2), "net.local"),
            Remote("d-demo", now.AddDays(-2)),
            Remote("e", now.AddDays(-60)),
        ], now);

        Assert.Equal(2, text.Split("Ping 200 ms").Length - 1);
        Assert.DoesNotContain(@"\Jo\", text);
    }

    [Fact]
    public void Provider_report_without_moments_says_so() =>
        Assert.Contains(Localization.Loc.T("provider.none"), ProviderReport.Markdown([], TestData.Start));
}

public class PinTests
{
    private static IncidentStore StoreWith(params string[] ids)
    {
        var store = new IncidentStore(Directory.CreateTempSubdirectory("whylag-test").FullName);
        foreach (var id in ids) store.Save(new Incident { Id = id, TriggeredAt = TestData.Start });
        return store;
    }

    [Fact]
    public void Pinned_incidents_survive_pruning()
    {
        var store = StoreWith("20260101-100000-automatic", "20260102-100000-hotkey", "20260103-100000-automatic", "20260104-100000-automatic");
        store.SetPinned("20260101-100000-automatic", true);

        store.Prune(2); // two must go: the automatic ones first, but never the pinned one

        Assert.Equal(["20260102-100000-hotkey", "20260101-100000-automatic"], store.ListIds());
    }

    [Fact]
    public void Pin_can_be_removed_and_goes_with_the_incident()
    {
        var store = StoreWith("20260101-100000-hotkey", "20260102-100000-hotkey");
        store.SetPinned("20260101-100000-hotkey", true);
        store.SetPinned("20260102-100000-hotkey", true);
        store.SetPinned("20260102-100000-hotkey", false);
        Assert.Equal(["20260101-100000-hotkey"], store.Pinned());

        store.Delete("20260101-100000-hotkey");
        Assert.Empty(store.Pinned());
        Assert.Equal(["20260102-100000-hotkey"], store.ListIds());
    }

    [Fact]
    public void Pin_list_ignores_anything_that_is_not_an_incident_id()
    {
        var store = StoreWith("20260101-100000-hotkey");
        File.WriteAllLines(Path.Combine(store.Directory, "pinned.txt"), [@"..\..\other", "20260101-100000-hotkey", ""]);
        Assert.Equal(["20260101-100000-hotkey"], store.Pinned());
        store.SetPinned(@"..\evil", true);
        Assert.Equal(["20260101-100000-hotkey"], store.Pinned());
    }
}

public class SessionBaselineTests
{
    private static GameSession Session(int day, double fps, double low, int hitches, string app = "game") => new()
    {
        Id = $"{day}",
        App = app,
        Start = TestData.Start.AddDays(day),
        End = TestData.Start.AddDays(day).AddHours(1),
        AverageFps = fps,
        LowFps = low,
        Hitches = hitches,
    };

    private static readonly GameSession[] History = [Session(1, 200, 100, 2), Session(2, 210, 96, 3), Session(3, 190, 104, 2), Session(1, 60, 30, 20, "other")];

    private static SessionVerdict Verdict(GameSession s) => SessionBaseline.Compare(s, [.. History, s]).Verdict;

    [Fact]
    public void Needs_three_earlier_sessions_of_the_same_game()
    {
        Assert.Equal(SessionVerdict.NoHistory, SessionBaseline.Compare(History[2], History).Verdict);
        Assert.Equal(SessionVerdict.NoHistory, Verdict(Session(5, 60, 30, 20, "other")));
    }

    [Fact]
    public void Compares_with_the_medians_of_the_same_game()
    {
        var usual = SessionBaseline.Compare(Session(5, 200, 100, 2), History);
        Assert.Equal((3, 200, 100, 2), (usual.Earlier, usual.UsualFps, usual.UsualLowFps, usual.UsualHitchesPerHour));
        Assert.Equal(SessionVerdict.Usual, usual.Verdict);
    }

    [Theory]
    [InlineData(170, 100, 2)] // average fps down
    [InlineData(200, 70, 2)] // 1 % low down
    [InlineData(200, 100, 9)] // many more hitches
    public void Worse(double fps, double low, int hitches) => Assert.Equal(SessionVerdict.Worse, Verdict(Session(5, fps, low, hitches)));

    [Fact]
    public void Better() => Assert.Equal(SessionVerdict.Better, Verdict(Session(5, 240, 120, 1)));

    [Fact]
    public void More_fps_with_many_more_hitches_is_not_better() => Assert.Equal(SessionVerdict.Worse, Verdict(Session(5, 240, 120, 12)));
}

public class FeedbackTests
{
    private static Incident Two(bool? first = null, bool? second = null) => new()
    {
        Id = "20260101-100000-hotkey",
        TriggeredAt = TestData.Start,
        Findings =
        [
            new Finding { Id = "F1", RuleId = "a", Title = "first", Confidence = 0.9, Confirmed = first, Evidence = [new Evidence("E1", TestData.Start, @"C:\Users\Jo\x used 97 %")] },
            new Finding { Id = "F2", RuleId = "b", Title = "second", Confidence = 0.6, Confirmed = second },
        ],
    };

    [Fact]
    public void Without_an_answer_the_first_finding_is_the_cause() => Assert.Equal("first", ReportBuilder.Top(Two())!.Title);

    [Fact]
    public void A_finding_that_was_ruled_out_is_not_the_cause() => Assert.Equal("second", ReportBuilder.Top(Two(first: false))!.Title);

    [Fact]
    public void A_confirmed_finding_comes_first() => Assert.Equal("second", ReportBuilder.Top(Two(second: true))!.Title);

    [Fact]
    public void Nothing_is_left_when_everything_was_ruled_out() => Assert.Null(ReportBuilder.Top(Two(false, false)));

    [Fact]
    public void The_answer_is_saved_with_the_incident_and_read_in_summaries()
    {
        var store = new IncidentStore(Directory.CreateTempSubdirectory("whylag-test").FullName);
        store.Save(Two(first: false));
        Assert.False(store.LoadSummaries()[0].Findings[0].Confirmed);
        Assert.Null(store.Load("20260101-100000-hotkey")!.Findings[1].Confirmed);
    }

    [Fact]
    public void Ruled_out_findings_form_no_pattern()
    {
        Incident At(int day, bool? confirmed) => new()
        {
            Id = $"2026010{day}-100000-hotkey",
            TriggeredAt = TestData.Start.AddDays(day),
            Findings = [new Finding { Id = "F1", RuleId = "a", Title = "t", Confidence = 0.9, Confirmed = confirmed }],
        };
        Assert.Single(PatternAnalyzer.Find([At(1, null), At(2, null), At(3, true)]));
        Assert.Empty(PatternAnalyzer.Find([At(1, null), At(2, null), At(3, false)]));
    }

    [Fact]
    public void Short_summary_names_the_cause_and_hides_the_account()
    {
        var text = ReportBuilder.Short(Two());
        Assert.Contains("first", text);
        Assert.Contains("second", text);
        Assert.DoesNotContain(@"\Jo\", text);
        Assert.True(text.Split('\n').Length <= 6);
        Assert.DoesNotContain("first", ReportBuilder.Short(Two(first: false)).Split('\n')[1]);
    }
}

public class MarkerTests
{
    private static MarkerStore Store() => new(Path.Combine(Directory.CreateTempSubdirectory("whylag-test").FullName, "markers.json"));

    [Fact]
    public void Markers_are_saved_newest_first_and_can_be_removed()
    {
        var store = Store();
        var a = store.Add("old driver", TestData.Start)!;
        store.Add("new router", TestData.Start.AddDays(2));
        Assert.Equal(["new router", "old driver"], store.Load().Select(m => m.Text));
        store.Remove(a.Id);
        Assert.Equal("new router", Assert.Single(store.Load()).Text);
    }

    [Fact]
    public void Text_is_cleaned_and_limited()
    {
        var store = Store();
        Assert.Null(store.Add("  \r\n ", TestData.Start));
        Assert.Equal("a b", store.Add(" a\r\n b ", TestData.Start)!.Text.Replace("  ", " "));
        Assert.Equal(MarkerStore.MaxTextLength, store.Add(new string('x', 500), TestData.Start)!.Text.Length);
    }

    [Fact]
    public void A_broken_file_gives_no_markers_and_can_be_written_again()
    {
        var store = Store();
        File.WriteAllText(store.File, "{ broken");
        Assert.Empty(store.Load());
        Assert.NotNull(store.Add("x", TestData.Start));
        Assert.Single(store.Load());
    }

    [Fact]
    public void A_marker_is_always_reported_with_the_counts_around_it()
    {
        var now = TestData.Start.AddDays(20);
        var at = now.AddDays(-3);
        var incidents = new[] { -9.0, -8, -5, -4, -1 }.Select((d, n) => new Incident { Id = $"i{n}", TriggeredAt = now.AddDays(d) }).ToList();

        var impact = Assert.Single(ChangeAnalyzer.Compare([new Marker("m", at, "new driver").AsChange()], incidents, now));

        Assert.Equal(("m", 4, 1), (impact.Change.MarkerId, impact.Before, impact.After));
        Assert.Equal(3, impact.DaysAfter, 3);
    }

    [Fact]
    public void A_marker_is_reported_without_any_incident() =>
        Assert.Single(ChangeAnalyzer.Compare([new Marker("m", TestData.Start, "x").AsChange()], [], TestData.Start.AddDays(1)));
}

public class ReviewFixTests
{
    private sealed class Broken(string name) : IMetricSource
    {
        public int Calls { get; private set; }
        public string Name => name;
        public void Start() { }
        public void Dispose() { }
        public void Collect(Tick tick)
        {
            Calls++;
            throw new InvalidOperationException("broken");
        }
    }

    [Fact]
    public void Every_failed_source_is_tried_again()
    {
        Broken a = new("a"), b = new("b"), c = new("c");
        using var recorder = new Recorder(new WhyLagSettings { AutoDetect = false }, [a, b, c], [], new MachineInfo());
        for (var i = 0; i < 600; i++) recorder.Record(0, TestData.Start.AddSeconds(i));
        // five tries at the start, then one per minute
        Assert.All([a, b, c], s => Assert.InRange(s.Calls, 14, 16));
    }

    private sealed class ThrowingRule : WhyLag.Core.Rules.IRule
    {
        public string Id => "broken.rule";
        public Finding? Evaluate(WhyLag.Core.Rules.IncidentContext ctx) => throw new InvalidOperationException("boom");
    }

    private sealed class FineRule : WhyLag.Core.Rules.IRule
    {
        public string Id => "fine";
        public Finding? Evaluate(WhyLag.Core.Rules.IncidentContext ctx) => new() { RuleId = Id, Title = "ok", Confidence = 0.5 };
    }

    [Fact]
    public void A_failing_rule_is_reported_and_the_others_still_run()
    {
        var errors = new List<Exception>();
        var ctx = new WhyLag.Core.Rules.IncidentContext([], [], TestData.Start, TriggerKind.Hotkey);
        var findings = WhyLag.Core.Rules.RuleEngine.Evaluate(ctx, [new ThrowingRule(), new FineRule()], errors.Add);
        Assert.Equal("ok", Assert.Single(findings).Title);
        Assert.Contains("broken.rule", Assert.Single(errors).Message);
    }

    [Fact]
    public void Rule_folder_stamp_changes_when_a_rule_file_changes()
    {
        var dir = Directory.CreateTempSubdirectory("whylag-test").FullName;
        var empty = WhyLag.Core.Rules.JsonRules.UserStamp(dir);
        var file = Path.Combine(dir, "mine.json");
        File.WriteAllText(file, "[]");
        var one = WhyLag.Core.Rules.JsonRules.UserStamp(dir);
        File.WriteAllText(file, "[ ]");
        var changed = WhyLag.Core.Rules.JsonRules.UserStamp(dir);
        Assert.NotEqual(empty, one);
        Assert.NotEqual(one, changed);
        Assert.Equal(changed, WhyLag.Core.Rules.JsonRules.UserStamp(dir));
        Assert.Equal("", WhyLag.Core.Rules.JsonRules.UserStamp(Path.Combine(dir, "missing")));
    }

    [Fact]
    public void Hand_edited_settings_are_brought_into_range()
    {
        var s = SettingsStore.Checked(new WhyLagSettings
        {
            BufferMinutes = 0,
            KeepIncidents = 100_000,
            AutoDetectCooldownSeconds = -5,
            Hotkey = " ",
            PingTarget = "not a host!",
            Theme = "Pink",
            Notifications = (NotifyMode)42,
            IgnoredApps = null!,
            Ai = null!,
        });
        var d = new WhyLagSettings();
        Assert.Equal((1, 1000, 10), (s.BufferMinutes, s.KeepIncidents, s.AutoDetectCooldownSeconds));
        Assert.Equal((d.Hotkey, d.PingTarget, d.Theme, d.Notifications), (s.Hotkey, s.PingTarget, s.Theme, s.Notifications));
        Assert.Empty(s.IgnoredApps);
        Assert.Equal(d.Ai.Endpoint, s.Ai.Endpoint);
    }

    [Fact]
    public void Valid_settings_stay_as_they_are()
    {
        var s = SettingsStore.Checked(new WhyLagSettings { BufferMinutes = 30, KeepIncidents = 250, PingTarget = "dns.google", Theme = "Dark", IgnoredApps = ["obs64"] });
        Assert.Equal((30, 250, "dns.google", "Dark"), (s.BufferMinutes, s.KeepIncidents, s.PingTarget, s.Theme));
        Assert.Equal(["obs64"], s.IgnoredApps);
    }
}

public class StorageSizeTests
{
    [Fact]
    public void Incident_files_are_compact_and_hold_each_evidence_once()
    {
        var store = new IncidentStore(Directory.CreateTempSubdirectory("whylag-test").FullName);
        var incident = new TestData(120).Analyse();
        store.Save(incident);

        var text = File.ReadAllText(store.PathFor(incident.Id));
        Assert.DoesNotContain('\n', text);
        Assert.DoesNotContain("allEvidence", text);
        var loaded = store.Load(incident.Id)!;
        Assert.Equal(incident.AllEvidence.Count(), loaded.AllEvidence.Count());
        Assert.Equal(incident.Ticks.Count, loaded.Ticks.Count);
    }

    [Fact]
    public void Indented_files_of_older_versions_are_still_read()
    {
        var store = new IncidentStore(Directory.CreateTempSubdirectory("whylag-test").FullName);
        var incident = new TestData(30).Analyse();
        Directory.CreateDirectory(store.Directory);
        File.WriteAllText(store.PathFor(incident.Id), System.Text.Json.JsonSerializer.Serialize(incident, Json.Options));
        Assert.Equal(incident.Findings.Count, store.Load(incident.Id)!.Findings.Count);
        Assert.Single(store.LoadSummaries());
    }
}

public class TopFeatureTests
{
    private static Incident Sample(string id, string? note = null, bool? confirmed = null) => new()
    {
        Id = id,
        TriggeredAt = TestData.Start,
        Note = note,
        Findings = [new Finding { Id = "F1", RuleId = "net.remote", Title = "Delay; behind \"router\"", Category = FindingCategory.Network, Confidence = 0.85, Confirmed = confirmed }],
    };

    [Fact]
    public void Csv_has_one_line_per_incident_and_quotes_what_needs_it()
    {
        var csv = IncidentCsv.Build([Sample("a", "line one\nline two"), Sample("b")], new HashSet<string> { "b" }, ";");
        var lines = csv.TrimEnd().Split(Environment.NewLine);
        Assert.Equal(3, lines.Length);
        Assert.StartsWith("id;time;", lines[0]);
        Assert.Contains("\"Delay; behind \"\"router\"\"\"", lines[1]);
        Assert.Contains(";85;", lines[1]);
        Assert.EndsWith("line one line two", lines[1]);
        Assert.EndsWith(";yes;", lines[2]);
    }

    [Theory]
    [InlineData("=HYPERLINK(\"x\")")]
    [InlineData("+cmd")]
    [InlineData("-2+3")]
    [InlineData("@SUM(A1)")]
    public void Csv_never_hands_a_formula_to_the_spreadsheet(string note) =>
        Assert.DoesNotContain("," + note, IncidentCsv.Build([Sample("a", note)], new HashSet<string>(), ","));

    [Fact]
    public void Csv_shows_the_answer_and_no_account_names()
    {
        var csv = IncidentCsv.Build([Sample("a", @"C:\Users\Jo\game.exe", confirmed: true)], new HashSet<string>());
        Assert.Contains("cause", csv);
        Assert.DoesNotContain(@"\Jo\", csv);
    }

    [Fact]
    public void A_second_capture_in_the_same_second_gets_its_own_id()
    {
        var store = new IncidentStore(Directory.CreateTempSubdirectory("whylag-test").FullName);
        using var recorder = new Recorder(new WhyLagSettings { AutoDetect = false }, [], [], new MachineInfo(), store);
        var at = TestData.Start;
        var first = recorder.Capture(TriggerKind.Hotkey, at: at);
        var second = recorder.Capture(TriggerKind.Hotkey, at: at);
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(2, store.ListIds().Count);
        Assert.Equal(second.Id, store.ListIds()[0]); // the newer one sorts first
    }

    private static Tick Power(int second, double saver = 0, double efficiency = 0, double? battery = null, double perf = 100)
    {
        var t = new Tick { Timestamp = TestData.Start.AddSeconds(second) };
        t.Set(MetricKeys.PowerSaver, saver);
        t.Set(MetricKeys.PowerEfficiency, efficiency);
        if (battery is { } b) t.Set(MetricKeys.PowerOnBattery, b);
        t.Set(MetricKeys.CpuPerformance, perf);
        return t;
    }

    private static Finding? PowerFinding(Func<int, Tick> make)
    {
        var ticks = Enumerable.Range(0, 60).Select(make).ToList();
        var ctx = new WhyLag.Core.Rules.IncidentContext(ticks, [], TestData.Start.AddSeconds(50), TriggerKind.Hotkey);
        return new WhyLag.Core.Rules.PowerSavingRule().Evaluate(ctx);
    }

    [Fact]
    public void Energy_saver_is_found() => Assert.Equal("power.saving", PowerFinding(s => Power(s, saver: 1))?.RuleId);

    [Fact]
    public void Power_mode_best_efficiency_is_found_and_slow_cpu_raises_confidence()
    {
        var finding = PowerFinding(s => Power(s, efficiency: 1, perf: 60))!;
        Assert.Equal(0.6, finding.Confidence);
        Assert.Contains(finding.Evidence, e => e.Unit == "%");
    }

    [Fact]
    public void Battery_alone_counts_only_when_the_cpu_ran_slower()
    {
        Assert.Null(PowerFinding(s => Power(s, battery: 1)));
        Assert.NotNull(PowerFinding(s => Power(s, battery: 1, perf: 55)));
    }

    [Fact]
    public void Normal_power_finds_nothing() => Assert.Null(PowerFinding(s => Power(s, battery: 0)));
}
