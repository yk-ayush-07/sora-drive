using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace SoraDrive.UI;

/// <summary>
/// Registers Sora Drive in Windows File Explorer using standard per-user (HKCU) Registry entries
/// — requiring zero Developer Mode, zero certificates, and zero admin privileges:
/// 1. Left Navigation Pane shortcut (CLSID Namespace folder pointing to SyncRootPath)
/// 2. Right-click "Sora Drive" cascading context menu on files inside SyncRootPath
/// 3. Optional Start-with-Windows login entry
/// </summary>
public static class ExplorerIntegrationManager
{
    public const string SidebarClsid = "{B7A4D810-4D3C-4B8F-9A12-5E2C8A7F1001}";
    private const string ShellMenuSubKey = @"Software\Classes\*\shell\SoraDrive";
    private const string DirectoryShellMenuSubKey = @"Software\Classes\Directory\shell\SoraDrive";
    private const string DirectoryBackgroundShellMenuSubKey = @"Software\Classes\Directory\Background\shell\SoraDrive";
    private const string ClsidSubKey = $@"Software\Classes\CLSID\{SidebarClsid}";
    private const string NameSpaceSubKey = $@"Software\Microsoft\Windows\CurrentVersion\Explorer\Desktop\NameSpace\{SidebarClsid}";
    private const string HideDesktopKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\HideDesktopIcons\NewStartPanel";
    private const string RunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "SoraDrive";

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

    public static bool IsExplorerIntegrated()
    {
        using var clsid = Registry.CurrentUser.OpenSubKey(ClsidSubKey);
        using var fileMenu = Registry.CurrentUser.OpenSubKey(ShellMenuSubKey);
        using var dirMenu = Registry.CurrentUser.OpenSubKey(DirectoryShellMenuSubKey);
        using var bgMenu = Registry.CurrentUser.OpenSubKey(DirectoryBackgroundShellMenuSubKey);
        return clsid is not null && fileMenu is not null && dirMenu is not null && bgMenu is not null;
    }

    public static void RegisterExplorerIntegration(string syncRootPath, string exePath)
    {
        Directory.CreateDirectory(syncRootPath);
        string normSyncRoot = Path.GetFullPath(syncRootPath).TrimEnd('\\');
        string iconValue = $"{exePath},0";

        CleanupLegacyWinRtSidebarEntries(normSyncRoot);

        // 1. Explorer Navigation Pane (CLSID folder shortcut)
        using (var clsid = Registry.CurrentUser.CreateSubKey(ClsidSubKey))
        {
            clsid.SetValue(null, "Sora Drive");
            clsid.SetValue("System.IsPinnedToNameSpaceTree", 1, RegistryValueKind.DWord);
            clsid.SetValue("SortOrderIndex", 0x42, RegistryValueKind.DWord);
        }
        using (var iconKey = Registry.CurrentUser.CreateSubKey($@"{ClsidSubKey}\DefaultIcon"))
            iconKey.SetValue(null, iconValue);

        using (var inproc = Registry.CurrentUser.CreateSubKey($@"{ClsidSubKey}\InProcServer32"))
        {
            inproc.SetValue(null, @"%SystemRoot%\system32\shell32.dll", RegistryValueKind.ExpandString);
            inproc.SetValue("ThreadingModel", "Apartment");
        }

        using (var instance = Registry.CurrentUser.CreateSubKey($@"{ClsidSubKey}\Instance"))
            instance.SetValue("CLSID", "{0E5AAE11-A475-4c5b-AB00-C66DE400274E}");

        using (var bag = Registry.CurrentUser.CreateSubKey($@"{ClsidSubKey}\Instance\InitPropertyBag"))
        {
            bag.SetValue("Attributes", 0x11, RegistryValueKind.DWord);
            bag.SetValue("TargetFolderPath", normSyncRoot);
        }

        using (var shellFolder = Registry.CurrentUser.CreateSubKey($@"{ClsidSubKey}\ShellFolder"))
        {
            shellFolder.SetValue("FolderValueFlags", 0x28, RegistryValueKind.DWord);
            shellFolder.SetValue("Attributes", unchecked((int)0xF080004D), RegistryValueKind.DWord);
        }

        using (var ns = Registry.CurrentUser.CreateSubKey(NameSpaceSubKey))
            ns.SetValue(null, "Sora Drive");

        using (var hide = Registry.CurrentUser.CreateSubKey(HideDesktopKey))
            hide.SetValue(SidebarClsid, 1, RegistryValueKind.DWord);

        // 2. Cascading right-click Context Menu restricted to files and folders inside SyncRootPath
        RegisterShellMenu(ShellMenuSubKey, normSyncRoot, exePath, iconValue);
        RegisterShellMenu(DirectoryShellMenuSubKey, normSyncRoot, exePath, iconValue);
        RegisterBackgroundShellMenu(normSyncRoot, exePath, iconValue);
        SHChangeNotify(0x08000000 /* SHCNE_ASSOCCHANGED */, 0, IntPtr.Zero, IntPtr.Zero);
    }

    private static void RegisterBackgroundShellMenu(string normSyncRoot, string exePath, string iconValue)
    {
        using (var root = Registry.CurrentUser.CreateSubKey(DirectoryBackgroundShellMenuSubKey))
        {
            root.SetValue("MUIVerb", "Sora Drive");
            root.SetValue("SubCommands", "");
            root.SetValue("Icon", iconValue);
            root.SetValue("AppliesTo", $"System.ParsingPath:~<\"{normSyncRoot}\\\" OR System.ParsingPath:=\"{normSyncRoot}\"");
        }

        RegisterVerb(DirectoryBackgroundShellMenuSubKey, "01_Dashboard", "Open Dashboard", exePath, "dashboard", iconValue, "%V");
        RegisterVerb(DirectoryBackgroundShellMenuSubKey, "02_Search", "Quick Search (Ctrl+Alt+F)", exePath, "search", iconValue, "%V");
        RegisterVerb(DirectoryBackgroundShellMenuSubKey, "03_Dehydrate", "Free Up Folder Space (0-byte Placeholders)", exePath, "dehydrate", iconValue, "%V");
    }

    private static void RegisterShellMenu(string shellMenuSubKey, string normSyncRoot, string exePath, string iconValue)
    {
        using (var root = Registry.CurrentUser.CreateSubKey(shellMenuSubKey))
        {
            root.SetValue("MUIVerb", "Sora Drive");
            root.SetValue("SubCommands", "");
            root.SetValue("Icon", iconValue);
            root.SetValue("AppliesTo", $"System.ParsingPath:~<\"{normSyncRoot}\\\"");
        }

        RegisterVerb(shellMenuSubKey, "01_Pin", "Keep Always Offline (Pin)", exePath, "pin", iconValue);
        RegisterVerb(shellMenuSubKey, "02_Dehydrate", "Free Up Space (0-byte Placeholder)", exePath, "dehydrate", iconValue);
        RegisterVerb(shellMenuSubKey, "03_Share", "Copy Share Link", exePath, "share", iconValue);
        RegisterVerb(shellMenuSubKey, "04_Browser", "Open in Browser", exePath, "browser", iconValue);
    }

    private static void RegisterVerb(
        string shellMenuSubKey,
        string keyName,
        string label,
        string exePath,
        string action,
        string iconValue,
        string pathArg = "%1")
    {
        using var verb = Registry.CurrentUser.CreateSubKey($@"{shellMenuSubKey}\shell\{keyName}");
        verb.SetValue("MUIVerb", label);
        verb.SetValue("Icon", iconValue);
        using var cmd = Registry.CurrentUser.CreateSubKey($@"{shellMenuSubKey}\shell\{keyName}\command");
        cmd.SetValue(null, $"\"{exePath}\" --action {action} \"{pathArg}\"");
    }

    public static void UnregisterExplorerIntegration()
    {
        Registry.CurrentUser.DeleteSubKeyTree(ShellMenuSubKey, throwOnMissingSubKey: false);
        Registry.CurrentUser.DeleteSubKeyTree(DirectoryShellMenuSubKey, throwOnMissingSubKey: false);
        Registry.CurrentUser.DeleteSubKeyTree(DirectoryBackgroundShellMenuSubKey, throwOnMissingSubKey: false);
        Registry.CurrentUser.DeleteSubKeyTree(NameSpaceSubKey, throwOnMissingSubKey: false);
        Registry.CurrentUser.DeleteSubKeyTree(ClsidSubKey, throwOnMissingSubKey: false);
        CleanupLegacyWinRtSidebarEntries(targetSyncRoot: null);

        using var hide = Registry.CurrentUser.OpenSubKey(HideDesktopKey, writable: true);
        hide?.DeleteValue(SidebarClsid, throwOnMissingValue: false);
        SHChangeNotify(0x08000000 /* SHCNE_ASSOCCHANGED */, 0, IntPtr.Zero, IntPtr.Zero);
    }

    private static void CleanupLegacyWinRtSidebarEntries(string? targetSyncRoot)
    {
        foreach (string clsidRootPath in new[] { @"Software\Classes\CLSID", @"Software\Classes\WOW6432Node\CLSID" })
        {
            using var clsidRoot = Registry.CurrentUser.OpenSubKey(clsidRootPath, writable: true);
            if (clsidRoot is null) continue;

            foreach (string subName in clsidRoot.GetSubKeyNames())
            {
                if (string.Equals(subName, SidebarClsid, StringComparison.OrdinalIgnoreCase))
                    continue;

                bool isLegacySora = false;
                using (var entry = clsidRoot.OpenSubKey(subName))
                {
                    string? defName = entry?.GetValue(null) as string;
                    using var bag = entry?.OpenSubKey(@"Instance\InitPropertyBag");
                    string? target = (bag?.GetValue("TargetFolderPath") as string)?.TrimEnd('\\');

                    if (string.Equals(defName, "SoraDrive", StringComparison.OrdinalIgnoreCase) &&
                        (targetSyncRoot is null || string.Equals(target, targetSyncRoot, StringComparison.OrdinalIgnoreCase)))
                    {
                        isLegacySora = true;
                    }
                }

                if (isLegacySora)
                {
                    clsidRoot.DeleteSubKeyTree(subName, throwOnMissingSubKey: false);
                    Registry.CurrentUser.DeleteSubKeyTree(
                        $@"Software\Microsoft\Windows\CurrentVersion\Explorer\Desktop\NameSpace\{subName}",
                        throwOnMissingSubKey: false);
                }
            }
        }
    }

    public static bool IsStartOnWindowsLoginEnabled()
    {
        using var run = Registry.CurrentUser.OpenSubKey(RunSubKey);
        return run?.GetValue(RunValueName) is string val && !string.IsNullOrWhiteSpace(val);
    }

    public static void SetStartOnWindowsLogin(bool enabled, string exePath)
    {
        using var run = Registry.CurrentUser.CreateSubKey(RunSubKey);
        if (enabled)
            run.SetValue(RunValueName, $"\"{exePath}\" --minimized");
        else
            run.DeleteValue(RunValueName, throwOnMissingValue: false);
    }
}
