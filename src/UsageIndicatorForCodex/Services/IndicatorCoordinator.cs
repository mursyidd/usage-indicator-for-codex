using System.IO;
using System.Windows.Threading;
using UsageIndicatorForCodex.Core;
using UsageIndicatorForCodex.Interop;
using UsageIndicatorForCodex.Views;

namespace UsageIndicatorForCodex.Services;

internal sealed class IndicatorCoordinator : IDisposable
{
    private readonly CodexWindowTracker _tracker;
    private readonly IUsageProvider _usageProvider;
    private readonly UsageOverlayWindow _overlay;
    private readonly UserSettingsStore _settingsStore;
    private readonly DispatcherTimer _refreshTimer;
    private readonly CoalescingRefreshRunner _refreshRunner = new();
    private UserSettings _settings;
    private nint _activeCodexWindow;
    private bool _activeCodexWindowIsMinimized;
    private IndicatorState _lastState = IndicatorState.Loading;
    private UnavailableReason _lastUnavailableReason = UnavailableReason.Provider;
    private UsageReading? _reading;
    private UsageSnapshot? _snapshot;
    private DateTimeOffset _lastRefresh = DateTimeOffset.MinValue;
    private int _refreshGeneration;
    private bool _disposed;

    public IndicatorCoordinator(CodexWindowTracker tracker, IUsageProvider usageProvider, UsageOverlayWindow overlay, UserSettingsStore settingsStore)
    {
        _tracker = tracker;
        _usageProvider = usageProvider;
        _overlay = overlay;
        _settingsStore = settingsStore;
        _settings = settingsStore.Load();
        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(5) };
        _refreshTimer.Tick += async (_, _) => await RefreshAsync(force: true);
        _tracker.WindowChanged += TrackerOnWindowChanged;
        _overlay.RetryRequested += async (_, _) => await RefreshAsync(force: true);
    }

    public void Start()
    {
        _tracker.Start();
        _refreshTimer.Start();
    }

    public void ToggleEnabled()
    {
        if (_disposed)
        {
            return;
        }

        var updated = _settings with { Enabled = !_settings.Enabled };
        try
        {
            _settingsStore.Save(updated);
        }
        catch (IOException)
        {
            return;
        }
        catch (UnauthorizedAccessException)
        {
            return;
        }

        _settings = updated;
        if (_settings.Enabled)
        {
            if (_activeCodexWindow != 0)
            {
                _overlay.SetOwner(_activeCodexWindow);
            }

            UpdatePlacement();
            _ = RefreshAsync(force: true);
        }
        else
        {
            InvalidateUsage();
            _refreshRunner.Cancel();
            _overlay.Hide();
        }
    }

    public void SetCreditExpiryEnabled(bool enabled)
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(IndicatorCoordinator));
        }

        if (_settings.CreditExpiryEnabled == enabled)
        {
            _settingsStore.EnsurePersisted(_settings, saved => saved.CreditExpiryEnabled == enabled);
            return;
        }

        var updated = _settings with { CreditExpiryEnabled = enabled };
        _settingsStore.Save(updated);
        _settings = updated;

        if (_settings.Enabled)
        {
            UpdatePlacement();
        }
    }

    public void SetUsageWindowPreference(UsageWindowPreference preference)
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(IndicatorCoordinator));
        }

        if (_settings.UsageWindow == preference)
        {
            _settingsStore.EnsurePersisted(_settings, saved => saved.UsageWindow == preference);
            return;
        }

        var updated = _settings with { UsageWindow = preference };
        _settingsStore.Save(updated);
        _settings = updated;

        if (!_settings.Enabled)
        {
            return;
        }

        if (_lastState == IndicatorState.Unavailable && _lastUnavailableReason == UnavailableReason.Provider)
        {
            UpdatePlacement();
            return;
        }

        if (_reading is not null)
        {
            _snapshot = IndicatorPresentation.SelectSnapshot(_reading, _settings.UsageWindow);
            if (_snapshot is not null)
            {
                Render(IndicatorState.Available, _snapshot);
            }
            else
            {
                Render(IndicatorState.Unavailable, null, UnavailableReason.Selection);
            }
        }
        else
        {
            UpdatePlacement();
        }
    }

    private void TrackerOnWindowChanged(object? sender, CodexWindowChangedEventArgs eventArgs)
    {
        _ = _overlay.Dispatcher.InvokeAsync(async () =>
        {
            if (_disposed)
            {
                return;
            }

            if (eventArgs.Change == CodexWindowChange.Minimized)
            {
                _activeCodexWindowIsMinimized = true;
                _refreshGeneration++;
                _refreshRunner.Cancel();
                _overlay.Hide();
                return;
            }

            if (eventArgs.Change == CodexWindowChange.Detached || eventArgs.WindowHandle is null)
            {
                _activeCodexWindow = 0;
                _activeCodexWindowIsMinimized = false;
                InvalidateUsage();
                _refreshRunner.Cancel();
                _overlay.SetOwner(0);
                _overlay.Hide();
                return;
            }

            _activeCodexWindow = eventArgs.WindowHandle.Value;
            _activeCodexWindowIsMinimized = false;
            if (!_settings.Enabled)
            {
                _overlay.Hide();
                return;
            }

            _overlay.SetOwner(_activeCodexWindow);
            UpdatePlacement();
            if (eventArgs.Change == CodexWindowChange.BoundsChanged)
            {
                return;
            }

            if (eventArgs.Change == CodexWindowChange.Attached ||
                (eventArgs.Change is CodexWindowChange.Activated or CodexWindowChange.Restored
                    && (_snapshot is null
                        || (_lastState == IndicatorState.Loading && eventArgs.Change == CodexWindowChange.Restored)
                        || DateTimeOffset.UtcNow - _lastRefresh > TimeSpan.FromMinutes(1))))
            {
                await RefreshAsync(force: true);
            }
        });
    }

    private async Task RefreshOnceAsync(bool force, CancellationToken cancellationToken)
    {
        if (_disposed
            || !_settings.Enabled
            || _activeCodexWindow == 0
            || _activeCodexWindowIsMinimized
            || (!force && DateTimeOffset.UtcNow - _lastRefresh < TimeSpan.FromMinutes(1)))
        {
            return;
        }

        var generation = ++_refreshGeneration;
        Render(IndicatorState.Loading, null);
        try
        {
            var reading = await _usageProvider.ReadAsync(cancellationToken);
            if (_disposed
                || !_settings.Enabled
                || cancellationToken.IsCancellationRequested
                || generation != _refreshGeneration
                || _activeCodexWindow == 0
                || _activeCodexWindowIsMinimized)
            {
                return;
            }

            ApplyReading(reading);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            if (!_disposed
                && _settings.Enabled
                && !cancellationToken.IsCancellationRequested
                && generation == _refreshGeneration
                && _activeCodexWindow != 0
                && !_activeCodexWindowIsMinimized)
            {
                _lastRefresh = DateTimeOffset.UtcNow;
                _reading = null;
                _snapshot = null;
                Render(IndicatorState.Unavailable, null, UnavailableReason.Provider);
            }
        }
    }

    private void ApplyReading(UsageReading reading)
    {
        if (_reading is not null && !string.Equals(_reading.AccountFingerprint, reading.AccountFingerprint, StringComparison.Ordinal))
        {
            InvalidateUsage();
            Render(IndicatorState.Loading, null);
        }

        _reading = reading;
        _lastRefresh = DateTimeOffset.UtcNow;
        _snapshot = IndicatorPresentation.SelectSnapshot(reading, _settings.UsageWindow);
        if (_snapshot is not null)
        {
            Render(IndicatorState.Available, _snapshot);
        }
        else
        {
            Render(IndicatorState.Unavailable, null, UnavailableReason.Selection);
        }
    }

    private void InvalidateUsage()
    {
        _refreshGeneration++;
        _reading = null;
        _snapshot = null;
        _lastRefresh = DateTimeOffset.MinValue;
    }

    private void Render(IndicatorState state, UsageSnapshot? snapshot, UnavailableReason unavailableReason = UnavailableReason.Provider)
    {
        _lastState = state;
        _lastUnavailableReason = unavailableReason;

        if (_activeCodexWindow == 0
            || _activeCodexWindowIsMinimized
            || !_tracker.TryGetWindowRect(_activeCodexWindow, out var rect))
        {
            _overlay.Hide();
            return;
        }

        var layout = _overlay.Render(
            state,
            snapshot,
            _settings.CreditExpiryEnabled,
            IndicatorPresentation.GetAvailableOverlayWidth(rect.Width),
            unavailableReason,
            _settings.UsageWindow);
        if (layout == OverlayLayout.Hidden)
        {
            _overlay.Hide();
            return;
        }

        _overlay.Show();
        _overlay.Position(_activeCodexWindow, rect, _settings);
    }

    private void UpdatePlacement()
    {
        Render(_lastState, _snapshot, _lastUnavailableReason);
    }

    internal UsageSnapshot? Snapshot => _snapshot;
    internal Task RefreshAsync(bool force = true) => _refreshRunner.RunAsync(cancellationToken => RefreshOnceAsync(force, cancellationToken));

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _refreshTimer.Stop();
        _tracker.WindowChanged -= TrackerOnWindowChanged;
        _refreshRunner.Cancel();
        _tracker.Dispose();
        _overlay.Close();
    }
}
