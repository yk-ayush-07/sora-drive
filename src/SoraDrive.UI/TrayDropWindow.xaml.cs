using System.ComponentModel;
using System.IO;
using System.Windows;
using SoraDrive.SyncEngine;

namespace SoraDrive.UI;

public partial class TrayDropWindow : Window
{
    private readonly SoraSyncOrchestrator _orchestrator;

    public TrayDropWindow(SoraSyncOrchestrator orchestrator)
    {
        _orchestrator = orchestrator;
        InitializeComponent();
        RefreshAccounts();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WindowBackdropHelper.ApplyAbyssDarkChrome(this);
    }

    public void RefreshAccounts()
    {
        var accounts = _orchestrator.CurrentConfig.Accounts.ToList();
        string? prev = AccountCombo.SelectedValue as string;
        AccountCombo.ItemsSource = accounts;
        if (prev is not null && accounts.Any(a => a.AccountId == prev))
            AccountCombo.SelectedValue = prev;
        else if (accounts.Count > 0)
            AccountCombo.SelectedIndex = 0;
    }

    private void DropBorder_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop)
            ? System.Windows.DragDropEffects.Copy
            : System.Windows.DragDropEffects.None;
        e.Handled = true;
    }

    private async void DropBorder_Drop(object sender, System.Windows.DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop)) return;
        var files = (string[])e.Data.GetData(System.Windows.DataFormats.FileDrop);
        await QueuePathsAsync(files);
    }

    private async void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Title = "Select files to upload" };
        if (dlg.ShowDialog() == true)
            await QueuePathsAsync(dlg.FileNames);
    }

    private async Task QueuePathsAsync(IEnumerable<string> paths)
    {
        string? accountId = AccountCombo.SelectedValue as string ?? _orchestrator.CurrentConfig.Accounts.FirstOrDefault()?.AccountId;
        if (accountId is null)
        {
            DropStatusText.Text = "Connect a cloud account first in Dashboard.";
            return;
        }

        try
        {
            bool moveSource = FreeSourceAfterDropCheck.IsChecked == true;
            var (files, folders) = await _orchestrator.EnqueuePathsAsync(
                paths,
                accountId,
                deleteSourceOnSuccess: moveSource);
            DropStatusText.Text = (files > 0 || folders > 0)
                ? (folders > 0 ? $"Queued {files} file(s) in {folders} folder(s)!" : $"Queued {files} file(s) for upload!")
                : "No valid files found in drop.";
        }
        catch (Exception ex)
        {
            DropStatusText.Text = $"Queue failed: {ex.Message}";
        }
    }

    private void Window_Closing(object sender, CancelEventArgs e)
    {
        e.Cancel = true;
        Hide();
    }
}
