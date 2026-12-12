using System.Reflection;
using System.Text.Json;
using WeeklyUsageIndicator;

internal static class TaerimTests
{
    internal static async Task RunAsync()
    {
        SavedAndVerifiedObservations();
        ReadOnlyCache();
        CodexIdentityChanges();
        ShelfWarnings();
        await ManagerRepliesAsync();
        await EngineAsync();
        await HiddenOwnerAsync();
        await ClaudeControllerTests.TaerimSharedControllerAsync();
        await WslCodexTests.TaerimSwitchAsync();
    }

    private static void CodexIdentityChanges()
    {
        using var output = new StringWriter();
        var engine = new TaerimEngine(TextReader.Null, output);
        var now = DateTimeOffset.UtcNow;
        var usage = new UsageSnapshot(35, now.AddDays(1), 10080, "codex");
        var active = new SavedCodexAccount("first", "First", "masked", true, usage, now);
        void Publish(bool blocked = false) => engine.Publish(active, blocked, null, null, null, true);
        engine.ConfirmCodexRead(active, usage, now);
        Publish();
        active = active with { Id = "second", ObservedAt = now.AddDays(-1) };
        Publish(); // External switch to a saved account that happens to have the same percentage.
        engine.ConfirmCodexRead(active, usage, now);
        Publish(); // Declined save must not make the old reading current.
        active = active with { ObservedAt = now.AddSeconds(1) };
        engine.ConfirmCodexRead(active, usage, now);
        Publish();
        Publish(blocked: true); // Desktop exits.
        Publish(); // No new poll since reopening.
        var blocked = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line).GetProperty("codexBlocked").GetBoolean());
        Check(blocked.SequenceEqual(new[] { false, true, false, true }),
            "external switches and restarts withhold saved values until the new account has a verified read");
    }

    private static void ReadOnlyCache()
    {
        var path = Path.Combine(Path.GetTempPath(), "fixture-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, "{");
            try { new ClaudeUsageFileCacheStore(path).Peek("absent"); throw new Exception("invalid cache accepted"); }
            catch (JsonException) { }
            Check(File.ReadAllText(path) == "{", "snapshot inspection preserves unreadable cache files");
        }
        finally { File.Delete(path); }
    }

    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException("Taerim: " + reason);
    }

    private static void SavedAndVerifiedObservations()
    {
        var now = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours(9));
        var observed = now.AddMinutes(-3);
        var codex = new SavedCodexAccount("a", "A", "masked", true, new UsageSnapshot(26, now.AddDays(1), 10080,
            "codex", new(52, now.AddHours(2), 300)), observed);
        var profile = new ClaudeProfile("selected", "B", "private-path", false,
            new ClaudeProfileIdentity("private-key", "masked", "Max"), observed, true);
        var saved = new ClaudeUsageCacheEntry(new(new(10, now), new(24.5, now.AddDays(3)), null), observed,
            "selected:private-key");
        var agy = new AntigravityAccount("opaque", "C", "masked", new(new(.25, now), new(.76, null), null,
            new(.34, now.AddHours(2))), observed);
        var query = new TaerimAccounts.Query();
        var recovery = false;
        var profiles = new[] { profile };
        JsonElement Page()
        {
            var payload = TaerimAccounts.Capture(query, true, () => recovery, () => [codex], () => profiles,
                key => key.StartsWith("selected:", StringComparison.Ordinal) ? saved : null, () => [agy], now);
            return JsonSerializer.SerializeToElement(payload, TaerimSidecar.JsonOut);
        }
        static JsonElement Row(JsonElement page, string name) => page.GetProperty(name).GetProperty("accounts")[0];
        var page = Page();
        Check(page.GetProperty("protocolVersion").GetInt32() == 2 && page.GetProperty("engineRunning").GetBoolean()
            && !page.GetRawText().Contains("private-"), "the snapshot has a version and contains no internal profile keys or paths");
        var a = Row(page, "codex");
        Check(a.GetProperty("weeklyRemaining").GetInt32() == 74 && a.GetProperty("shortRemaining").GetInt32() == 48
            && a.GetProperty("isActive").GetBoolean() && a.GetProperty("observedAt").GetDateTimeOffset() == observed
            && a.GetProperty("shortResetsAt").GetDateTimeOffset() == now.AddHours(2), "Codex windows have their own reset and check time");
        var b = Row(page, "claude");
        Check(b.GetProperty("weeklyRemaining").GetInt32() == 76 && b.GetProperty("isSelected").GetBoolean()
            && !b.TryGetProperty("fableRemaining", out _) && !b.TryGetProperty("fiveHourRemaining", out _)
            && b.GetProperty("fiveHourResetsAt").GetDateTimeOffset() == now, "independent expiry, no Fable substitution, shared rounding");
        var c = Row(page, "antigravity");
        Check(!c.GetProperty("isCurrent").GetBoolean() && !c.TryGetProperty("geminiWeeklyRemaining", out _)
            && c.GetProperty("geminiFiveHourRemaining").GetInt32() == 76 && c.GetProperty("thirdPartyFiveHourRemaining").GetInt32() == 34,
            "a saved Antigravity row never identifies the signed-in account");
        bool Complete(string provider) => Page().GetProperty(provider).GetProperty("batchComplete").GetBoolean();
        Check(!Complete("codex") && !Complete("claude"), "saved data certifies no totals");
        query.Codex[codex.Id] = observed;
        query.Claude[profile.Id] = new(saved.Snapshot, observed, null, false);
        Check(!Complete("codex") && !Complete("claude"), "individual reads certify no totals");
        query.FullCodex = query.FullClaude = true;
        query.CurrentAntigravity = agy;
        profiles = [profile, profile with { Id = "duplicate", IsSelected = false }];
        Check(Complete("codex") && Complete("claude") && Page().GetProperty("claude").GetProperty("batchCount").GetInt32() == 1
            && Page().GetProperty("claude").GetProperty("batchRemaining").GetInt32() == 76
            && Row(Page(), "antigravity").GetProperty("isCurrent").GetBoolean(), "a complete verified batch counts each identity once");
        query.Errors.Add("failed");
        Check(!Complete("codex") && !Complete("claude"), "errors withhold totals");
        query.Errors.Clear();
        recovery = true;
        query.Claude[profile.Id] = query.Claude[profile.Id] with { IsStale = true };
        Check(!Complete("codex") && !Complete("claude"), "recovery and stale values withhold totals");
        recovery = false;
        codex = codex with { Usage = codex.Usage! with { ResetsAt = now } };
        saved = saved with { ProfileKey = "wrong-identity" };
        Check(!Complete("codex") && !Row(Page(), "codex").TryGetProperty("weeklyRemaining", out _)
            && Row(Page(), "codex").GetProperty("shortRemaining").GetInt32() == 48
            && !Row(Page(), "claude").TryGetProperty("weeklyRemaining", out _), "expired week keeps the short window, identity mismatch keeps nothing");
        var failure = TaerimAccounts.Capture(new(), false, () => false, () => throw new IOException("private-path"),
            () => [], _ => null, () => [], now);
        var failed = JsonSerializer.SerializeToElement(failure, TaerimSidecar.JsonOut);
        Check(failed.GetProperty("codex").TryGetProperty("error", out _) && !failed.GetRawText().Contains("private-"),
            "a provider failure preserves the other providers without forwarding exceptions");
    }

    private static void ShelfWarnings()
    {
        using var output = new StringWriter();
        var engine = new TaerimEngine(TextReader.Null, output);
        void Publish(ClaudeShelfStatus status) => engine.Publish(null, true, null, null, status, true);
        var waiting = ClaudeShelfStatus.Initial with
        {
            Desktop = ClaudeDesktopRunState.Running,
            App = new(ClaudeDesktopAccountStatus.SignedIn, "fixture-account", "fixture-org"),
            AppProfileId = "fixture-profile", PendingForApp = 1
        };
        Publish(waiting with { AppProfileId = null });
        Publish(waiting);
        Publish(waiting with { PendingForApp = 2 });
        Publish(waiting with { Problem = ClaudeShelfProblem.Incompatible });
        Publish(waiting with { PendingForApp = 0 });
        var warnings = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line).TryGetProperty("shelfWarning", out var value)
                ? value.GetString() : null);
        Check(warnings.SequenceEqual(new[] { null, "pending", "incompatible", null }) && !output.ToString().Contains("fixture-"),
            "only the confirmed app account can signal pending sessions, with no labels or duplicate warnings");
    }

    private static async Task ManagerRepliesAsync()
    {
        var ids = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid().ToString()).ToArray();
        using var input = new StringReader(string.Join("\n", ids.Prepend("invalid")
            .Select(requestId => JsonSerializer.Serialize(new { cmd = "openManager", requestId }))));
        using var output = new StringWriter();
        var engine = new TaerimEngine(input, output);
        var opens = 0;
        await engine.ListenAsync(work => work(), () => ++opens switch
        {
            1 => true, 2 => false, _ => throw new IOException("private-path")
        }, (_, _) => throw new Exception("unexpected read"), () => { });
        var replies = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
        Check(opens == 3 && replies.Length == 3 && replies.All(row => row.GetProperty("event").GetString() == "openManager")
            && replies.Select(row => row.GetProperty("requestId").GetString()).SequenceEqual(ids)
            && replies.Select(row => row.GetProperty("ok").GetBoolean()).SequenceEqual(new[] { true, false, false })
            && !output.ToString().Contains("private-path"), "manager replies require a valid request and a visible window");
    }

    private static async Task EngineAsync()
    {
        var name = @"Local\WidgetTest." + Guid.NewGuid().ToString("N");
        using (var held = new Mutex(false, name)) Check(TaerimEngine.IsRunning(name), "a live owner is detected without taking its mutex");
        Check(!TaerimEngine.IsRunning(name) && TaerimEngine.AlreadyRunning == 23, "the read-only probe retains no ownership");
        var request = Guid.NewGuid().ToString();
        using var input = new StringReader(string.Join("\n", "malformed", """{"cmd":"openManager"}""",
            JsonSerializer.Serialize(new { cmd = "refreshClaude", requestId = request, account = "selected" })));
        using var output = new StringWriter();
        var engine = new TaerimEngine(input, output);
        var observed = DateTimeOffset.UtcNow;
        var usage = new ClaudeUsageResult(new(null, new(25, null), null), observed, null, false);
        var active = new SavedCodexAccount("active", "Hidden", "masked", true, null, observed);
        engine.Publish(active, false, "selected", usage, null, true);
        engine.Publish(active, false, "selected", usage, null, true);
        engine.Publish(active with { ObservedAt = observed.AddMinutes(1) }, false, "selected", usage with { IsStale = true }, null, true);
        engine.Publish(active, true, "different", null, ClaudeShelfStatus.Initial with { Damaged = "private-value" }, true);
        var opens = 0;
        var reads = 0;
        var closed = false;
        await engine.ListenAsync(work => work(), () => { opens++; return true; }, (account, _) =>
        {
            Check(account == "selected", "the command keeps its row");
            reads++;
            return Task.FromResult<object>(new { ok = true });
        }, () => closed = true);
        var messages = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
        Check(opens == 1 && reads == 1 && closed && messages.Length == 4, "one message per changed state, exact command delivery, EOF closes");
        Check(messages[0].GetProperty("event").GetString() == "usageChanged" && !messages[0].GetProperty("claudeBlocked").GetBoolean()
            && messages[1].GetProperty("claudeStale").GetBoolean() && messages[2].GetProperty("claudeBlocked").GetBoolean()
            && messages[2].GetProperty("shelfWarning").GetString() == "damaged" && !output.ToString().Contains("private-value"),
            "status changes carry only safe identity gates and shelf warning categories");
        Check(messages[3].GetProperty("event").GetString() == "refreshClaude" && messages[3].GetProperty("requestId").GetString() == request
            && messages[3].GetProperty("snapshot").GetProperty("ok").GetBoolean(), "the manual read has a correlated reply");
    }

    private static async Task HiddenOwnerAsync()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                using var input = new StringReader("");
                using var output = new StringWriter();
                using var owner = new UsageIndicatorForm(previewMode: true, engine: new TaerimEngine(input, output));
                var shown = false;
                owner.Shown += (_, _) => shown = true;
                var tray = typeof(UsageIndicatorForm).GetField("_accountTray", BindingFlags.Instance | BindingFlags.NonPublic)!;
                Check(tray.GetValue(owner) is null, "headless owner creates no tray");
                owner.RunEngine();
                Check(!shown && owner.IsDisposed && output.ToString().Contains("usageChanged"),
                    "a hidden UI thread publishes initial state and exits on EOF without a widget window");
                PollWithoutCodex(enabled: false);
                PollWithoutCodex(enabled: true);
                FullscreenUpdate();
                foreach (var scale in new[] { 50, 100, 200 })
                {
                    using var image = TaerimHudFace.Render(new([new("codex", 0), new("claude", null), new("agy", 100)],
                        false, false, WidgetGround.DarkTaskbar), scale);
                    Check(image.Size == TaerimHudFace.SizeAt(3, false, scale), "native HUD size matches its scale");
                }
                done.SetResult();
            }
            catch (Exception error) { done.SetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

    private static void FullscreenUpdate()
    {
        var checks = 0;
        using var hud = new TaerimHudForm(_ => { checks++; return true; });
        _ = hud.Handle;
        var shown = false;
        hud.VisibleChanged += (_, _) => shown |= hud.Visible;
        hud.ApplyCommandLine("""{"cmd":"update","visible":true,"hideFullscreen":true}""");
        hud.ApplyCommandLine("""{"cmd":"update","gauges":[{"provider":"codex","remaining":30}]}""");
        System.Windows.Forms.Application.DoEvents();
        Check(checks == 2 && !shown && !NativeWindow.IsShown(hud.Handle),
            "an update never flashes the HUD while a fullscreen window is in front");
        hud.Close();
    }

    private sealed class Pipe : TextReader
    {
        internal readonly TaskCompletionSource<string?> Eof = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override Task<string?> ReadLineAsync() => Eof.Task;
    }

    private sealed class Source : TimeProvider, IClaudeUsageSource
    {
        internal int Reads;
        internal DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
        public Task<ClaudeUsageSnapshot> ReadAsync(CancellationToken token)
        {
            Reads++;
            return Task.FromResult(new ClaudeUsageSnapshot(null, new(25, Now.AddDays(1)), null));
        }
    }

    // Preview supplies no account store, Desktop probe or real CLI. Drive the actual engine timer on its UI thread.
    private static void PollWithoutCodex(bool enabled)
    {
        var source = new Source();
        using var input = new Pipe();
        using var output = new StringWriter();
        using var owner = new UsageIndicatorForm(previewMode: true, claudeClient: new ClaudeUsageClient(source, source),
            engine: new TaerimEngine(input, output));
        FieldInfo Field(string name) => typeof(UsageIndicatorForm).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!;
        Field("_showClaude").SetValue(owner, enabled);
        var timer = (System.Windows.Forms.Timer)Field("_pollTimer").GetValue(owner)!;
        timer.Interval = 20;
        var reads = new List<int>();
        timer.Tick += (_, _) =>
        {
            reads.Add(source.Reads);
            if (reads.Count == 1) source.Now += TimeSpan.FromMinutes(9);
            if (reads.Count == 2) source.Now += TimeSpan.FromMinutes(1);
            if (reads.Count >= 3) input.Eof.TrySetResult(null);
        };
        owner.RunEngine();
        Check(reads.Take(3).SequenceEqual(enabled ? new[] { 1, 1, 2 } : new[] { 0, 0, 0 }),
            "the OS polls Claude independently of Codex, respecting opt-out and the ten-minute interval");
        var state = JsonSerializer.Deserialize<JsonElement>(output.ToString().Split('\n')[0]);
        Check(state.GetProperty("codexBlocked").GetBoolean() && state.GetProperty("claudeAutoEnabled").GetBoolean() == enabled,
            "the host can distinguish disabled polling from a missing observation");
    }
}
