using System.Text;
using System.Text.Json;

namespace WeeklyUsageIndicator;

// A single parent owns these inherited pipes. A second engine must yield to the standalone widget, and a
// broken pipe must not leave an invisible widget running. Neither pipe transports authentication material.
internal sealed class TaerimEngine
{
    internal const int AlreadyRunning = 23;
    private readonly TextReader _input;
    private readonly TextWriter _output;
    private readonly CancellationTokenSource _closing = new();
    private Task? _refresh;
    private State? _last;
    private string? _confirmedCodexId;

    internal TaerimEngine() : this(new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false)),
        new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true }) { }

    internal TaerimEngine(TextReader input, TextWriter output) => (_input, _output) = (input, output);

    internal static bool IsRunning(string mutexName)
    {
        try
        {
            if (!Mutex.TryOpenExisting(mutexName, out var handle)) return false;
            handle.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException) { return true; } // Never take over an inaccessible instance.
    }

    private sealed record State(bool CodexBlocked, string? CodexActiveId, string? CodexObservedAt,
        bool ClaudeBlocked, bool ClaudeStale, string? ClaudeProfileId, string? ClaudeObservedAt, string? ShelfWarning,
        bool ClaudeAutoEnabled)
    {
        public string Event => "usageChanged";
    }

    internal void ConfirmCodexRead(SavedCodexAccount? active, UsageSnapshot usage, DateTimeOffset saving)
    {
        _confirmedCodexId = active is { IsActive: true } && active.ObservedAt >= saving && active.Usage == usage
            ? active.Id : null;
    }

    // Only the widget's UI thread publishes. Timer ticks, identical cached results and reading the snapshot
    // do not notify the host. A failed poll, a new observation, an identity gate or a shelf warning can.
    internal void Publish(SavedCodexAccount? active, bool codexBlocked, string? profileId, ClaudeUsageResult? usage,
        ClaudeShelfStatus? shelf, bool claudeAutoEnabled)
    {
        var warning = shelf switch
        {
            { Damaged: not null } => "damaged",
            { Problem: ClaudeShelfProblem.Incompatible } => "incompatible",
            { Unreviewed: not null } => "unreviewed",
            { AppConfirmed: true, PendingForApp: > 0 } => "pending",
            _ => null
        };
        if (codexBlocked || active?.Id != _confirmedCodexId) _confirmedCodexId = null;
        var state = new State(_confirmedCodexId is null, active?.Id, active?.ObservedAt?.ToString("O"),
            profileId is null || usage is null, usage is { IsStale: true }, profileId,
            usage?.LastUpdatedAt.ToString("O"), warning, claudeAutoEnabled);
        if (state == _last) return;
        _last = state;
        Emit(state);
    }

    internal void Start(Control owner, Func<bool> openManager, ClaudeAccountController? accounts, Action close)
    {
        _ = Task.Run(() => ListenAsync(work => owner.BeginInvoke(work), openManager, ReadClaude, close));

        async Task<object> ReadClaude(string? account, CancellationToken token)
        {
            if (accounts is null) throw new InvalidOperationException();
            using var operation = AccountOperationLease.Acquire();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(UsageIndicatorForm.ClaudeRefreshTimeout);
            var query = await TaerimAccounts.ReadClaudeAsync(accounts, account, timeout.Token);
            return await Task.Run(() => TaerimAccounts.Snapshot(query), timeout.Token);
        }
    }

    // Keep listening during a slow manual query, so even an unexpected EOF cancels the read promptly.
    internal async Task ListenAsync(Action<Action> post, Func<bool> openManager,
        Func<string?, CancellationToken, Task<object>> refreshClaude, Action close)
    {
        try
        {
            while (await _input.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (line.Length is 0 or > 1024) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("cmd", out var cmd)) continue;
                    var id = root.TryGetProperty("requestId", out var request) ? request.GetString() : null;
                    if (request.ValueKind != JsonValueKind.Undefined && !Guid.TryParse(id, out _)) continue;
                    if (cmd.ValueEquals("openManager"))
                    {
                        post(() =>
                        {
                            bool ok;
                            try { ok = openManager(); }
                            catch (Exception) { ok = false; }
                            if (id is not null) Emit(new { @event = "openManager", requestId = id, ok });
                        });
                        continue;
                    }
                    if (!cmd.ValueEquals("refreshClaude") || id is null) continue;
                    string? account = null;
                    if (root.TryGetProperty("account", out var target) && target.ValueKind != JsonValueKind.Null)
                    {
                        if (target.ValueKind != JsonValueKind.String || target.GetString() is not { Length: > 0 and <= 64 } value)
                            continue; // A malformed row request cannot turn into a full query.
                        account = value;
                    }
                    post(() =>
                    {
                        if (_refresh is { IsCompleted: false }) Reply(id, new { ok = false, error = "Claude 사용량을 조회하고 있습니다." });
                        else _refresh = RefreshAsync(id, account, refreshClaude);
                    });
                }
                catch (JsonException) { }
                catch (InvalidOperationException) { }
            }
        }
        catch (IOException) { }
        finally
        {
            try
            {
                post(async () =>
                {
                    _closing.Cancel();
                    if (_refresh is not null) await _refresh;
                    close();
                });
            }
            catch (InvalidOperationException) { } // The form has already closed.
        }
    }

    private async Task RefreshAsync(string id, string? account, Func<string?, CancellationToken, Task<object>> read)
    {
        object snapshot;
        try { snapshot = await read(account, _closing.Token); }
        catch (Exception error)
        {
            snapshot = new { ok = false, error = error is TaerimRequestException ? error.Message
                : "Claude 사용량을 확인할 수 없습니다. 계정 관리에서 로그인과 진행 중인 작업을 확인해 주세요." };
        }
        if (!_closing.IsCancellationRequested) Reply(id, snapshot);
    }

    private void Reply(string requestId, object snapshot) =>
        Emit(new { @event = "refreshClaude", requestId, snapshot });

    private void Emit(object message)
    {
        try { _output.WriteLine(JsonSerializer.Serialize(message, TaerimSidecar.JsonOut)); _output.Flush(); }
        catch (IOException) { } // A closed parent also closes the input pipe.
    }
}
