using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using SoraDrive.SyncEngine;

namespace SoraDrive.UI;

public sealed record PaletteResultItem(
    string FilePath,
    string FileName,
    string DirectoryPath,
    string MetaBadge,
    string ProviderBadge)
{
    public Visibility MetaVisibility => string.IsNullOrEmpty(MetaBadge) ? Visibility.Collapsed : Visibility.Visible;
    public Visibility ProviderVisibility => string.IsNullOrEmpty(ProviderBadge) ? Visibility.Collapsed : Visibility.Visible;
}

public partial class PaletteWindow : Window
{
    private readonly SoraSyncOrchestrator _orchestrator;
    private readonly Action _openFolder;
    private readonly Action _openSettings;
    private List<string> _indexedFiles = [];

    public PaletteWindow(SoraSyncOrchestrator orchestrator, Action openFolder, Action openSettings)
    {
        _orchestrator = orchestrator;
        _openFolder = openFolder;
        _openSettings = openSettings;
        InitializeComponent();
    }

    public void RefreshView()
    {
        var status = _orchestrator.GetStatus();
        PaletteSpaceText.Text = MainWindow.FormatBytes(status.SpaceSavedBytes);
        PaletteFilesText.Text = status.TotalFiles.ToString("N0");
        PaletteCacheText.Text = MainWindow.FormatBytes(status.CacheUsedBytes);
        PaletteStatusText.Text = status.IsPaused ? "paused" : (status.IsConnected ? "synced" : "ready");

        string root = _orchestrator.CurrentConfig.SyncRootPath;
        _indexedFiles = SafeEnumeratePopulatedFiles(root, maxFiles: 1000);

        UpdateResults(SearchBox.Text);
        SearchBox.Focus();
    }

    private static List<string> SafeEnumeratePopulatedFiles(string rootPath, int maxFiles)
    {
        var files = new List<string>();
        if (!Directory.Exists(rootPath)) return files;

        string normRoot = Path.GetFullPath(rootPath).TrimEnd('\\');
        var stack = new Stack<string>();
        stack.Push(normRoot);

        while (stack.Count > 0 && files.Count < maxFiles)
        {
            string current = stack.Pop();
            try
            {
                foreach (string f in Directory.EnumerateFiles(current))
                {
                    files.Add(f);
                    if (files.Count >= maxFiles) break;
                }

                if (files.Count >= maxFiles) break;

                bool isSyncRootParent = string.Equals(current.TrimEnd('\\'), normRoot, StringComparison.OrdinalIgnoreCase);
                foreach (string sub in Directory.EnumerateDirectories(current))
                {
                    var attrs = File.GetAttributes(sub);
                    if (isSyncRootParent || (attrs & FileAttributes.Offline) == 0)
                        stack.Push(sub);
                }
            }
            catch
            {
                // Skip unpopulated or locked subdirectories without triggering Cloud Filter network loads
            }
        }

        return files;
    }

    private void UpdateResults(string query)
    {
        ResultsList.Items.Clear();

        var remoteEntries = _orchestrator.SearchRemoteIndex(query, 30);
        var entryByPath = new Dictionary<string, IndexedCloudEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in remoteEntries)
            entryByPath[entry.LocalPath] = entry;

        var accountBadges = _orchestrator.CurrentConfig.Accounts.ToDictionary(
            a => a.AccountId,
            a => MainWindow.FormatProviderBadge(a.ProviderId),
            StringComparer.OrdinalIgnoreCase);

        var accountFolders = _orchestrator.CurrentConfig.Accounts
            .Select(a => (
                FolderPrefix: Path.Combine(
                    _orchestrator.CurrentConfig.SyncRootPath,
                    string.IsNullOrWhiteSpace(a.SyncRootSubfolder) ? a.DisplayName : a.SyncRootSubfolder)
                    .TrimEnd('\\') + "\\",
                Badge: MainWindow.FormatProviderBadge(a.ProviderId)))
            .ToList();

        IEnumerable<string> remoteHits = remoteEntries.Select(e => e.LocalPath);
        IEnumerable<string> matches = string.IsNullOrWhiteSpace(query)
            ? _orchestrator.GetStatus().RecentFiles.Concat(_indexedFiles).Concat(remoteHits).Distinct(StringComparer.OrdinalIgnoreCase).Take(20)
            : remoteHits.Concat(_indexedFiles.Where(f => Path.GetFileName(f).Contains(query, StringComparison.OrdinalIgnoreCase)))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Take(30);

        foreach (string path in matches)
        {
            entryByPath.TryGetValue(path, out var meta);
            long size = meta?.Size ?? TryGetFileSize(path);
            bool isEnc = meta?.IsEncrypted ?? false;
            string metaBadge = size > 0
                ? (isEnc ? $"{MainWindow.FormatBytes(size)} · Encrypted" : MainWindow.FormatBytes(size))
                : (isEnc ? "Encrypted" : string.Empty);

            string providerBadge = meta is not null && accountBadges.TryGetValue(meta.AccountId, out var accBadge)
                ? accBadge
                : accountFolders.FirstOrDefault(af => path.StartsWith(af.FolderPrefix, StringComparison.OrdinalIgnoreCase)).Badge ?? string.Empty;

            ResultsList.Items.Add(new PaletteResultItem(
                FilePath: path,
                FileName: Path.GetFileName(path),
                DirectoryPath: Path.GetDirectoryName(path) ?? string.Empty,
                MetaBadge: metaBadge,
                ProviderBadge: providerBadge));
        }

        if (ResultsList.Items.Count > 0 && ResultsList.SelectedIndex < 0)
            ResultsList.SelectedIndex = 0;
    }

    private static long TryGetFileSize(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists ? fi.Length : 0;
        }
        catch
        {
            return 0;
        }
    }

    private string? GetSelectedFilePath()
    {
        string? candidate = (ResultsList.SelectedItem as PaletteResultItem)?.FilePath
                            ?? (ResultsList.Items.Count > 0 ? (ResultsList.Items[0] as PaletteResultItem)?.FilePath : null);
        if (string.IsNullOrEmpty(candidate)) return null;

        // Touch ancestor directories top-down so Cloud Filter materializes deep indexed placeholders on demand
        EnsureAncestorPlaceholdersPopulated(candidate);

        return File.Exists(candidate) ? candidate : null;
    }

    private void EnsureAncestorPlaceholdersPopulated(string targetFilePath)
    {
        try
        {
            string? targetDir = Path.GetDirectoryName(targetFilePath);
            if (string.IsNullOrEmpty(targetDir)) return;

            string syncRoot = Path.GetFullPath(_orchestrator.CurrentConfig.SyncRootPath).TrimEnd('\\');
            string fullDir = Path.GetFullPath(targetDir).TrimEnd('\\');
            if (!fullDir.StartsWith(syncRoot, StringComparison.OrdinalIgnoreCase))
            {
                if (Directory.Exists(fullDir))
                    _ = Directory.EnumerateFiles(fullDir).FirstOrDefault();
                return;
            }

            string rel = Path.GetRelativePath(syncRoot, fullDir);
            string cursor = syncRoot;
            if (rel != "." && !string.IsNullOrEmpty(rel))
            {
                foreach (string segment in rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
                {
                    cursor = Path.Combine(cursor, segment);
                    if (Directory.Exists(cursor))
                        _ = Directory.EnumerateFileSystemEntries(cursor).FirstOrDefault();
                }
            }
        }
        catch
        {
            // Best-effort placeholder materialization
        }
    }

    private void OpenSelectedFile()
    {
        string? path = GetSelectedFilePath();
        if (path is null) return;
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        Hide();
    }

    private void SearchBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        => UpdateResults(SearchBox.Text);

    private void ResultsList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        => OpenSelectedFile();

    private void OpenSelected_Click(object sender, RoutedEventArgs e)
        => OpenSelectedFile();

    private async void PinSelected_Click(object sender, RoutedEventArgs e)
    {
        string? path = GetSelectedFilePath();
        if (path is null) return;

        try
        {
            PaletteStatusText.Text = "pinning offline...";
            await _orchestrator.PinFileOfflineAsync(path);
            PaletteStatusText.Text = "pinned offline";
        }
        catch (Exception ex)
        {
            PaletteStatusText.Text = $"pin failed: {ex.Message}";
        }
    }

    private async void DehydrateSelected_Click(object sender, RoutedEventArgs e)
    {
        string? path = GetSelectedFilePath();
        if (path is null) return;

        try
        {
            await _orchestrator.FreeUpSpaceAsync(path);
            PaletteStatusText.Text = "space freed (0-byte placeholder)";
        }
        catch (Exception ex)
        {
            PaletteStatusText.Text = $"dehydrate failed: {ex.Message}";
        }
    }

    private async void CopyShareLink_Click(object sender, RoutedEventArgs e)
    {
        string? path = GetSelectedFilePath();
        if (path is null) return;

        try
        {
            PaletteStatusText.Text = "creating share link...";
            string? url = await _orchestrator.CreateShareLinkForPathAsync(path);
            if (!string.IsNullOrEmpty(url))
            {
                System.Windows.Clipboard.SetText(url);
                PaletteStatusText.Text = "share link copied!";
            }
            else
            {
                PaletteStatusText.Text = "share link unavailable";
            }
        }
        catch (Exception ex)
        {
            PaletteStatusText.Text = $"share failed: {ex.Message}";
        }
    }

    private async void OpenInBrowser_Click(object sender, RoutedEventArgs e)
    {
        string? path = GetSelectedFilePath();
        if (path is null) return;

        try
        {
            string? url = await _orchestrator.GetWebViewLinkForPathAsync(path);
            if (!string.IsNullOrEmpty(url) && (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)))
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                Hide();
            }
            else
            {
                PaletteStatusText.Text = url ?? "web link unavailable";
            }
        }
        catch (Exception ex)
        {
            PaletteStatusText.Text = $"open failed: {ex.Message}";
        }
    }

    private void SearchBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (ResultsList.Items.Count == 0) return;

        if (e.Key == Key.Down)
        {
            int next = ResultsList.SelectedIndex < 0
                ? 0
                : Math.Min(ResultsList.Items.Count - 1, ResultsList.SelectedIndex + 1);
            ResultsList.SelectedIndex = next;
            ResultsList.ScrollIntoView(ResultsList.SelectedItem);
            e.Handled = true;
        }
        else if (e.Key == Key.Up)
        {
            int prev = ResultsList.SelectedIndex <= 0
                ? 0
                : ResultsList.SelectedIndex - 1;
            ResultsList.SelectedIndex = prev;
            ResultsList.ScrollIntoView(ResultsList.SelectedItem);
            e.Handled = true;
        }
    }

    private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
            Hide();
        else if (e.Key == Key.Enter)
            OpenSelectedFile();
    }

    private void OpenFolderBtn_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        _openFolder();
    }

    private void SettingsBtn_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        _openSettings();
    }

    private void CloseBtn_Click(object sender, RoutedEventArgs e)
        => Hide();

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }
}
