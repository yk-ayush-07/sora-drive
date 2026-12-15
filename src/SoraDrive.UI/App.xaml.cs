using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using SoraDrive.SyncEngine;
using WinForms = System.Windows.Forms;

namespace SoraDrive.UI;

public partial class App : System.Windows.Application
{
    private const int HotkeyId = 0x5344; // "SD"
    private const uint ModControl = 0x0002;
    private const uint ModAlt = 0x0001;
    private const uint VkF = 0x46;
    private const int WmHotkey = 0x0312;
    private const string SingleInstanceMutexName = @"Local\SoraDrive_UnifiedTrayApp_Mutex";

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private Mutex? _instanceMutex;
    private CancellationTokenSource? _pipeCts;
    private SoraSyncOrchestrator? _orchestrator;
    private WinForms.NotifyIcon? _trayIcon;
    private WinForms.ToolStripMenuItem? _pauseMenuItem;
    private MainWindow? _mainWindow;
    private PaletteWindow? _paletteWindow;
    private TrayDropWindow? _trayDropWindow;
    private HwndSource? _hotkeySource;
    private DateTime _lastToastUtc = DateTime.MinValue;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, exArgs) =>
        {
            LogApp($"DispatcherUnhandledException: {exArgs.Exception}");
            System.Windows.MessageBox.Show(
                $"Unexpected UI error: {exArgs.Exception.Message}",
                "Sora Drive",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            exArgs.Handled = true;
        };

        try
        {
            if (e.Args.Any(a => string.Equals(a, "--register-explorer", StringComparison.OrdinalIgnoreCase)))
            {
                var cfg = new SoraDrive.Core.Configuration.ConfigStore().Load();
                if (Environment.ProcessPath is { } exe)
                    ExplorerIntegrationManager.RegisterExplorerIntegration(cfg.SyncRootPath, exe);
                Shutdown(0);
                return;
            }
            if (e.Args.Any(a => string.Equals(a, "--unregister-explorer", StringComparison.OrdinalIgnoreCase)))
            {
                ExplorerIntegrationManager.UnregisterExplorerIntegration();
                Shutdown(0);
                return;
            }

            string? cliAction = ParseActionCommand(e.Args);
            bool startMinimized = e.Args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));

            _instanceMutex = new Mutex(true, SingleInstanceMutexName, out bool isFirstInstance);
            if (!isFirstInstance)
            {
                await SingleInstancePipe.TrySendCommandAsync(cliAction ?? "ACTIVATE");
                Shutdown();
                return;
            }

            var startupSw = Stopwatch.StartNew();
            LogApp("Initializing orchestrator...");
            _orchestrator = new SoraSyncOrchestrator();
            _orchestrator.PreloadConfigSnapshot();

            _mainWindow = new MainWindow(_orchestrator);
            SetupTrayIcon();
            _orchestrator.StatusChanged += () => Dispatcher.BeginInvoke(() =>
            {
                UpdateTrayStatus();
                _trayDropWindow?.RefreshAccounts();
            });
            _orchestrator.ActivityLogged += msg => Dispatcher.BeginInvoke(() => MaybeShowActivityToast(msg));
            UpdateTrayStatus();

            RegisterGlobalHotkey();
            StartPipeServer();

            if (!startMinimized)
            {
                _mainWindow.Show();
                _mainWindow.Activate();
                LogApp($"MainWindow shown in {startupSw.ElapsedMilliseconds} ms (HWND=0x{new WindowInteropHelper(_mainWindow).Handle:X})");
            }

            await Task.Run(() => _orchestrator.InitializeAsync());

            if (!string.IsNullOrWhiteSpace(_orchestrator.CurrentConfig.VirtualDriveLetter))
            {
                try
                {
                    ExplorerIntegrationManager.ApplyVirtualDriveLetter(
                        null,
                        _orchestrator.CurrentConfig.VirtualDriveLetter,
                        _orchestrator.CurrentConfig.SyncRootPath);
                }
                catch (Exception ex)
                {
                    LogApp($"Virtual drive mount warning: {ex.Message}");
                }
            }

            if (ExplorerIntegrationManager.IsExplorerIntegrated() &&
                !ExplorerIntegrationManager.IsThisPcIntegrated() &&
                Environment.ProcessPath is { } exePath)
            {
                try
                {
                    ExplorerIntegrationManager.RegisterExplorerIntegration(_orchestrator.CurrentConfig.SyncRootPath, exePath);
                }
                catch (Exception ex)
                {
                    LogApp($"This PC integration refresh warning: {ex.Message}");
                }
            }

            try
            {
                await Task.Run(() => _orchestrator.StartAllMountsAsync());
            }
            catch (Exception ex)
            {
                LogApp($"Mount init warning: {ex}");
                System.Windows.MessageBox.Show(
                    $"Failed to initialize mounts: {ex.Message}",
                    "Sora Drive",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }

            if (cliAction is not null)
                await HandlePipeCommandAsync(cliAction);
        }
        catch (Exception ex)
        {
            LogApp($"Fatal OnStartup error: {ex}");
            System.Windows.MessageBox.Show($"Startup failed: {ex.Message}", "Sora Drive", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown();
        }
    }

    private static readonly object s_logLock = new();

    private static void LogApp(string message)
    {
        try
        {
            lock (s_logLock)
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SoraDrive");
                Directory.CreateDirectory(dir);
                // Size-capped (5 MiB, rotates to app.log.1) and credential-redacted logging.
                LogRedaction.AppendRedactedLine(Path.Combine(dir, "app.log"), message);
            }
        }
        catch
        {
            // Ignore logging failures
        }
    }

    private static string? ParseActionCommand(string[] args)
    {
        for (int i = 0; i < args.Length - 2; i++)
        {
            if (string.Equals(args[i], "--action", StringComparison.OrdinalIgnoreCase))
                return $"{args[i + 1]}|{args[i + 2]}";
        }
        return null;
    }

    private void StartPipeServer()
    {
        _pipeCts = new CancellationTokenSource();
        _ = Task.Run(() => SingleInstancePipe.ListenLoopAsync(
            cmd => Dispatcher.InvokeAsync(() => HandlePipeCommandAsync(cmd)).Task.Unwrap(),
            _pipeCts.Token));
    }

    private async Task HandlePipeCommandAsync(string command)
    {
        if (string.Equals(command, "ACTIVATE", StringComparison.OrdinalIgnoreCase))
        {
            ShowMainWindow();
            return;
        }

        int sep = command.IndexOf('|');
        if (sep <= 0 || _orchestrator is null) return;

        string action = command[..sep].ToLowerInvariant();
        if (action == "dashboard")
        {
            ShowMainWindow();
            return;
        }
        if (action == "search")
        {
            TogglePalette();
            return;
        }

        string filePath = command[(sep + 1)..].Trim('"');
        bool isDir = Directory.Exists(filePath);
        if (!File.Exists(filePath) && !isDir) return;

        try
        {
            switch (action)
            {
                case "pin":
                    await _orchestrator.PinFileOfflineAsync(filePath);
                    ShowBalloon(isDir ? "Pinned Folder Offline" : "Pinned Offline", $"{Path.GetFileName(filePath)} is now kept on this device.");
                    break;
                case "dehydrate":
                    await _orchestrator.FreeUpSpaceAsync(filePath);
                    ShowBalloon(isDir ? "Folder Space Freed" : "Space Freed", $"{Path.GetFileName(filePath)} reverted to 0-byte placeholder.");
                    break;
                case "share":
                    string? shareUrl = await _orchestrator.CreateShareLinkForPathAsync(filePath);
                    if (!string.IsNullOrEmpty(shareUrl))
                    {
                        System.Windows.Clipboard.SetText(shareUrl);
                        ShowBalloon("Share Link Copied", shareUrl);
                    }
                    else
                    {
                        ShowBalloon("Share Unavailable", "Could not generate share link for this file.");
                    }
                    break;
                case "browser":
                    string? webUrl = await _orchestrator.GetWebViewLinkForPathAsync(filePath);
                    if (!string.IsNullOrEmpty(webUrl) &&
                        webUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    {
                        Process.Start(new ProcessStartInfo(webUrl) { UseShellExecute = true });
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            ShowBalloon("Sora Drive Action Failed", ex.Message);
        }
    }

    private void ShowBalloon(string title, string message, WinForms.ToolTipIcon icon = WinForms.ToolTipIcon.Info)
    {
        _trayIcon?.ShowBalloonTip(2500, title, message, icon);
    }

    private void MaybeShowActivityToast(string message)
    {
        if (_trayIcon is null || string.IsNullOrWhiteSpace(message)) return;
        if (DateTime.UtcNow - _lastToastUtc < TimeSpan.FromSeconds(8)) return;

        if (message.StartsWith("Error:", StringComparison.OrdinalIgnoreCase) ||
            message.StartsWith("Saved conflict copy:", StringComparison.OrdinalIgnoreCase))
        {
            _lastToastUtc = DateTime.UtcNow;
            ShowBalloon("Sora Drive Notice", message, WinForms.ToolTipIcon.Warning);
        }
        else if (message.StartsWith("Uploaded ", StringComparison.OrdinalIgnoreCase))
        {
            _lastToastUtc = DateTime.UtcNow;
            ShowBalloon("Sora Drive Sync", message, WinForms.ToolTipIcon.Info);
        }
    }

    private void SetupTrayIcon()
    {
        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("Open Sora Drive Folder", null, (_, _) => OpenSyncRootInExplorer());
        menu.Items.Add("Quick Search (Ctrl+Alt+F)", null, (_, _) => TogglePalette());
        menu.Items.Add("Quick Upload Drop Box...", null, (_, _) => ShowTrayDropWindow());
        menu.Items.Add("Dashboard & Settings...", null, (_, _) => ShowMainWindow());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Refresh Cloud Drives & Quotas", null, async (_, _) => await RefreshAllAccountsFromTrayAsync());

        _pauseMenuItem = new WinForms.ToolStripMenuItem("Pause Syncing");
        _pauseMenuItem.Click += async (_, _) =>
        {
            if (_orchestrator is null) return;
            var status = _orchestrator.GetStatus();
            await _orchestrator.SetPausedAsync(!status.IsPaused);
        };
        menu.Items.Add(_pauseMenuItem);
        menu.Items.Add("Quit Sora Drive", null, (_, _) => ShutdownApp());

        _trayIcon = new WinForms.NotifyIcon
        {
            Icon = LoadAppIcon(),
            Text = "Sora Drive — Infinite Cloud Disk",
            Visible = true,
            ContextMenuStrip = menu
        };
        _trayIcon.DoubleClick += (_, _) => ShowMainWindow();
    }

    private static Icon LoadAppIcon()
    {
        try
        {
            if (!string.IsNullOrEmpty(Environment.ProcessPath) && File.Exists(Environment.ProcessPath))
                return Icon.ExtractAssociatedIcon(Environment.ProcessPath) ?? SystemIcons.Application;
        }
        catch
        {
            // Fallback below
        }
        return SystemIcons.Application;
    }

    private async Task RefreshAllAccountsFromTrayAsync()
    {
        if (_orchestrator is null) return;
        try
        {
            var accounts = _orchestrator.CurrentConfig.Accounts.ToList();
            if (accounts.Count == 0)
            {
                ShowBalloon("Sora Drive", "No cloud accounts mounted yet.");
                return;
            }

            await Task.WhenAll(accounts.Select(a => _orchestrator.RefreshAccountAsync(a.AccountId)));
            ShowBalloon("Sora Drive Synced", $"Refreshed {accounts.Count} mounted drive(s) and storage quotas.");
        }
        catch (Exception ex)
        {
            ShowBalloon("Sora Drive Refresh Failed", ex.Message, WinForms.ToolTipIcon.Warning);
        }
    }

    private TrayDropWindow EnsureTrayDropWindow()
        => _trayDropWindow ??= new TrayDropWindow(_orchestrator!);

    private PaletteWindow EnsurePaletteWindow()
        => _paletteWindow ??= new PaletteWindow(_orchestrator!, OpenSyncRootInExplorer, ShowMainWindow);

    private void ShowTrayDropWindow()
    {
        if (_orchestrator is null) return;
        var drop = EnsureTrayDropWindow();
        drop.RefreshAccounts();
        drop.Show();
        drop.Activate();
    }

    private void UpdateTrayStatus()
    {
        if (_orchestrator is null || _trayIcon is null) return;
        var status = _orchestrator.GetStatus();

        if (_pauseMenuItem is not null)
        {
            _pauseMenuItem.Checked = status.IsPaused;
            _pauseMenuItem.Text = status.IsPaused ? "Resume Syncing" : "Pause Syncing";
        }

        string text = status.IsPaused
            ? "Sora Drive — Syncing Paused"
            : status.ActiveUploads > 0
                ? $"Sora Drive — Uploading {status.ActiveUploads} file(s)"
                : status.IsConnected
                    ? $"Sora Drive — {status.TotalFiles} files ({SoraDrive.UI.MainWindow.FormatBytes(status.SpaceSavedBytes)} saved)"
                    : "Sora Drive — Ready";

        _trayIcon.Text = text.Length > 63 ? text[..63] : text;
    }

    private void RegisterGlobalHotkey()
    {
        if (_mainWindow is null) return;
        var helper = new WindowInteropHelper(_mainWindow);
        IntPtr hwnd = helper.EnsureHandle();
        _hotkeySource = HwndSource.FromHwnd(hwnd);
        _hotkeySource?.AddHook(WndProc);
        RegisterHotKey(hwnd, HotkeyId, ModControl | ModAlt, VkF);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && wParam.ToInt32() == HotkeyId)
        {
            TogglePalette();
            handled = true;
        }
        return IntPtr.Zero;
    }

    private void ShowMainWindow()
    {
        if (_mainWindow is null) return;
        _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized)
            _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();
    }

    private void TogglePalette()
    {
        if (_orchestrator is null) return;
        var palette = EnsurePaletteWindow();
        if (palette.IsVisible)
        {
            palette.Hide();
        }
        else
        {
            palette.RefreshView();
            palette.Show();
            palette.Activate();
        }
    }

    private void OpenSyncRootInExplorer()
    {
        if (_orchestrator is null) return;
        string root = _orchestrator.CurrentConfig.SyncRootPath;
        Directory.CreateDirectory(root);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{root}\"") { UseShellExecute = true });
    }

    private void ShutdownApp()
    {
        _pipeCts?.Cancel();
        if (_mainWindow is not null)
        {
            var hwnd = new WindowInteropHelper(_mainWindow).Handle;
            if (hwnd != IntPtr.Zero) UnregisterHotKey(hwnd, HotkeyId);
        }

        _hotkeySource?.RemoveHook(WndProc);
        if (_orchestrator is not null && !string.IsNullOrWhiteSpace(_orchestrator.CurrentConfig.VirtualDriveLetter))
        {
            try
            {
                ExplorerIntegrationManager.RemoveVirtualDriveLetter(
                    _orchestrator.CurrentConfig.VirtualDriveLetter,
                    _orchestrator.CurrentConfig.SyncRootPath);
            }
            catch { }
        }
        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }
        _orchestrator?.Dispose();
        _instanceMutex?.ReleaseMutex();
        _instanceMutex?.Dispose();
        Shutdown();
    }
}
