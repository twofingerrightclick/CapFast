using System.Net.Http;
using CapFast.Core;

internal static class AppUpdaterChecks
{
    public static async Task RunAsync()
    {
        // 1. Version formatting strips build metadata and leading 'v' prefixes safely.
        Equal("1.2.3", AppUpdater.FormatVersion("v1.2.3+abc123", "0.0.0"));
        Equal("1.2.3-beta.1", AppUpdater.FormatVersion("V1.2.3-beta.1+sha", null));
        Equal("2.0.0", AppUpdater.FormatVersion(null, "2.0.0+local"));
        Equal("dev", AppUpdater.FormatVersion("  ", ""));

        // 2. Real Velopack backend is safe when not installed (macOS / local dev run).
        var realUpdater = new AppUpdater();
        if (realUpdater.IsInstalled)
            throw new Exception("Uninstalled test host must not report IsInstalled=true.");
        if (realUpdater.State != AppUpdateState.NotInstalled)
            throw new Exception($"Expected NotInstalled for local run, got {realUpdater.State}.");
        if (realUpdater.CanCheckForUpdates)
            throw new Exception("Non-installed updater must not allow update checks.");
        await realUpdater.CheckForUpdatesAsync(silent: false);
        var realApplied = await realUpdater.DownloadAndRestartAsync(() => true);
        if (realApplied)
            throw new Exception("Non-installed updater must never attempt to apply an update.");

        // 3. Non-Windows platform disables updates even if a backend claims IsInstalled.
        var macBackend = new FakeUpdateBackend { IsInstalled = true, CurrentVersion = "1.0.0" };
        var macUpdater = new AppUpdater(macBackend, isWindows: false, fallbackVersion: "1.0.0");
        if (macUpdater.IsInstalled || macUpdater.CanCheckForUpdates)
            throw new Exception("Non-Windows updater must remain disabled.");
        await macUpdater.CheckForUpdatesAsync(silent: false);
        if (macBackend.CheckCalls != 0)
            throw new Exception("Disabled updater must not call backend.");

        // 4. Installed Windows updater: up-to-date check & atomic snapshot.
        var upToDateBackend = new FakeUpdateBackend { IsInstalled = true, CurrentVersion = "1.0.0", NextRelease = null };
        var upToDateUpdater = new AppUpdater(upToDateBackend, isWindows: true);
        Equal("1.0.0", upToDateUpdater.CurrentVersion);
        await upToDateUpdater.CheckForUpdatesAsync(silent: false);
        var upToDateSnap = upToDateUpdater.GetSnapshot();
        if (upToDateSnap.State != AppUpdateState.UpToDate || upToDateSnap.HasUpdateAvailable || upToDateSnap.IsBusy)
            throw new Exception($"Expected clean UpToDate snapshot, got {upToDateSnap}.");
        if (!upToDateSnap.StatusMessage.Contains("1.0.0", StringComparison.Ordinal))
            throw new Exception($"Expected version in up-to-date status: '{upToDateSnap.StatusMessage}'.");

        // 5. Offline / network error during silent startup check stays quiet; manual check surfaces friendly error.
        var offlineBackend = new FakeUpdateBackend
        {
            IsInstalled = true,
            CurrentVersion = "1.0.0",
            CheckException = new HttpRequestException("No internet connection")
        };
        var offlineUpdater = new AppUpdater(offlineBackend, isWindows: true);
        await offlineUpdater.CheckForUpdatesAsync(silent: true);
        if (offlineUpdater.State != AppUpdateState.Idle || offlineUpdater.StatusMessage.Length != 0)
            throw new Exception($"Silent offline check should remain quiet, got {offlineUpdater.State}: '{offlineUpdater.StatusMessage}'.");
        await offlineUpdater.CheckForUpdatesAsync(silent: false);
        if (offlineUpdater.State != AppUpdateState.Error || !offlineUpdater.StatusMessage.Contains("GitHub", StringComparison.Ordinal))
            throw new Exception($"Manual offline check should report friendly GitHub error, got {offlineUpdater.State}: '{offlineUpdater.StatusMessage}'.");

        // 6. Update available: blocked while captions are running, allowed when paused, reports progress, applies update.
        var releaseBackend = new FakeUpdateBackend
        {
            IsInstalled = true,
            CurrentVersion = "1.0.0",
            NextRelease = new AppUpdateRelease("v1.1.0")
        };
        var updater = new AppUpdater(releaseBackend, isWindows: true);
        await updater.CheckForUpdatesAsync(silent: true);
        if (updater.State != AppUpdateState.UpdateAvailable || updater.AvailableVersion != "1.1.0")
            throw new Exception($"Expected UpdateAvailable 1.1.0, got {updater.State} / {updater.AvailableVersion}.");
        if (updater.CanDownloadAndRestart(isCaptionsPaused: false))
            throw new Exception("Download & restart must be disabled while captions are actively running.");
        if (!updater.CanDownloadAndRestart(isCaptionsPaused: true))
            throw new Exception("Download & restart should be enabled while captions are paused.");
        if (await updater.DownloadAndRestartAsync(() => false))
            throw new Exception("DownloadAndRestartAsync must refuse when captions are running.");
        if (releaseBackend.DownloadCalls != 0 || releaseBackend.ApplyCalls != 0)
            throw new Exception("Refused update must not download or apply.");

        var applied = await updater.DownloadAndRestartAsync(() => true);
        if (!applied || releaseBackend.DownloadCalls != 1 || releaseBackend.ApplyCalls != 1 || updater.DownloadProgress != 100)
            throw new Exception("Paused update should download to 100% and invoke ApplyUpdatesAndRestart.");

        // 7. Captions starting mid-download block ApplyUpdatesAndRestart and preserve pending release.
        var paused = true;
        var midDownloadBackend = new FakeUpdateBackend
        {
            IsInstalled = true,
            CurrentVersion = "1.0.0",
            NextRelease = new AppUpdateRelease("1.1.5"),
            OnDownload = () => paused = false
        };
        var midDownloadUpdater = new AppUpdater(midDownloadBackend, isWindows: true);
        await midDownloadUpdater.CheckForUpdatesAsync(silent: false);
        var midDownloadApplied = await midDownloadUpdater.DownloadAndRestartAsync(() => paused);
        if (midDownloadApplied)
            throw new Exception("Restart must be aborted if captions started during download.");
        if (midDownloadBackend.ApplyCalls != 0)
            throw new Exception("ApplyUpdatesAndRestart must not be called when captions started mid-download.");
        var midSnap = midDownloadUpdater.GetSnapshot();
        if (midSnap.State != AppUpdateState.UpdateAvailable || !midSnap.HasUpdateAvailable || midSnap.IsBusy)
            throw new Exception($"Expected UpdateAvailable preserved after mid-download abort, got {midSnap}.");
        if (!midSnap.StatusMessage.Contains("captions are running", StringComparison.OrdinalIgnoreCase))
            throw new Exception($"Expected mid-download abort message, got '{midSnap.StatusMessage}'.");
        // Retrying after pausing captions succeeds.
        paused = true;
        midDownloadBackend.OnDownload = null;
        if (!await midDownloadUpdater.DownloadAndRestartAsync(() => paused) || midDownloadBackend.ApplyCalls != 1)
            throw new Exception("Retry after pausing captions should apply the update.");

        // 8. Concurrent CheckForUpdatesAsync / DownloadAndRestartAsync calls are ignored while in flight.
        var checkGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var downloadGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var concurrentBackend = new FakeUpdateBackend
        {
            IsInstalled = true,
            CurrentVersion = "1.0.0",
            NextRelease = new AppUpdateRelease("1.3.0"),
            CheckGate = checkGate.Task,
            DownloadGate = downloadGate.Task
        };
        var concurrentUpdater = new AppUpdater(concurrentBackend, isWindows: true);
        var firstCheck = concurrentUpdater.CheckForUpdatesAsync(silent: false);
        var secondCheck = concurrentUpdater.CheckForUpdatesAsync(silent: false);
        await secondCheck;
        if (concurrentBackend.CheckCalls != 1)
            throw new Exception($"Expected concurrent check to be ignored, got {concurrentBackend.CheckCalls} calls.");
        checkGate.SetResult();
        await firstCheck;

        var firstDownload = concurrentUpdater.DownloadAndRestartAsync(() => true);
        var secondDownload = concurrentUpdater.DownloadAndRestartAsync(() => true);
        var concurrentCheckDuringDownload = concurrentUpdater.CheckForUpdatesAsync(silent: false);
        if (await secondDownload)
            throw new Exception("Concurrent DownloadAndRestartAsync while in flight must return false.");
        await concurrentCheckDuringDownload;
        if (concurrentBackend.DownloadCalls != 1 || concurrentBackend.CheckCalls != 1)
            throw new Exception("Concurrent calls during download must be ignored.");
        downloadGate.SetResult();
        if (!await firstDownload || concurrentBackend.ApplyCalls != 1)
            throw new Exception("First download should complete and apply once released.");

        // 9. Download failure preserves pending release so the operator can retry without crashing.
        var failingDownloadBackend = new FakeUpdateBackend
        {
            IsInstalled = true,
            CurrentVersion = "1.0.0",
            NextRelease = new AppUpdateRelease("1.2.0"),
            DownloadException = new HttpRequestException("Connection reset")
        };
        var retryUpdater = new AppUpdater(failingDownloadBackend, isWindows: true);
        await retryUpdater.CheckForUpdatesAsync(silent: false);
        var failedApply = await retryUpdater.DownloadAndRestartAsync(() => true);
        if (failedApply)
            throw new Exception("Failed download must return false.");
        if (retryUpdater.State != AppUpdateState.Error || !retryUpdater.HasUpdateAvailable || !retryUpdater.CanDownloadAndRestart(isCaptionsPaused: true))
            throw new Exception("Failed download should keep pending release available for retry.");
        if (!retryUpdater.StatusMessage.Contains("download", StringComparison.OrdinalIgnoreCase))
            throw new Exception($"Expected download error message, got '{retryUpdater.StatusMessage}'.");
        if (failingDownloadBackend.ApplyCalls != 0)
            throw new Exception("Failed download must not invoke ApplyUpdatesAndRestart.");

        // 10. ApplyUpdatesAndRestart failure preserves pending release and reports install-specific error.
        var failingApplyBackend = new FakeUpdateBackend
        {
            IsInstalled = true,
            CurrentVersion = "1.0.0",
            NextRelease = new AppUpdateRelease("1.4.0"),
            ApplyException = new IOException("Update.exe locked")
        };
        var applyErrorUpdater = new AppUpdater(failingApplyBackend, isWindows: true);
        await applyErrorUpdater.CheckForUpdatesAsync(silent: false);
        var applyResult = await applyErrorUpdater.DownloadAndRestartAsync(() => true);
        if (applyResult)
            throw new Exception("Failed apply must return false.");
        var applySnap = applyErrorUpdater.GetSnapshot();
        if (applySnap.State != AppUpdateState.Error || !applySnap.HasUpdateAvailable || !applySnap.CanDownloadAndRestart(isCaptionsPaused: true))
            throw new Exception($"Failed apply should preserve pending release for retry, got {applySnap}.");
        if (!applySnap.StatusMessage.Contains("install", StringComparison.OrdinalIgnoreCase)
            || applySnap.StatusMessage.Contains("internet", StringComparison.OrdinalIgnoreCase))
            throw new Exception($"Expected install-specific error message, got '{applySnap.StatusMessage}'.");

        Console.WriteLine("AppUpdater checks passed: version formatting, non-installed safety, offline handling, mid-download pause guard, concurrency, and install error recovery.");
    }

    private static void Equal(string expected, string actual)
    {
        if (actual != expected) throw new Exception($"Expected '{expected}', got '{actual}'");
    }

    private sealed class FakeUpdateBackend : IAppUpdateBackend
    {
        public bool IsInstalled { get; set; }
        public string? CurrentVersion { get; set; }
        public AppUpdateRelease? NextRelease { get; set; }
        public Exception? CheckException { get; set; }
        public Exception? DownloadException { get; set; }
        public Exception? ApplyException { get; set; }
        public Task? CheckGate { get; set; }
        public Task? DownloadGate { get; set; }
        public Action? OnDownload { get; set; }
        public int CheckCalls { get; private set; }
        public int DownloadCalls { get; private set; }
        public int ApplyCalls { get; private set; }

        public async Task<AppUpdateRelease?> CheckForUpdatesAsync(CancellationToken cancellationToken)
        {
            CheckCalls++;
            if (CheckGate is not null) await CheckGate.WaitAsync(cancellationToken);
            if (CheckException is not null) throw CheckException;
            return NextRelease;
        }

        public async Task DownloadUpdatesAsync(AppUpdateRelease release, Action<int>? progress, CancellationToken cancellationToken)
        {
            DownloadCalls++;
            progress?.Invoke(25);
            if (DownloadGate is not null) await DownloadGate.WaitAsync(cancellationToken);
            OnDownload?.Invoke();
            if (DownloadException is not null) throw DownloadException;
            progress?.Invoke(100);
        }

        public void ApplyUpdatesAndRestart(AppUpdateRelease release)
        {
            ApplyCalls++;
            if (ApplyException is not null) throw ApplyException;
        }
    }
}
