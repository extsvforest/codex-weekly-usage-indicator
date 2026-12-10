using WeeklyUsageIndicator;

internal static class AccountOperationLeaseTests
{
    internal static async Task RunAsync()
    {
        var parent = Environment.GetEnvironmentVariable("GFS_ACCOUNT_TEST_ROOT")
            ?? Path.Combine(Path.GetTempPath(), "gfs-agent", "indicator-tests");
        var root = Path.Combine(parent, "operation-lease-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (AccountOperationLease.Acquire(root))
            {
                if (!File.Exists(Path.Combine(root, "ui-operation.lock")))
                    throw new InvalidOperationException("Account operation lease must create ui-operation.lock inside the accounts root.");
                var blocked = await Task.Run(() =>
                {
                    try { using var competing = AccountOperationLease.Acquire(root); return false; }
                    catch (InvalidOperationException) { return true; }
                });
                if (!blocked) throw new InvalidOperationException("An async account operation must block a competing lifecycle operation.");
                // Same File.Open contract used by the PowerShell lifecycle scripts.
                try
                {
                    using var installer = File.Open(Path.Combine(root, "ui-operation.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    throw new InvalidOperationException("The installer must not enter while an account operation is held.");
                }
                catch (IOException) { }
            }
            await Task.Run(() => { using var next = AccountOperationLease.Acquire(root); });

            // Upgrade coexistence contract (shared with scripts/install.ps1 and taerim-core):
            // lock filename and transaction mutex name must stay byte-identical across runtime upgrades.
            // Pure identifier checks avoid contending with a live widget's production mutex during tests.
            if (!string.Equals(AccountOperationLease.LockFileName, "ui-operation.lock", StringComparison.Ordinal))
                throw new InvalidOperationException("Account operation lock filename must not change across runtime upgrades.");
            if (!string.Equals(CodexAccountStore.TransactionMutexName, @"Local\CodexWeeklyUsageIndicator.AccountTransaction", StringComparison.Ordinal))
                throw new InvalidOperationException("Account transaction mutex name must not change across runtime upgrades.");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
