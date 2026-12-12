namespace WeeklyUsageIndicator;

// Only these fixed messages may reach the host. Provider exception messages can contain paths or CLI output.
internal sealed class TaerimRequestException(string message) : InvalidOperationException(message);

internal static class TaerimAccounts
{
    private const string Pending = "계정 관리에서 미완료 작업을 먼저 복구해 주세요.";
    private const string Unverified = "계정 전환을 확인할 수 없습니다. 계정 관리에서 Windows와 WSL의 로그인을 확인해 주세요.";

    internal static bool RecoveryRequired(CodexAccountStore? store = null)
    {
        try
        {
            store ??= new CodexAccountStore();
            return store.HasPendingRecovery || store.HasPendingEnvironmentSwitch || store.HasPendingUsageQuery;
        }
        catch { return true; }
    }

    internal static async Task<SavedCodexAccount> SwitchAsync(CodexAccountStore store, WslCodexService wsl,
        string id, Action assertStopped, CancellationToken token)
    {
        using var operation = AccountOperationLease.Acquire(store.RootPath);
        if (RecoveryRequired(store)) throw new TaerimRequestException(Pending);
        var target = store.ListAccounts().SingleOrDefault(a => a.Id == id)
            ?? throw new TaerimRequestException("저장된 Codex 계정을 찾을 수 없습니다.");
        var enabled = new WslCodexConnections(store.RootPath).EnabledKeys();
        var linked = enabled.Count == 0 ? [] : wsl.GetConnectedTargets().Where(t => enabled.Contains(t.Key)).ToArray();
        if (!enabled.SetEquals(linked.Select(t => t.Key)))
            throw new TaerimRequestException("계정 관리에서 WSL 연결 설정을 확인해 주세요.");

        // Called once before preparing, again before applying, and after replacing Windows auth. Never capture
        // a previous ID here. A partial failure must leave all journals intact for the native manager.
        SavedCodexAccount Current() => store.ListAccounts().SingleOrDefault(a => a.IsActive)
            ?? throw new TaerimRequestException("계정 관리에서 현재 Windows 계정을 먼저 등록해 주세요.");
        void SwitchWindows(string next) => store.SwitchTo(next, assertStopped);

        token.ThrowIfCancellationRequested();
        if (target.IsActive)
        {
            // A no-op is not consent to switch a different WSL login.
            foreach (var environment in linked)
            {
                var check = await wsl.VerifyExistingBindingAsync(environment, id, token).ConfigureAwait(false);
                if (!check.Verified || check.AccountId != id) throw new TaerimRequestException(Unverified);
            }
        }
        else
        {
            try { assertStopped(); }
            catch (InvalidOperationException)
            {
                throw new TaerimRequestException("Codex 앱과 터미널·IDE의 Codex 작업을 종료한 뒤 다시 시도해 주세요.");
            }
            if (linked.Length == 0) SwitchWindows(id);
            else
            {
                var coordinator = new WslCodexSwitchCoordinator(store.RootPath, wsl);
                var result = await coordinator.SwitchAsync(id, linked, () => Current().Id, SwitchWindows, token)
                    .ConfigureAwait(false);
                if (!result.Completed || !result.WindowsCompleted || result.Targets.Count != linked.Length ||
                    !enabled.SetEquals(result.Targets.Select(t => t.Target.Key)) ||
                    result.Targets.Any(t => !t.Verified || t.AccountId != id))
                    throw new TaerimRequestException(Unverified);
            }
        }
        var active = Current();
        if (active.Id != id || RecoveryRequired(store)) throw new TaerimRequestException(Unverified);
        return active;
    }

    // A saved page has no batch. Only the explicit full query can vouch for the exact observations it returns.
    internal sealed class Query
    {
        internal List<string> Errors { get; } = [];
        internal Dictionary<string, DateTimeOffset> Codex { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, ClaudeUsageResult> Claude { get; } = new(StringComparer.Ordinal);
        internal bool FullCodex, FullClaude;
        internal AntigravityAccount? CurrentAntigravity;
    }

    internal static object RefreshCodex(string? accountId)
    {
        var store = new CodexAccountStore();
        using var lease = AccountOperationLease.Acquire(store.RootPath);
        if (RecoveryRequired(store)) throw new TaerimRequestException(Pending);
        var original = store.ListAccounts();
        var targets = original.Where(a => accountId is null || a.Id == accountId).OrderByDescending(a => a.IsActive).ToArray();
        if (targets.Length == 0) throw new TaerimRequestException("저장된 Codex 계정을 찾을 수 없습니다.");
        var query = new Query { FullCodex = accountId is null };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        foreach (var target in targets)
        {
            var before = store.ListAccounts();
            if (RecoveryRequired(store) || timeout.IsCancellationRequested ||
                !original.Select(a => (a.Id, a.IsActive)).SequenceEqual(before.Select(a => (a.Id, a.IsActive))))
            {
                query.Errors.Add("Codex 계정이나 조회 상태가 바뀌어 조회를 멈췄습니다.");
                break;
            }
            try
            {
                var requestedAt = DateTimeOffset.UtcNow;
                if (target.IsActive)
                {
                    if (!new CodexDesktopStateReader().IsRunning())
                        throw new TaerimRequestException("현재 계정의 사용량을 조회하려면 Codex 앱을 열어 주세요.");
                    var key = store.GetSavedIdentity(target.Id).Key;
                    if (store.GetCurrentIdentity().Key != key) throw new InvalidOperationException();
                    using var client = new AppServerClient();
                    var result = client.GetWeeklyUsageWithAccountAsync(timeout.Token).GetAwaiter().GetResult();
                    if (!result.IsChatGpt || store.GetCurrentIdentity().Key != key) throw new InvalidOperationException();
                    store.SaveUsage(key, result.Usage);
                }
                else CodexAccountUsageReader.ReadInactiveAsync(store, target.Id, timeout.Token).GetAwaiter().GetResult();
                var after = store.ListAccounts().Single(a => a.Id == target.Id);
                if (after.ObservedAt is not { } observed || observed < requestedAt || after.IsActive != target.IsActive)
                    throw new InvalidOperationException();
                query.Codex[target.Id] = observed;
            }
            catch (Exception error)
            {
                query.Errors.Add(error is TaerimRequestException ? error.Message : "Codex 사용량을 확인할 수 없습니다.");
                if (error is UsageHelperShutdownException || RecoveryRequired(store)) break;
            }
        }
        return Snapshot(query);
    }

    internal static async Task<Query> ReadClaudeAsync(ClaudeAccountController controller, string? accountId,
        CancellationToken token)
    {
        var targets = accountId is null ? controller.ReadableProfiles().ToArray()
            : controller.Store.ListProfiles().Where(p => p.IsVerified && p.Id == accountId).ToArray();
        if (targets.Length == 0) throw new TaerimRequestException("계정 관리에서 Claude 로그인을 확인해 주세요.");
        var query = new Query { FullClaude = accountId is null };
        var results = await controller.ReadUsageManyAsync(targets.Select(p => p.Id), token);
        foreach (var result in results)
        {
            if (result.Result is { } observation) query.Claude[result.ProfileId] = observation;
            if (result.Failure is not null || result.Result is not { IsStale: false })
                query.Errors.Add("Claude 사용량을 확인할 수 없습니다. 마지막 조회 시각을 확인해 주세요.");
        }
        return query;
    }

    internal static object RefreshAntigravity()
    {
        using var lease = AccountOperationLease.Acquire();
        using var reader = new AntigravityUsageReader(new AntigravityAccountStore());
        var result = reader.ReadAsync().GetAwaiter().GetResult();
        var query = new Query();
        if (result is { Kind: AntigravityReadKind.Success, Account: { } account }) query.CurrentAntigravity = account;
        else query.Errors.Add(result.Kind switch
        {
            AntigravityReadKind.NotSignedIn => AntigravityUsageReader.SignedOut,
            AntigravityReadKind.ExecutableMissing => AntigravityUsageReader.Missing,
            AntigravityReadKind.TimedOut => AntigravityUsageReader.Late,
            _ => AntigravityUsageReader.FailedPlain
        });
        return Snapshot(query);
    }

    internal static object Snapshot(Query? query = null)
    {
        var codexStore = new CodexAccountStore();
        var claudeCache = ClaudeUsageFileCacheStore.CreateDefault();
        var engineRunning = TaerimEngine.IsRunning(Program.InstanceName);
        return Capture(query ?? new(), engineRunning, () => RecoveryRequired(codexStore), codexStore.ListAccounts,
            () => new ClaudeProfileStore().ListProfiles(), claudeCache.Peek, () => new AntigravityAccountStore().ListAccounts(),
            DateTimeOffset.UtcNow);
    }

    internal static object Capture(Query query, bool engineRunning, Func<bool> recovery,
        Func<IReadOnlyList<SavedCodexAccount>> readCodex, Func<IReadOnlyList<ClaudeProfile>> readProfiles,
        Func<string, ClaudeUsageCacheEntry?> readCache, Func<IReadOnlyList<AntigravityAccount>> readAntigravity,
        DateTimeOffset now)
    {
        // Omit unusable numbers, but keep each reset and the original check time. Neither reading a file nor
        // generating this envelope is a new usage observation. Never expose profile directories or login keys.
        static string? Iso(DateTimeOffset? time) => time?.ToString("O");
        bool Current(DateTimeOffset? observed, DateTimeOffset? reset) =>
            observed is { } time && time <= now && (reset is null || reset > now);

        IReadOnlyList<SavedCodexAccount> codex = [];
        string? codexError = null;
        try { codex = readCodex(); }
        catch { codexError = "Codex 계정 목록을 읽을 수 없습니다."; }
        var pending = recovery();
        var codexRows = codex.Select(a =>
        {
            var week = a.Usage is { WindowDurationMinutes: 10080 } ? a.Usage : null;
            var shortWindow = a.Usage?.ShortWindow is { WindowDurationMinutes: 300 } shortUsage ? shortUsage : null;
            return new
            {
                a.Id, a.Label, hint = a.IdentityHint, a.IsActive,
                weeklyRemaining = Current(a.ObservedAt, week?.ResetsAt) ? UsagePercentage.Remaining(week?.UsedPercent) : null,
                weeklyResetsAt = Iso(week?.ResetsAt),
                shortRemaining = Current(a.ObservedAt, shortWindow?.ResetsAt) ? UsagePercentage.Remaining(shortWindow?.UsedPercent) : null,
                shortResetsAt = Iso(shortWindow?.ResetsAt), observedAt = Iso(a.ObservedAt)
            };
        }).ToArray();
        var codexComplete = query.FullCodex && !pending && query.Errors.Count == 0 && codex.Count > 0 &&
            codex.Count == query.Codex.Count && codex.All(a => query.Codex.TryGetValue(a.Id, out var observed)
                && a.ObservedAt == observed && observed <= now && new CombinedAccountUsage(a, CombinedReadState.Success).IsCurrent(now));

        var profiles = new List<(ClaudeProfile Profile, ClaudeUsageCacheEntry? Entry)>();
        string? claudeError = null;
        try
        {
            foreach (var profile in readProfiles())
            {
                var key = profile.IsVerified ? profile.Id + ":" + profile.Identity!.Key : null;
                var entry = key is null ? null : readCache(key);
                if (entry is not null && (entry.ProfileKey != key || entry.LastUpdatedAt > now ||
                    now - entry.LastUpdatedAt > ClaudeUsageFileCacheStore.HistoryLifetime)) entry = null;
                profiles.Add((profile, entry));
            }
        }
        catch { profiles.Clear(); claudeError = "Claude 계정 목록을 읽을 수 없습니다."; }

        var summary = new List<ClaudeSummaryRow>();
        var claudeRows = profiles.Select(pair =>
        {
            var (p, entry) = pair;
            var usage = entry?.Snapshot;
            int? Remaining(ClaudeUsageWindow? window) => ClaudeDisplayMetrics.IsUsable(window, now)
                ? UsagePercentage.Remaining(window!.UsedPercent) : null;
            query.Claude.TryGetValue(p.Id, out var live);
            if (live?.LastUpdatedAt != entry?.LastUpdatedAt || live?.Snapshot.Weekly != usage?.Weekly ||
                live is { IsStale: true }) live = null;
            summary.Add(new(p, live, null));
            return new
            {
                p.Id, p.Label, hint = p.IdentityHint, p.Identity?.SubscriptionType, p.IsSelected, p.IsDefault, p.IsVerified,
                weeklyRemaining = Remaining(usage?.Weekly), weeklyResetsAt = Iso(usage?.Weekly?.ResetsAt),
                fableRemaining = Remaining(usage?.Fable), fableResetsAt = Iso(usage?.Fable?.ResetsAt),
                fiveHourRemaining = Remaining(usage?.FiveHour), fiveHourResetsAt = Iso(usage?.FiveHour?.ResetsAt),
                observedAt = Iso(entry?.LastUpdatedAt)
            };
        }).ToArray();
        var total = ClaudeCombinedUsage.From(summary, now);
        var claudeComplete = query.FullClaude && query.Errors.Count == 0 && total.Complete &&
            profiles.All(p => p.Profile.IsVerified);

        IReadOnlyList<AntigravityAccount> agy = [];
        string? agyError = null;
        try { agy = readAntigravity(); }
        catch { agyError = "Antigravity 계정 목록을 읽을 수 없습니다."; }
        var agyRows = agy.Select(a =>
        {
            int? Remaining(AntigravityWindow? window) => Current(a.ObservedAt, window?.ResetsAt) ? window?.RemainingPercent : null;
            var u = a.Usage;
            return new
            {
                a.IdentityKey, a.Label, a.Hint, observedAt = Iso(a.ObservedAt),
                isCurrent = a.ObservedAt <= now && query.CurrentAntigravity is { } observed && observed.IdentityKey == a.IdentityKey &&
                    observed.ObservedAt == a.ObservedAt,
                geminiWeeklyRemaining = Remaining(u?.GeminiWeekly), geminiWeeklyResetsAt = Iso(u?.GeminiWeekly?.ResetsAt),
                geminiFiveHourRemaining = Remaining(u?.GeminiFiveHour), geminiFiveHourResetsAt = Iso(u?.GeminiFiveHour?.ResetsAt),
                thirdPartyWeeklyRemaining = Remaining(u?.ThirdPartyWeekly), thirdPartyWeeklyResetsAt = Iso(u?.ThirdPartyWeekly?.ResetsAt),
                thirdPartyFiveHourRemaining = Remaining(u?.ThirdPartyFiveHour), thirdPartyFiveHourResetsAt = Iso(u?.ThirdPartyFiveHour?.ResetsAt)
            };
        }).ToArray();

        return new
        {
            ok = true, protocolVersion = 2, generatedAt = Iso(now), engineRunning,
            refreshErrors = query.Errors.Distinct().ToArray(),
            codex = new { error = codexError, hasPendingRecovery = pending, accounts = codexRows, batchComplete = codexComplete,
                batchRemaining = codexComplete ? codexRows.Sum(a => a.weeklyRemaining) : null, batchCount = codex.Count },
            claude = new { error = claudeError, selectedProfileId = claudeRows.FirstOrDefault(p => p.IsSelected)?.Id,
                accounts = claudeRows, batchComplete = claudeComplete,
                batchRemaining = claudeComplete ? (int?)total.Remaining : null, batchCount = total.Accounts },
            antigravity = new { error = agyError, accounts = agyRows }
        };
    }
}
