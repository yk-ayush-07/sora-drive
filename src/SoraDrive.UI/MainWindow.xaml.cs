using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using SoraDrive.Core.Models;
using SoraDrive.SyncEngine;
using SoraDrive.UI.ViewModels;
using WinForms = System.Windows.Forms;

namespace SoraDrive.UI;

public partial class MainWindow : Window
{
    private readonly SoraSyncOrchestrator _orchestrator;
    private readonly System.Windows.Threading.DispatcherTimer _refreshCoalesceTimer;
    private readonly System.Windows.Threading.DispatcherTimer _perfLiveTimer;
    private readonly PerformanceDashboardViewModel _perfViewModel;
    private bool _perfTabActive;
    private VideoBackdropRenderer? _backdropRenderer;
    private PaletteWindow? _paletteWindow;
    private Core.Services.ReleaseUpdateInfo? _availableUpdate;
    private bool _isInstallingUpdate;
    private bool _cachedExplorerIntegrated;
    private bool _cachedStartOnLogin;
    private bool _suppressEvents;

    public MainWindow(SoraSyncOrchestrator orchestrator)
    {
        _orchestrator = orchestrator;
        _suppressEvents = true;
        try
        {
            InitializeComponent();
        }
        finally
        {
            _suppressEvents = false;
        }

        _refreshCoalesceTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(120)
        };
        _refreshCoalesceTimer.Tick += (_, _) =>
        {
            _refreshCoalesceTimer.Stop();
            RefreshUi();
        };

        LoadLocalOAuthDefaults();
        SyncCacheComboSelection();
        RefreshShellFlags();
        RefreshUi();

        // Performance dashboard ViewModel (decoupled from WPF HWND, unit-testable).
        var emptySnapshot = new PerformanceSnapshot();
        var emptyStatus = new SyncStatusSnapshot(false, false, 0, 0, 0, 0, 0, [], null);
        _perfViewModel = new PerformanceDashboardViewModel(emptySnapshot, emptyStatus, [], new Dictionary<string, GameReadinessReport>());

        // Perf live timer: ~1s tick, runs only while the Performance tab is active.
        _perfLiveTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _perfLiveTimer.Tick += (_, _) =>
        {
            if (_perfTabActive)
                RefreshPerfUi();
        };

        _orchestrator.StatusChanged += ScheduleRefreshUi;
        ContentRendered += OnFirstContentRendered;
    }

    private void OnFirstContentRendered(object? sender, EventArgs e)
    {
        ContentRendered -= OnFirstContentRendered;
        InitializeBackdropVideo();
        _ = CheckForAppUpdateAsync();
    }

    private void ScheduleRefreshUi()
    {
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (!_refreshCoalesceTimer.IsEnabled)
                _refreshCoalesceTimer.Start();
        });
    }

    private void RefreshShellFlags()
    {
        _cachedExplorerIntegrated = ExplorerIntegrationManager.IsExplorerIntegrated();
        _cachedStartOnLogin = ExplorerIntegrationManager.IsStartOnWindowsLoginEnabled();
    }

    private void InitializeBackdropVideo()
    {
        if (!_orchestrator.CurrentConfig.EnableVideoBackdrop)
        {
            BackdropImage.Visibility = Visibility.Collapsed;
            return;
        }

        StartBackdropRendererIfReady();
    }

    private void StartBackdropRendererIfReady()
    {
        if (_backdropRenderer is not null)
        {
            BackdropImage.Visibility = Visibility.Visible;
            _backdropRenderer.SetPaused(!IsVisible);
            return;
        }

        string localBackdrop = Path.Combine(AppContext.BaseDirectory, "Assets", "backdrop.mp4");
        if (!File.Exists(localBackdrop)) return;

        BackdropImage.Visibility = Visibility.Visible;
        _backdropRenderer = new VideoBackdropRenderer(BackdropImage, localBackdrop);
        _backdropRenderer.Start();
        IsVisibleChanged += (_, _) =>
        {
            bool enabled = _orchestrator.CurrentConfig.EnableVideoBackdrop;
            _backdropRenderer?.SetPaused(!enabled || !IsVisible);
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WindowBackdropHelper.ApplyAbyssDarkChrome(this);
    }

    private async Task CheckForAppUpdateAsync()
    {
        Version current = typeof(MainWindow).Assembly.GetName().Version ?? new Version(1, 0, 0);
        var info = await Core.Services.UpdateChecker.CheckForUpdateAsync(_orchestrator.CurrentConfig.UpdateManifestUrl, current);
        if (info is not { IsUpdateAvailable: true }) return;

        await Dispatcher.InvokeAsync(() =>
        {
            _availableUpdate = info;
            UpdateAvailableBtn.Content = $"Update {info.VersionTag}";
            UpdateAvailableBtn.Visibility = Visibility.Visible;
        });
    }

    private async void UpdateAvailable_Click(object sender, RoutedEventArgs e)
    {
        if (_availableUpdate is null || _isInstallingUpdate) return;
        await InstallOrOpenUpdateAsync(_availableUpdate);
    }

    private async Task InstallOrOpenUpdateAsync(Core.Services.ReleaseUpdateInfo info)
    {
        if (!Core.Services.UpdateChecker.IsDirectInstallerUrl(info.DownloadUrl))
        {
            if (Uri.TryCreate(info.DownloadUrl, UriKind.Absolute, out var uri) &&
                uri.Scheme == Uri.UriSchemeHttps)
            {
                Process.Start(new ProcessStartInfo(info.DownloadUrl) { UseShellExecute = true });
            }
            return;
        }

        var res = System.Windows.MessageBox.Show(
            $"Download and silently install Sora Drive {info.VersionTag} now?\nSora Drive will close during upgrade and apply cleanly.",
            "Sora Drive Updater",
            MessageBoxButton.YesNo,
            MessageBoxImage.Information);
        if (res != MessageBoxResult.Yes) return;

        _isInstallingUpdate = true;
        UpdateAvailableBtn.IsEnabled = false;
        try
        {
            var progress = new Progress<double>(pct =>
                UpdateAvailableBtn.Content = $"Downloading {pct:0}%...");

            string installerPath = await Core.Services.UpdateChecker.DownloadInstallerAsync(
                info.DownloadUrl,
                info.VersionTag,
                info.Sha256,
                progress);

            UpdateAvailableBtn.Content = "Installing...";
            Process.Start(new ProcessStartInfo(installerPath)
            {
                Arguments = "/SILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /FORCECLOSEAPPLICATIONS",
                UseShellExecute = true
            });
            System.Windows.Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(
                $"Auto-update failed: {ex.Message}",
                "Sora Drive Updater",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            UpdateAvailableBtn.Content = $"Update {info.VersionTag}";
            UpdateAvailableBtn.IsEnabled = true;
        }
        finally
        {
            _isInstallingUpdate = false;
        }
    }

    private void NavTab_Checked(object sender, RoutedEventArgs e)
    {
        if (WorkspaceTabs is null) return;
        if (sender is System.Windows.Controls.RadioButton rb &&
            int.TryParse(rb.Tag?.ToString(), out int idx))
        {
            WorkspaceTabs.SelectedIndex = idx;
            SetPerfTabActive(idx == 4);
        }
    }

    private void SetPerfTabActive(bool active)
    {
        if (_perfTabActive == active) return;
        _perfTabActive = active;
        if (active)
        {
            _perfLiveTimer.Start();
            RefreshPerfUi();
        }
        else
        {
            _perfLiveTimer.Stop();
        }
    }

    private void ManageMounts_Click(object sender, RoutedEventArgs e)
    {
        if (AccountsNav is not null)
            AccountsNav.IsChecked = true;
    }

    private void BrandLogo_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (OverviewNav is not null)
            OverviewNav.IsChecked = true;
    }

    private void LoadLocalOAuthDefaults()
    {
        try
        {
            string defaultsPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SoraDrive",
                "oauth-defaults.json");
            if (!File.Exists(defaultsPath)) return;

            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(defaultsPath));
            if ((doc.RootElement.TryGetProperty("googleClientId", out var gcid) || doc.RootElement.TryGetProperty("clientId", out gcid)) &&
                !string.IsNullOrWhiteSpace(gcid.GetString()))
                ClientIdBox.Text = gcid.GetString()!;
            if ((doc.RootElement.TryGetProperty("googleClientSecret", out var gcsec) || doc.RootElement.TryGetProperty("clientSecret", out gcsec)) &&
                !string.IsNullOrWhiteSpace(gcsec.GetString()))
                ClientSecretBox.Password = gcsec.GetString()!;
            if (doc.RootElement.TryGetProperty("dropboxAppKey", out var dak) && !string.IsNullOrWhiteSpace(dak.GetString()))
                DropboxAppKeyBox.Text = dak.GetString()!;
            if (doc.RootElement.TryGetProperty("dropboxAppSecret", out var dsec) && !string.IsNullOrWhiteSpace(dsec.GetString()))
                DropboxAppSecretBox.Password = dsec.GetString()!;
            if (doc.RootElement.TryGetProperty("onedriveClientId", out var ocid) && !string.IsNullOrWhiteSpace(ocid.GetString()))
                OneDriveClientIdBox.Text = ocid.GetString()!;
            if (doc.RootElement.TryGetProperty("onedriveClientSecret", out var osec) && !string.IsNullOrWhiteSpace(osec.GetString()))
                OneDriveClientSecretBox.Password = osec.GetString()!;
        }
        catch
        {
            // Ignore malformed optional defaults file
        }
    }

    private void SyncCacheComboSelection()
    {
        _suppressEvents = true;
        long current = _orchestrator.CurrentConfig.MaxCacheBytes;
        foreach (ComboBoxItem item in CacheCapCombo.Items)
        {
            if (long.TryParse(item.Tag?.ToString(), out long val) && val == current)
            {
                CacheCapCombo.SelectedItem = item;
                break;
            }
        }
        if (CacheCapCombo.SelectedIndex < 0)
            CacheCapCombo.SelectedIndex = 1; // 2 GB default
        _suppressEvents = false;
    }

    private void RefreshUi()
    {
        _suppressEvents = true;
        var status = _orchestrator.GetStatus();
        SpaceSavedText.Text = FormatBytes(status.SpaceSavedBytes);
        FilesCountText.Text = status.TotalFiles.ToString("N0");
        CacheUsedText.Text = $"{FormatBytes(status.CacheUsedBytes)} / {FormatBytes(status.CacheMaxBytes)}";

        if (_orchestrator.IsVaultUnlocked)
        {
            VaultStatusBadge.Text = "Unlocked";
            VaultActionButton.Content = "Re-Unlock Vault";
        }
        else if (_orchestrator.HasMasterKey)
        {
            VaultStatusBadge.Text = "Locked (Enter Passphrase)";
            VaultActionButton.Content = "Unlock Vault";
        }
        else
        {
            VaultStatusBadge.Text = "Not Initialized";
            VaultActionButton.Content = "Create Vault";
        }

        SyncRootPathBox.Text = _orchestrator.CurrentConfig.SyncRootPath;
        SyncDriveLetterSelection();
        bool integrated = _cachedExplorerIntegrated;
        ExplorerStatusBadge.Text = integrated ? "Integrated (Sidebar + Menu)" : "Not Registered";
        ToggleExplorerBtn.Content = integrated
            ? "Remove Explorer Sidebar & Menu"
            : "Pin to Explorer Sidebar & Right-Click Menu";
        StartOnLoginCheck.IsChecked = _cachedStartOnLogin;
        AnimatedBackdropCheck.IsChecked = _orchestrator.CurrentConfig.EnableVideoBackdrop;
        PauseSyncBtn.Content = status.IsPaused ? "Resume Syncing" : "Pause Syncing";
        if (!UpdateManifestUrlBox.IsKeyboardFocusWithin)
            UpdateManifestUrlBox.Text = _orchestrator.CurrentConfig.UpdateManifestUrl ?? string.Empty;

        var accounts = _orchestrator.CurrentConfig.Accounts.ToList();
        var mountItems = new List<object>(accounts.Count);
        long totalQuotaUsed = 0;
        long totalQuotaCapacity = 0;
        long totalAllUsed = 0;
        int cappedCount = 0;

        foreach (var a in accounts)
        {
            var quota = _orchestrator.GetAccountQuota(a.AccountId);
            var (pct, leftText, rightText, barBrush) = FormatStorageSummary(quota);
            bool needsReauth = _orchestrator.IsAccountNeedsReauth(a.AccountId);

            totalAllUsed += quota.UsedBytes;
            if (quota.TotalBytes is > 0)
            {
                totalQuotaUsed += quota.UsedBytes;
                totalQuotaCapacity += quota.TotalBytes.Value;
                cappedCount++;
            }

            mountItems.Add(new
            {
                a.AccountId,
                a.DisplayName,
                ProviderBadge = FormatProviderBadge(a.ProviderId),
                BadgeBackground = FormatProviderTint(a.ProviderId),
                Subtitle = $"{_orchestrator.GetAccountSyncState(a.AccountId)} · Encrypt: {(a.EncryptUploadsByDefault ? "On" : "Off")}",
                ReauthVisibility = needsReauth ? Visibility.Visible : Visibility.Collapsed,
                StoragePercent = pct,
                StorageLeft = leftText,
                StorageRight = rightText,
                StorageBarBrush = barBrush
            });
        }

        AccountsList.ItemsSource = mountItems;
        UpdateMountsStorageSummary(accounts.Count, totalQuotaUsed, totalQuotaCapacity, totalAllUsed, cappedCount);

        string? selectedTarget = TargetAccountCombo.SelectedValue as string;
        TargetAccountCombo.ItemsSource = accounts;
        if (selectedTarget is not null && accounts.Any(a => a.AccountId == selectedTarget))
            TargetAccountCombo.SelectedValue = selectedTarget;
        else if (accounts.Count > 0)
            TargetAccountCombo.SelectedIndex = 0;

            var allTasks = _orchestrator.GetUploadTasks();
            var prioritizedTasks = allTasks
                .OrderBy(t => t.State switch
                {
                    Core.Models.UploadState.Uploading => 0,
                    Core.Models.UploadState.Failed => 1,
                    Core.Models.UploadState.Queued => 2,
                    Core.Models.UploadState.Paused => 3,
                    _ => 4
                })
                .Take(25)
                .Select(t => new
                {
                    t.TaskId,
                    t.FileName,
                    StatusDetail = $"{t.State} · {FormatBytes(t.UploadedBytes)} / {FormatBytes(t.TotalBytes)}{(t.ErrorMessage is not null ? $" · {t.ErrorMessage}" : "")}",
                    ProgressPercent = t.TotalBytes > 0
                        ? Math.Clamp(t.UploadedBytes * 100.0 / t.TotalBytes, 0, 100)
                        : (t.State == Core.Models.UploadState.Completed ? 100.0 : 0.0),
                    ActionLabel = t.State == Core.Models.UploadState.Failed ? "Retry" : "Cancel",
                    ActionVisibility = t.State is Core.Models.UploadState.Completed or Core.Models.UploadState.Cancelled
                        ? Visibility.Collapsed
                        : Visibility.Visible
                })
                .ToList();

            UploadsList.ItemsSource = prioritizedTasks;
            ClearFinishedUploadsBtn.Visibility = allTasks.Any(t => t.State is Core.Models.UploadState.Completed or Core.Models.UploadState.Cancelled)
                ? Visibility.Visible
                : Visibility.Collapsed;
            UploadsOverflowText.Text = allTasks.Count > prioritizedTasks.Count
                ? $"Showing {prioritizedTasks.Count} of {allTasks.Count} transfers"
                : allTasks.Count > 0
                    ? $"{allTasks.Count} transfer(s)"
                    : "Chunk stream status";

        SubtitleText.Text = !string.IsNullOrEmpty(status.LastError)
            ? $"Notice: {status.LastError}"
            : $"{accounts.Count} account(s) connected · Streaming on-demand placeholders";

        var activity = _orchestrator.GetRecentActivity();
        ActivityList.ItemsSource = activity.Count > 0 ? activity : new[] { "Waiting for cloud connection or streaming activity..." };

        _suppressEvents = false;
    }

    // ------------------------------------------------------------------
    // Performance Dashboard
    // ------------------------------------------------------------------

    private void RefreshPerfUi()
    {
        if (!_perfTabActive) return;
        try
        {
            var snapshot = _orchestrator.GetPerformanceSnapshot();
            var status = _orchestrator.GetStatus();

            // Pinned games (genuine, from Gaming Mode).
            var pinnedGames = _orchestrator.GamingMode.PinnedGames;

            _perfViewModel.Refresh(snapshot, status);
            _perfViewModel.SetPinnedGames(pinnedGames);

            // Push formatted live metrics to the text blocks.
            Dispatcher.InvokeAsync(() =>
            {
                PerfCacheReadSpeed.Text = _perfViewModel.CacheReadSpeed;
                PerfCloudDownloadSpeed.Text = _perfViewModel.CloudDownloadSpeed;
                PerfCloudUploadSpeed.Text = _perfViewModel.CloudUploadSpeed;
                PerfCacheHitRatio.Text = _perfViewModel.CacheHitRatio;
                PerfCacheUtilization.Text = _perfViewModel.CacheUtilizationBytes
                    + $" ({_perfViewModel.CacheUtilizationPercent})";
                PerfActiveTransfers.Text = _perfViewModel.ActiveTransfers;
                PerfPendingSyncOps.Text = _perfViewModel.PendingSyncOps;
            });
        }
        catch
        {
            // Best-effort perf refresh; never crash the UI on telemetry errors.
        }
    }

    private async void WorkloadProfileCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents || !IsLoaded) return;
        if (WorkloadProfileCombo.SelectedItem is ComboBoxItem item &&
            Enum.TryParse<WorkloadProfile>(item.Tag?.ToString(), out var profile))
        {
            try
            {
                await _orchestrator.SetWorkloadProfileAsync(profile);
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show($"Failed to apply workload profile: {ex.Message}", "Sora Drive",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private void BackgroundSyncCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || !IsLoaded) return;
        if (BackgroundSyncCheck.IsChecked == true)
            _orchestrator.PauseBackgroundSync();
        else
            _orchestrator.ResumeBackgroundSync();
    }

    private void OfflineModeCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || !IsLoaded) return;
        if (OfflineModeCheck.IsChecked == true)
            _orchestrator.EnterOfflineMode();
        else
            _orchestrator.ExitOfflineMode();
    }

    private async void CacheWriteModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents || !IsLoaded) return;
        if (CacheWriteModeCombo.SelectedItem is ComboBoxItem item)
        {
            var mode = item.Tag?.ToString() switch
            {
                "WriteThrough" => CacheWriteMode.WriteThrough,
                _ => CacheWriteMode.WriteBack
            };
            try
            {
                await _orchestrator.SetWriteModeAsync(mode);
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show($"Failed to set cache write mode: {ex.Message}", "Sora Drive",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private async void VerifyCacheIntegrity_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var report = await _orchestrator.VerifyCacheIntegrityAsync();
            System.Windows.MessageBox.Show(
                $"Cache integrity verified.\nBlocks: {report.TotalBlocks}\nVerified: {report.Verified}\nCorrupted purged: {report.CorruptedPurged}",
                "Sora Drive", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Cache integrity check failed: {ex.Message}", "Sora Drive",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ExportTelemetry_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var snapshot = _orchestrator.GetPerformanceSnapshot();
            var csv = _perfViewModel.ExportMetricsCsv(snapshot);
            var json = _perfViewModel.ExportMetricsJson(snapshot);

            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Export Performance Metrics",
                FileName = "sora-metrics.json",
                DefaultExt = ".json",
                Filter = "JSON (*.json)|*.json|CSV (*.csv)|*.csv|All Files (*.*)|*.*"
            };
            if (dlg.ShowDialog() == true)
            {
                if (dlg.FilterIndex == 2)
                    File.WriteAllText(dlg.FileName, csv);
                else
                    File.WriteAllText(dlg.FileName, json);
            }
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Export failed: {ex.Message}", "Sora Drive",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void PinGameFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            using var dlg = new WinForms.FolderBrowserDialog
            {
                Description = "Select Game Folder to Pin",
            };
            if (dlg.ShowDialog() == WinForms.DialogResult.OK)
            {
                string folder = dlg.SelectedPath;
                string gameName = System.IO.Path.GetFileName(folder);
                await _orchestrator.PinGameAsync(folder, gameName);
                RefreshPerfUi();
            }
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Failed to pin game folder: {ex.Message}", "Sora Drive",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void VerifyReadiness_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var pinned = _orchestrator.GamingMode.PinnedGames;
            if (pinned.Count == 0)
            {
                System.Windows.MessageBox.Show("No pinned games. Pin a game folder first.", "Sora Drive",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var game = pinned[0];
            var report = await _orchestrator.VerifyGameReadinessAsync(game.FolderPath, game.GameName);
            var reports = new Dictionary<string, GameReadinessReport> { [game.FolderPath] = report };
            _perfViewModel.SetReadinessReports(reports);
            System.Windows.MessageBox.Show(
                $"Readiness for '{game.GameName}':\nHydrated: {report.HydratedFiles}/{report.TotalFiles}\nBytes: {FormatBytes(report.HydratedBytes)}/{FormatBytes(report.TotalBytes)}\nReady: {report.IsReady}\nMissing: {report.MissingFiles}\nCorrupt: {report.CorruptFiles}",
                "Sora Drive", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Readiness check failed: {ex.Message}", "Sora Drive",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void HydrateGame_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var pinned = _orchestrator.GamingMode.PinnedGames;
            if (pinned.Count == 0)
            {
                System.Windows.MessageBox.Show("No pinned games. Pin a game folder first.", "Sora Drive",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var game = pinned[0];
            await _orchestrator.HydrateGameAsync(game.FolderPath);
            var report = await _orchestrator.VerifyGameReadinessAsync(game.FolderPath, game.GameName);
            var reports = new Dictionary<string, GameReadinessReport> { [game.FolderPath] = report };
            _perfViewModel.SetReadinessReports(reports);
            RefreshPerfUi();
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Hydration failed: {ex.Message}", "Sora Drive",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void UnpinGame_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var pinned = _orchestrator.GamingMode.PinnedGames;
            if (pinned.Count == 0)
            {
                System.Windows.MessageBox.Show("No pinned games to unpin.", "Sora Drive",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var game = pinned[0];
            await _orchestrator.UnpinGameAsync(game.FolderPath);
            RefreshPerfUi();
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Unpin failed: {ex.Message}", "Sora Drive",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void SyncDriveLetterSelection()
    {
        if (DriveLetterCombo is null) return;
        string current = ExplorerIntegrationManager.NormalizeDriveLetter(_orchestrator.CurrentConfig.VirtualDriveLetter) ?? string.Empty;
        foreach (ComboBoxItem item in DriveLetterCombo.Items)
        {
            if (string.Equals(item.Tag?.ToString() ?? string.Empty, current, StringComparison.OrdinalIgnoreCase))
            {
                DriveLetterCombo.SelectedItem = item;
                return;
            }
        }
        DriveLetterCombo.SelectedIndex = 0;
    }

    private async void VaultAction_Click(object sender, RoutedEventArgs e)
    {
        string pass = VaultPassphraseBox.Password;
        if (string.IsNullOrWhiteSpace(pass))
        {
            System.Windows.MessageBox.Show("Please enter a vault passphrase.", "Sora Drive Vault");
            return;
        }

        VaultActionButton.IsEnabled = false;
        object? originalLabel = VaultActionButton.Content;
        bool initializing = !_orchestrator.HasMasterKey;
        VaultActionButton.Content = initializing ? "Creating key..." : "Unlocking...";
        try
        {
            if (initializing)
            {
                string words24 = await Task.Run(() => _orchestrator.InitializeNewVault(pass, rememberWithDpapi: true));
                RecoveryPhraseBox.Text = $"SAVE THESE 24 RECOVERY WORDS:\n{words24}";
                RecoveryPhraseBox.Visibility = Visibility.Visible;
            }
            else
            {
                await Task.Run(() => _orchestrator.UnlockVault(pass));
            }
            VaultPassphraseBox.Clear();
            RefreshUi();
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Vault error: {ex.Message}", "Sora Drive Vault",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            if (VaultActionButton.IsLoaded)
            {
                VaultActionButton.IsEnabled = true;
                VaultActionButton.Content = originalLabel;
                RefreshUi();
            }
        }
    }

    private void ToggleChangePassPanel_Click(object sender, RoutedEventArgs e)
    {
        ChangePassPanel.Visibility = ChangePassPanel.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private async void ChangePassphrase_Click(object sender, RoutedEventArgs e)
    {
        string cur = CurrentPassBox.Password;
        string next = NewPassBox.Password;
        if (string.IsNullOrWhiteSpace(cur) || string.IsNullOrWhiteSpace(next))
        {
            System.Windows.MessageBox.Show("Enter both your current passphrase and new passphrase.", "Sora Drive Vault");
            return;
        }

        var btn = sender as System.Windows.Controls.Button;
        object? orig = btn?.Content;
        if (btn is not null) { btn.IsEnabled = false; btn.Content = "Updating..."; }
        try
        {
            await Task.Run(() => _orchestrator.ChangeVaultPassphrase(cur, next, rememberWithDpapi: true));
            CurrentPassBox.Clear();
            NewPassBox.Clear();
            ChangePassPanel.Visibility = Visibility.Collapsed;
            System.Windows.MessageBox.Show("Vault passphrase updated! All existing encrypted files remain accessible.", "Sora Drive Vault");
            RefreshUi();
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Passphrase change failed: {ex.Message}", "Sora Drive Vault",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            if (btn is not null) { btn.Content = orig; btn.IsEnabled = true; }
        }
    }

    private void ToggleRecoveryPanel_Click(object sender, RoutedEventArgs e)
    {
        RecoveryInputPanel.Visibility = RecoveryInputPanel.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private async void RecoverVault_Click(object sender, RoutedEventArgs e)
    {
        string words = RecoveryWordsInput.Text.Trim();
        string newPass = RecoveryNewPassBox.Password;
        if (string.IsNullOrWhiteSpace(words) || string.IsNullOrWhiteSpace(newPass))
        {
            System.Windows.MessageBox.Show("Enter all 24 recovery words and a new passphrase.", "Sora Drive Vault");
            return;
        }

        var btn = sender as System.Windows.Controls.Button;
        object? orig = btn?.Content;
        if (btn is not null) { btn.IsEnabled = false; btn.Content = "Recovering..."; }
        try
        {
            await Task.Run(() => _orchestrator.RecoverVaultFromBip39(words, newPass, rememberWithDpapi: true));
            RecoveryWordsInput.Clear();
            RecoveryNewPassBox.Clear();
            RecoveryInputPanel.Visibility = Visibility.Collapsed;
            System.Windows.MessageBox.Show("Vault recovered and unlocked!", "Sora Drive Vault");
            RefreshUi();
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Recovery failed: {ex.Message}", "Sora Drive Vault",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            if (btn is not null) { btn.Content = orig; btn.IsEnabled = true; }
        }
    }

    private void BrowseSyncRoot_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new WinForms.FolderBrowserDialog
        {
            Description = "Select folder where Sora Drive virtual disk will be mounted",
            SelectedPath = _orchestrator.CurrentConfig.SyncRootPath
        };
        if (dlg.ShowDialog() == WinForms.DialogResult.OK)
            SyncRootPathBox.Text = dlg.SelectedPath;
    }

    private async void SaveSyncRoot_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string newPath = SyncRootPathBox.Text.Trim();
            await _orchestrator.UpdateSyncRootPathAsync(newPath);
            if (ExplorerIntegrationManager.IsExplorerIntegrated() && Environment.ProcessPath is { } exe)
                ExplorerIntegrationManager.RegisterExplorerIntegration(newPath, exe);

            System.Windows.MessageBox.Show(
                $"Sync Root updated to:\n{newPath}\n\nRestart Sora Drive if you already had accounts mounted at the old path.",
                "Sora Drive");
            RefreshUi();
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Cannot set Sync Root: {ex.Message}", "Sora Drive",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void ApplyDriveLetter_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string? previous = _orchestrator.CurrentConfig.VirtualDriveLetter;
            string? selectedTag = (DriveLetterCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            string? applied = ExplorerIntegrationManager.ApplyVirtualDriveLetter(
                previous,
                selectedTag,
                _orchestrator.CurrentConfig.SyncRootPath);

            await _orchestrator.UpdateVirtualDriveLetterAsync(applied);
            RefreshUi();

            string msg = applied is null
                ? "Virtual drive letter unmounted cleanly."
                : $"Sora Drive is now mounted at {applied}:\\ in This PC (effective immediately for this Windows session).";
            System.Windows.MessageBox.Show(msg, "Sora Drive");
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Virtual drive error: {ex.Message}", "Sora Drive",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ToggleExplorerIntegration_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (ExplorerIntegrationManager.IsExplorerIntegrated())
            {
                ExplorerIntegrationManager.UnregisterExplorerIntegration();
                System.Windows.MessageBox.Show("Removed Sora Drive from Explorer sidebar and right-click menu.", "Sora Drive");
            }
            else if (Environment.ProcessPath is { } exe)
            {
                ExplorerIntegrationManager.RegisterExplorerIntegration(_orchestrator.CurrentConfig.SyncRootPath, exe);
                System.Windows.MessageBox.Show(
                    "Added Sora Drive to File Explorer's left Navigation Pane and right-click menu! (Open a new Explorer window to see it.)",
                    "Sora Drive");
            }
            RefreshShellFlags();
            RefreshUi();
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Explorer integration error: {ex.Message}", "Sora Drive",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void StartOnLogin_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || !IsLoaded || Environment.ProcessPath is not { } exe) return;
        _cachedStartOnLogin = StartOnLoginCheck.IsChecked == true;
        ExplorerIntegrationManager.SetStartOnWindowsLogin(_cachedStartOnLogin, exe);
    }

    private async void AnimatedBackdrop_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || !IsLoaded) return;
        bool enabled = AnimatedBackdropCheck.IsChecked == true;
        await _orchestrator.UpdateVideoBackdropAsync(enabled);

        if (enabled)
        {
            StartBackdropRendererIfReady();
        }
        else
        {
            _backdropRenderer?.SetPaused(true);
            BackdropImage.Visibility = Visibility.Collapsed;
        }
    }

    private async void TogglePauseSync_Click(object sender, RoutedEventArgs e)
    {
        var status = _orchestrator.GetStatus();
        await _orchestrator.SetPausedAsync(!status.IsPaused);
    }

    private async void CheckUpdatesNow_Click(object sender, RoutedEventArgs e)
    {
        await _orchestrator.UpdateManifestUrlAsync(UpdateManifestUrlBox.Text);
        if (string.IsNullOrWhiteSpace(_orchestrator.CurrentConfig.UpdateManifestUrl))
        {
            System.Windows.MessageBox.Show(
                "Enter a GitHub Releases API URL (e.g. https://api.github.com/repos/<owner>/<repo>/releases/latest) or version.json URL to check for updates.",
                "Sora Drive Updates");
            return;
        }

        Version current = typeof(MainWindow).Assembly.GetName().Version ?? new Version(1, 0, 0);
        var info = await Core.Services.UpdateChecker.CheckForUpdateAsync(_orchestrator.CurrentConfig.UpdateManifestUrl, current);
        if (info is null)
        {
            System.Windows.MessageBox.Show("Could not retrieve release information from the configured manifest URL.", "Sora Drive Updates");
            return;
        }

        if (info.IsUpdateAvailable)
        {
            _availableUpdate = info;
            UpdateAvailableBtn.Content = $"Update {info.VersionTag}";
            UpdateAvailableBtn.Visibility = Visibility.Visible;
            await InstallOrOpenUpdateAsync(info);
        }
        else
        {
            System.Windows.MessageBox.Show($"You are running the latest version ({current.ToString(3)}).", "Sora Drive Updates");
        }
    }

    private void ToggleGoogleAdvanced_Click(object sender, RoutedEventArgs e)
    {
        GoogleAdvancedPanel.Visibility = GoogleAdvancedPanel.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void ToggleDropboxAdvanced_Click(object sender, RoutedEventArgs e)
    {
        DropboxAdvancedPanel.Visibility = DropboxAdvancedPanel.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void ToggleOneDriveAdvanced_Click(object sender, RoutedEventArgs e)
    {
        OneDriveAdvancedPanel.Visibility = OneDriveAdvancedPanel.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private async void ConnectGoogleDrive_Click(object sender, RoutedEventArgs e)
    {
        string clientId = ClientIdBox.Text.Trim();
        string displayName = AccountNameBox.Text.Trim();
        string? secret = string.IsNullOrWhiteSpace(ClientSecretBox.Password) ? null : ClientSecretBox.Password.Trim();

        if (string.IsNullOrEmpty(clientId) || string.IsNullOrEmpty(displayName))
        {
            GoogleAdvancedPanel.Visibility = Visibility.Visible;
            ClientIdBox.Focus();
            System.Windows.MessageBox.Show("Enter a Mount Name and your Google Desktop OAuth Client ID (or pre-fill oauth-defaults.json for instant one-click sign-in).", "Sora Drive");
            return;
        }

        await RunConnectAsync(
            sender,
            "Waiting for browser sign-in...",
            () => _orchestrator.AddGoogleDriveAccountAsync(
                displayName,
                clientId,
                secret,
                EncryptUploadsCheck.IsChecked == true,
                GoogleEncryptFoldersCheck.IsChecked == true),
            $"Connected '{displayName}'! Files are now visible in your SoraDrive folder.");
    }

    private async void ConnectDropbox_Click(object sender, RoutedEventArgs e)
    {
        string appKey = DropboxAppKeyBox.Text.Trim();
        string displayName = DropboxNameBox.Text.Trim();
        string? appSecret = string.IsNullOrWhiteSpace(DropboxAppSecretBox.Password) ? null : DropboxAppSecretBox.Password.Trim();

        if (string.IsNullOrEmpty(appKey) || string.IsNullOrEmpty(displayName))
        {
            DropboxAdvancedPanel.Visibility = Visibility.Visible;
            DropboxAppKeyBox.Focus();
            System.Windows.MessageBox.Show("Enter a Mount Name and your Dropbox App Key (or add dropboxAppKey to oauth-defaults.json for one-click sign-in).", "Sora Drive");
            return;
        }

        await RunConnectAsync(
            sender,
            "Waiting for browser sign-in...",
            () => _orchestrator.AddDropboxAccountAsync(
                displayName,
                appKey,
                appSecret,
                DropboxEncryptCheck.IsChecked == true,
                DropboxEncryptFoldersCheck.IsChecked == true),
            $"Connected '{displayName}'! Files are now visible in your SoraDrive folder.");
    }

    private async void ConnectOneDrive_Click(object sender, RoutedEventArgs e)
    {
        string clientId = OneDriveClientIdBox.Text.Trim();
        string displayName = OneDriveNameBox.Text.Trim();
        string? secret = string.IsNullOrWhiteSpace(OneDriveClientSecretBox.Password) ? null : OneDriveClientSecretBox.Password.Trim();

        if (string.IsNullOrEmpty(clientId) || string.IsNullOrEmpty(displayName))
        {
            OneDriveAdvancedPanel.Visibility = Visibility.Visible;
            OneDriveClientIdBox.Focus();
            System.Windows.MessageBox.Show("Enter a Mount Name and your Microsoft Entra Application (Client) ID (or add onedriveClientId to oauth-defaults.json).", "Sora Drive");
            return;
        }

        await RunConnectAsync(
            sender,
            "Waiting for browser sign-in...",
            () => _orchestrator.AddOneDriveAccountAsync(
                displayName,
                clientId,
                secret,
                OneDriveEncryptCheck.IsChecked == true,
                OneDriveEncryptFoldersCheck.IsChecked == true),
            $"Connected '{displayName}'! Files are now visible in your SoraDrive folder.");
    }

    private async void ConnectS3_Click(object sender, RoutedEventArgs e)
    {
        string displayName = S3NameBox.Text.Trim();
        string endpoint = S3EndpointBox.Text.Trim();
        string bucket = S3BucketBox.Text.Trim();
        string region = S3RegionBox.Text.Trim();
        string accessKey = S3AccessKeyBox.Text.Trim();
        string secretKey = S3SecretKeyBox.Password;

        if (string.IsNullOrEmpty(displayName) || string.IsNullOrEmpty(endpoint) || string.IsNullOrEmpty(bucket) ||
            string.IsNullOrEmpty(accessKey) || string.IsNullOrEmpty(secretKey))
        {
            System.Windows.MessageBox.Show("Please fill Mount Name, Endpoint URL, Bucket, Access Key ID, and Secret Access Key.", "Sora Drive");
            return;
        }

        await RunConnectAsync(
            sender,
            "Connecting bucket...",
            async () =>
            {
                await _orchestrator.AddS3AccountAsync(
                    displayName,
                    endpoint,
                    bucket,
                    region,
                    accessKey,
                    secretKey,
                    S3EncryptCheck.IsChecked == true,
                    S3EncryptFoldersCheck.IsChecked == true);
                S3SecretKeyBox.Clear();
            },
            $"Connected S3/R2 bucket '{displayName}'!");
    }

    private void BrowseSftpKey_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select SSH Private Key",
            Filter = "Private Key Files|*.pem;*.key;id_*;*.*|All Files|*.*"
        };
        if (dlg.ShowDialog() == true)
            SftpKeyPathBox.Text = dlg.FileName;
    }

    private async void ConnectSftp_Click(object sender, RoutedEventArgs e)
    {
        string displayName = SftpNameBox.Text.Trim();
        string host = SftpHostBox.Text.Trim();
        string user = SftpUserBox.Text.Trim();
        int port = int.TryParse(SftpPortBox.Text.Trim(), out int p) ? p : 22;
        string pass = SftpPassBox.Password;
        string keyPath = SftpKeyPathBox.Text.Trim();
        string basePath = SftpBasePathBox.Text.Trim();

        if (string.IsNullOrEmpty(displayName) || string.IsNullOrEmpty(host) || string.IsNullOrEmpty(user))
        {
            System.Windows.MessageBox.Show("Please enter Display Name, Host, and Username.", "Sora Drive");
            return;
        }

        await RunConnectAsync(
            sender,
            "Connecting SFTP...",
            async () =>
            {
                await _orchestrator.AddSftpAccountAsync(
                    displayName,
                    host,
                    port,
                    user,
                    string.IsNullOrEmpty(pass) ? null : pass,
                    string.IsNullOrEmpty(keyPath) ? null : keyPath,
                    string.IsNullOrEmpty(basePath) ? "/" : basePath,
                    SftpEncryptCheck.IsChecked == true,
                    SftpEncryptFoldersCheck.IsChecked == true);
                SftpPassBox.Clear();
            },
            $"Connected '{displayName}' via SFTP!");
    }

    private void BrowseGcsKey_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select GCS Service Account JSON Key",
            Filter = "JSON Key Files|*.json|All Files|*.*"
        };
        if (dlg.ShowDialog() == true)
            GcsCredentialsPathBox.Text = dlg.FileName;
    }

    private async void ConnectGcs_Click(object sender, RoutedEventArgs e)
    {
        string displayName = GcsNameBox.Text.Trim();
        string bucket = GcsBucketBox.Text.Trim();
        string? prefix = string.IsNullOrWhiteSpace(GcsPrefixBox.Text) ? null : GcsPrefixBox.Text.Trim();
        string? projectId = string.IsNullOrWhiteSpace(GcsProjectIdBox.Text) ? null : GcsProjectIdBox.Text.Trim();
        string? credentialsPath = string.IsNullOrWhiteSpace(GcsCredentialsPathBox.Text) ? null : GcsCredentialsPathBox.Text.Trim();

        if (string.IsNullOrEmpty(displayName) || string.IsNullOrEmpty(bucket))
        {
            System.Windows.MessageBox.Show("Please enter Mount Name and Bucket Name.", "Sora Drive");
            return;
        }

        await RunConnectAsync(
            sender,
            "Connecting bucket...",
            async () =>
            {
                await _orchestrator.AddGcsAccountAsync(
                    displayName,
                    bucket,
                    prefix,
                    projectId,
                    credentialsPath,
                    GcsEncryptCheck.IsChecked == true,
                    GcsEncryptFoldersCheck.IsChecked == true);
                GcsCredentialsPathBox.Clear();
            },
            $"Connected GCS bucket '{displayName}'! (Leave the key path blank to use OAuth.)");
    }

    private async Task RunConnectAsync(object sender, string busyLabel, Func<Task> connectAction, string successMessage)
    {
        var btn = sender as System.Windows.Controls.Button;
        object? originalContent = btn?.Content;
        if (btn is not null)
        {
            btn.IsEnabled = false;
            btn.Content = busyLabel;
        }

        try
        {
            await connectAction();
            System.Windows.MessageBox.Show(successMessage, "Sora Drive");
            RefreshUi();
        }
        catch (Exception ex)
        {
            try
            {
                string logPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "SoraDrive",
                    "app.log");
                Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
                File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] Connect error: {ex}{Environment.NewLine}");
            }
            catch { }

            System.Windows.MessageBox.Show($"Connection failed: {ex.Message}", "Sora Drive",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            if (btn is not null)
            {
                btn.Content = originalContent;
                btn.IsEnabled = true;
            }
        }
    }

    private async void ReauthenticateAccount_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button btn || btn.Tag is not string accountId)
            return;

        object? orig = btn.Content;
        btn.IsEnabled = false;
        btn.Content = "Signing in...";
        try
        {
            await _orchestrator.ReauthenticateAccountAsync(accountId);
            RefreshUi();
            System.Windows.MessageBox.Show("Account re-authenticated and synced!", "Sora Drive");
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Re-authentication failed: {ex.Message}", "Sora Drive",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            if (btn.IsLoaded)
            {
                btn.Content = orig;
                btn.IsEnabled = true;
            }
        }
    }

    private async void RefreshAccount_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string accountId)
        {
            await _orchestrator.RefreshAccountAsync(accountId);
        }
    }

    private async void RemoveAccount_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string accountId)
        {
            await _orchestrator.RemoveAccountAsync(accountId);
        }
    }

    private async void CacheCapCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents || !IsLoaded) return;
        if (CacheCapCombo.SelectedItem is ComboBoxItem item && long.TryParse(item.Tag?.ToString(), out long bytes))
        {
            await _orchestrator.UpdateMaxCacheBytesAsync(bytes);
        }
    }

    private async void ClearCache_Click(object sender, RoutedEventArgs e)
    {
        await _orchestrator.ClearCacheAsync();
    }

    private void UploadTaskAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button btn || btn.Tag is not string taskId) return;
        if (string.Equals(btn.Content?.ToString(), "Retry", StringComparison.OrdinalIgnoreCase))
            _orchestrator.RetryUpload(taskId);
        else
            _orchestrator.CancelUpload(taskId);
    }

    private void ClearFinishedUploads_Click(object sender, RoutedEventArgs e)
        => _orchestrator.ClearFinishedUploads();

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        string root = _orchestrator.CurrentConfig.SyncRootPath;
        Directory.CreateDirectory(root);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{root}\"") { UseShellExecute = true });
    }

    private void OpenPalette_Click(object sender, RoutedEventArgs e)
    {
        _paletteWindow ??= new PaletteWindow(_orchestrator, () => OpenFolder_Click(sender, e), Show);
        _paletteWindow.RefreshView();
        _paletteWindow.Show();
        _paletteWindow.Activate();
    }

    private void UploadZone_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop)
            ? System.Windows.DragDropEffects.Copy
            : System.Windows.DragDropEffects.None;
        e.Handled = true;
    }

    private async void UploadZone_Drop(object sender, System.Windows.DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop)) return;
        var files = (string[])e.Data.GetData(System.Windows.DataFormats.FileDrop);
        await QueueLocalPathsForUploadAsync(files);
    }

    private async void BrowseUploadFiles_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select files to upload to Sora Drive",
            Multiselect = true
        };
        if (dlg.ShowDialog() == true)
            await QueueLocalPathsForUploadAsync(dlg.FileNames);
    }

    private async Task QueueLocalPathsForUploadAsync(IEnumerable<string> paths)
    {
        string? selectedAccountId = TargetAccountCombo.SelectedValue as string;
        var account = _orchestrator.CurrentConfig.Accounts.FirstOrDefault(a => a.AccountId == selectedAccountId)
                      ?? _orchestrator.CurrentConfig.Accounts.FirstOrDefault();

        if (account is null)
        {
            System.Windows.MessageBox.Show("Connect a cloud storage account first before uploading files.", "Sora Drive");
            return;
        }

        try
        {
            bool moveSource = FreeSourceAfterUploadCheck.IsChecked == true;
            UploadStatusText.Text = $"Scanning items for upload to {account.DisplayName}...";
            var (files, folders) = await _orchestrator.EnqueuePathsAsync(
                paths,
                account.AccountId,
                deleteSourceOnSuccess: moveSource);
            if (files > 0 || folders > 0)
            {
                string modeLabel = moveSource ? "moving" : "copying";
                UploadStatusText.Text = folders > 0
                    ? $"Queued {files} file(s) across {folders} folder(s) ({modeLabel} to {account.DisplayName})"
                    : $"Queued {files} file(s) ({modeLabel} to {account.DisplayName})";
            }
            else
            {
                UploadStatusText.Text = "No files found to upload.";
            }
        }
        catch (Exception ex)
        {
            UploadStatusText.Text = $"Upload queue error: {ex.Message}";
        }
    }

    private void Window_Closing(object sender, CancelEventArgs e)
    {
        e.Cancel = true;
        Hide();
    }

    internal static string FormatProviderBadge(string providerId) => providerId switch
    {
        "google-drive" => "GDRIVE",
        "dropbox" => "DROPBOX",
        "onedrive" => "ONEDRIVE",
        "s3" => "S3 / R2",
        "sftp" => "SFTP",
        _ => providerId.ToUpperInvariant()
    };

    private static string FormatProviderTint(string providerId) => providerId switch
    {
        "google-drive" => "#2B4285F4",
        "dropbox" => "#2B0061FF",
        "onedrive" => "#2B0078D4",
        "s3" => "#2BF59E0B",
        "sftp" => "#2B10B981",
        _ => "#1AFFFFFF"
    };

    private static readonly System.Windows.Media.Brush StorageNormalBrush = CreateFrozenBrush(0xFF, 0xE5, 0xE7, 0xEB);
    private static readonly System.Windows.Media.Brush StorageWarningBrush = CreateFrozenBrush(0xFF, 0xF5, 0x9E, 0x0B);
    private static readonly System.Windows.Media.Brush StorageCriticalBrush = CreateFrozenBrush(0xFF, 0xFB, 0x71, 0x85);
    private static readonly System.Windows.Media.Brush StorageEstimateBrush = CreateFrozenBrush(0x99, 0x94, 0xA3, 0xB8);

    private static System.Windows.Media.SolidColorBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private void UpdateMountsStorageSummary(
        int accountCount,
        long totalQuotaUsed,
        long totalQuotaCapacity,
        long totalAllUsed,
        int cappedCount)
    {
        if (accountCount == 0)
        {
            MountsStorageSummaryCard.Visibility = Visibility.Collapsed;
            OverviewStorageSummaryCard.Visibility = Visibility.Collapsed;
            return;
        }

        MountsStorageSummaryCard.Visibility = Visibility.Visible;
        OverviewStorageSummaryCard.Visibility = Visibility.Visible;

        double pct;
        System.Windows.Media.Brush brush;
        string rightText;
        string detailText;

        if (totalQuotaCapacity > 0)
        {
            var summary = FormatStorageSummary(new Core.Models.CloudStorageQuota(totalQuotaUsed, totalQuotaCapacity));
            pct = summary.Percent;
            brush = summary.BarBrush;
            rightText = summary.RightText;
            int uncapped = accountCount - cappedCount;
            detailText = uncapped > 0
                ? $"{summary.LeftText} across {cappedCount} quota drive(s) · +{uncapped} uncapped"
                : $"{summary.LeftText} across {cappedCount} mounted drive(s)";
        }
        else
        {
            var summary = FormatStorageSummary(new Core.Models.CloudStorageQuota(totalAllUsed, null, IsEstimate: true));
            pct = summary.Percent;
            brush = summary.BarBrush;
            rightText = $"{accountCount} drive(s)";
            detailText = $"{FormatBytes(totalAllUsed)} tracked across mounted drives";
        }

        ApplyStorageBar(TotalStorageProgress, TotalStorageRightText, TotalStorageDetailText, pct, brush, rightText, detailText);
        ApplyStorageBar(OverviewStorageProgress, OverviewStorageRightText, OverviewStorageDetailText, pct, brush, rightText, detailText);
    }

    private static void ApplyStorageBar(
        System.Windows.Controls.ProgressBar bar,
        TextBlock rightLabel,
        TextBlock detailLabel,
        double percent,
        System.Windows.Media.Brush brush,
        string rightText,
        string detailText)
    {
        bar.Value = percent;
        bar.Foreground = brush;
        rightLabel.Text = rightText;
        detailLabel.Text = detailText;
    }

    internal static (double Percent, string LeftText, string RightText, System.Windows.Media.Brush BarBrush) FormatStorageSummary(
        Core.Models.CloudStorageQuota quota)
    {
        if (quota.TotalBytes is > 0)
        {
            double pct = Math.Clamp(quota.UsedBytes * 100.0 / quota.TotalBytes.Value, 0, 100);
            long freeBytes = Math.Max(0, quota.TotalBytes.Value - quota.UsedBytes);
            var brush = pct >= 90
                ? StorageCriticalBrush
                : pct >= 75
                    ? StorageWarningBrush
                    : StorageNormalBrush;

            return (
                pct,
                $"{FormatBytes(quota.UsedBytes)} / {FormatBytes(quota.TotalBytes.Value)} used",
                $"{pct:0.#}% · {FormatBytes(freeBytes)} free",
                brush);
        }

        double estPct = quota.UsedBytes > 0 ? 15 : 0;
        return (
            estPct,
            quota.IsEstimate ? $"{FormatBytes(quota.UsedBytes)} indexed" : $"{FormatBytes(quota.UsedBytes)} used",
            quota.IsEstimate ? "Indexed usage" : "Unlimited capacity",
            StorageEstimateBrush);
    }

    internal static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double val = bytes;
        int idx = 0;
        while (val >= 1024 && idx < units.Length - 1)
        {
            val /= 1024;
            idx++;
        }
        return $"{val:0.#} {units[idx]}";
    }
}
