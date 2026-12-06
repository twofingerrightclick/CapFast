using System.Net.Http;
using System.Reflection;
using Velopack;
using Velopack.Sources;

namespace CapFast.Core;

public enum AppUpdateState
{
    NotInstalled,
    Idle,
    Checking,
    UpToDate,
    UpdateAvailable,
    Downloading,
    Applying,
    Error
}

public sealed record AppUpdateRelease(string Version, object? NativeUpdate = null);

public sealed record AppUpdateSnapshot(
    bool IsInstalled,
    string CurrentVersion,
    AppUpdateState State,
    string? AvailableVersion,
    int DownloadProgress,
    string StatusMessage,
    bool IsBusy,
    bool HasUpdateAvailable)
{
    public bool CanCheckForUpdates => IsInstalled && !IsBusy;
    public bool CanDownloadAndRestart(bool isCaptionsPaused) =>
        IsInstalled && isCaptionsPaused && !IsBusy && HasUpdateAvailable;
}

public interface IAppUpdateBackend
{
    bool IsInstalled { get; }
    string? CurrentVersion { get; }
    Task<AppUpdateRelease?> CheckForUpdatesAsync(CancellationToken cancellationToken);
    Task DownloadUpdatesAsync(AppUpdateRelease release, Action<int>? progress, CancellationToken cancellationToken);
    void ApplyUpdatesAndRestart(AppUpdateRelease release);
}

public sealed class VelopackUpdateBackend : IAppUpdateBackend
{
    public const string RepositoryUrl = "https://github.com/twofingerrightclick/CapFast";
    private readonly UpdateManager? _manager;

    public VelopackUpdateBackend(string repositoryUrl = RepositoryUrl)
    {
        try
        {
            var source = new GithubSource(repositoryUrl, null, false);
            _manager = new UpdateManager(source);
        }
        catch
        {
            _manager = null;
        }
    }

    public bool IsInstalled
    {
        get
        {
            try { return _manager?.IsInstalled == true; }
            catch { return false; }
        }
    }

    public string? CurrentVersion
    {
        get
        {
            try { return _manager?.CurrentVersion?.ToString(); }
            catch { return null; }
        }
    }

    public async Task<AppUpdateRelease?> CheckForUpdatesAsync(CancellationToken cancellationToken)
    {
        if (_manager is null || !IsInstalled) return null;
        cancellationToken.ThrowIfCancellationRequested();
        var info = await _manager.CheckForUpdatesAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        if (info is null) return null;
        return new AppUpdateRelease(info.TargetFullRelease.Version.ToString(), info);
    }

    public async Task DownloadUpdatesAsync(AppUpdateRelease release, Action<int>? progress, CancellationToken cancellationToken)
    {
        if (_manager is null || !IsInstalled)
            throw new InvalidOperationException("CapFast is not running from an installed Velopack package.");
        if (release.NativeUpdate is not UpdateInfo info)
            throw new InvalidOperationException("Update metadata is missing.");
        await _manager.DownloadUpdatesAsync(info, progress, cancellationToken).ConfigureAwait(false);
    }

    public void ApplyUpdatesAndRestart(AppUpdateRelease release)
    {
        if (_manager is null || !IsInstalled)
            throw new InvalidOperationException("CapFast is not running from an installed Velopack package.");
        if (release.NativeUpdate is not UpdateInfo info)
            throw new InvalidOperationException("Update metadata is missing.");
        _manager.ApplyUpdatesAndRestart(info);
    }
}

public sealed class AppUpdater
{
    private readonly object _sync = new();
    private readonly IAppUpdateBackend _backend;
    private readonly bool _isWindows;
    private AppUpdateRelease? _pendingRelease;
    private AppUpdateState _state;
    private string? _availableVersion;
    private int _downloadProgress;
    private string _statusMessage;
    private bool _inFlight;

    public AppUpdater()
        : this(new VelopackUpdateBackend(), OperatingSystem.IsWindows(), ReadAssemblyVersion(typeof(AppUpdater).Assembly))
    { }

    public AppUpdater(IAppUpdateBackend backend, bool isWindows, string? fallbackVersion = null)
    {
        _backend = backend;
        _isWindows = isWindows;
        IsInstalled = isWindows && SafeIsInstalled(backend);
        CurrentVersion = FormatVersion(IsInstalled ? SafeCurrentVersion(backend) : null, fallbackVersion);
        _state = IsInstalled ? AppUpdateState.Idle : AppUpdateState.NotInstalled;
        _statusMessage = IsInstalled ? "" : NotInstalledMessage(isWindows);
    }

    public event Action? Changed;

    public bool IsInstalled { get; }
    public string CurrentVersion { get; }

    public AppUpdateState State
    {
        get { lock (_sync) { return _state; } }
    }

    public string? AvailableVersion
    {
        get { lock (_sync) { return _availableVersion; } }
    }

    public int DownloadProgress
    {
        get { lock (_sync) { return _downloadProgress; } }
    }

    public string StatusMessage
    {
        get { lock (_sync) { return _statusMessage; } }
    }

    public bool IsBusy
    {
        get
        {
            lock (_sync)
            {
                return _inFlight || _state is AppUpdateState.Checking or AppUpdateState.Downloading or AppUpdateState.Applying;
            }
        }
    }

    public bool HasUpdateAvailable
    {
        get
        {
            lock (_sync) { return _pendingRelease is not null; }
        }
    }

    public bool CanCheckForUpdates => GetSnapshot().CanCheckForUpdates;

    public bool CanDownloadAndRestart(bool isCaptionsPaused) =>
        GetSnapshot().CanDownloadAndRestart(isCaptionsPaused);

    public AppUpdateSnapshot GetSnapshot()
    {
        lock (_sync)
        {
            var isBusy = _inFlight || _state is AppUpdateState.Checking or AppUpdateState.Downloading or AppUpdateState.Applying;
            return new AppUpdateSnapshot(
                IsInstalled,
                CurrentVersion,
                _state,
                _availableVersion,
                _downloadProgress,
                _statusMessage,
                isBusy,
                _pendingRelease is not null);
        }
    }

    public async Task CheckForUpdatesAsync(bool silent = false, CancellationToken cancellationToken = default)
    {
        if (!IsInstalled)
        {
            if (!silent)
            {
                lock (_sync)
                {
                    _state = AppUpdateState.NotInstalled;
                    _statusMessage = NotInstalledMessage(_isWindows);
                }
                NotifyChanged();
            }
            return;
        }

        lock (_sync)
        {
            if (_inFlight) return;
            _inFlight = true;
            if (!silent)
            {
                _state = AppUpdateState.Checking;
                _statusMessage = "Checking for updates…";
            }
        }
        if (!silent) NotifyChanged();

        try
        {
            var release = await _backend.CheckForUpdatesAsync(cancellationToken).ConfigureAwait(false);
            lock (_sync)
            {
                _inFlight = false;
                if (release is not null && !string.IsNullOrWhiteSpace(release.Version))
                {
                    var version = FormatVersion(release.Version, null);
                    _pendingRelease = release with { Version = version };
                    _availableVersion = version;
                    _state = AppUpdateState.UpdateAvailable;
                    _statusMessage = $"Update {version} is available.";
                }
                else
                {
                    _pendingRelease = null;
                    _availableVersion = null;
                    _state = silent ? AppUpdateState.Idle : AppUpdateState.UpToDate;
                    _statusMessage = silent ? "" : $"CapFast {CurrentVersion} is up to date.";
                }
            }
            NotifyChanged();
        }
        catch (Exception ex)
        {
            lock (_sync)
            {
                _inFlight = false;
                if (silent)
                {
                    if (_pendingRelease is null)
                    {
                        _state = AppUpdateState.Idle;
                        _statusMessage = "";
                    }
                    return;
                }
                _state = AppUpdateState.Error;
                _statusMessage = FormatCheckError(ex);
            }
            NotifyChanged();
        }
    }

    public async Task<bool> DownloadAndRestartAsync(Func<bool> isCaptionsPaused, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(isCaptionsPaused);

        AppUpdateRelease? release;
        lock (_sync)
        {
            if (!IsInstalled || !isCaptionsPaused() || _inFlight || _pendingRelease is null)
                return false;
            _inFlight = true;
            release = _pendingRelease;
            _state = AppUpdateState.Downloading;
            _downloadProgress = 0;
            _statusMessage = $"Downloading CapFast {release.Version}…";
        }
        NotifyChanged();

        try
        {
            var lastReported = -1;
            await _backend.DownloadUpdatesAsync(release, progress =>
            {
                var clamped = Math.Clamp(progress, 0, 100);
                var shouldNotify = false;
                lock (_sync)
                {
                    if (clamped != lastReported && (clamped == 100 || clamped - lastReported >= 5 || lastReported < 0))
                    {
                        lastReported = clamped;
                        _downloadProgress = clamped;
                        _statusMessage = $"Downloading CapFast {release.Version}… {clamped}%";
                        shouldNotify = true;
                    }
                }
                if (shouldNotify) NotifyChanged();
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            lock (_sync)
            {
                _inFlight = false;
                _state = AppUpdateState.UpdateAvailable;
                _downloadProgress = 0;
                _statusMessage = $"Update {release.Version} is available.";
            }
            NotifyChanged();
            return false;
        }
        catch
        {
            lock (_sync)
            {
                _inFlight = false;
                _state = AppUpdateState.Error;
                _downloadProgress = 0;
                _statusMessage = $"Could not download update {release.Version}. Check your internet connection and try again.";
            }
            NotifyChanged();
            return false;
        }

        // Re-check live caption state right before restarting so captions started mid-download are never interrupted.
        if (!isCaptionsPaused())
        {
            lock (_sync)
            {
                _inFlight = false;
                _state = AppUpdateState.UpdateAvailable;
                _downloadProgress = 100;
                _statusMessage = $"Update {release.Version} downloaded, but captions are running. Pause captions and click Download & restart to install.";
            }
            NotifyChanged();
            return false;
        }

        lock (_sync)
        {
            _state = AppUpdateState.Applying;
            _downloadProgress = 100;
            _statusMessage = $"Restarting to install CapFast {release.Version}…";
        }
        NotifyChanged();

        try
        {
            _backend.ApplyUpdatesAndRestart(release);
            lock (_sync) { _inFlight = false; }
            return true;
        }
        catch
        {
            lock (_sync)
            {
                _inFlight = false;
                _state = AppUpdateState.Error;
                _statusMessage = $"Could not install update {release.Version}. Close any other CapFast windows and try again.";
            }
            NotifyChanged();
            return false;
        }
    }

    public static string FormatVersion(string? primary, string? fallback)
    {
        var raw = !string.IsNullOrWhiteSpace(primary) ? primary : fallback;
        if (string.IsNullOrWhiteSpace(raw)) return "dev";
        var cleaned = raw.Trim();
        var plus = cleaned.IndexOf('+');
        if (plus >= 0) cleaned = cleaned[..plus];
        if (cleaned.StartsWith('v') || cleaned.StartsWith('V')) cleaned = cleaned[1..];
        return string.IsNullOrWhiteSpace(cleaned) ? "dev" : cleaned;
    }

    public static string? ReadAssemblyVersion(Assembly assembly)
    {
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational)) return informational;
        var version = assembly.GetName().Version;
        return version is null ? null : $"{version.Major}.{version.Minor}.{version.Build}";
    }

    private static bool SafeIsInstalled(IAppUpdateBackend backend)
    {
        try { return backend.IsInstalled; }
        catch { return false; }
    }

    private static string? SafeCurrentVersion(IAppUpdateBackend backend)
    {
        try { return backend.CurrentVersion; }
        catch { return null; }
    }

    private static string NotInstalledMessage(bool isWindows) => isWindows
        ? "Automatic updates are available in the installed Windows app."
        : "Automatic updates are currently available on Windows.";

    private static string FormatCheckError(Exception ex) => ex switch
    {
        HttpRequestException or TaskCanceledException =>
            "Could not reach GitHub to check for updates. Check your internet connection and try again.",
        _ => "Could not check for updates right now. Try again later."
    };

    private void NotifyChanged() => Changed?.Invoke();
}
