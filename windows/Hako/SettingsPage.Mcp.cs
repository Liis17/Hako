using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace Hako;

public sealed partial class SettingsPage
{
    private bool _updatingMcp;

    private void Mcp_Changed(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(RefreshMcp);

    private void RefreshMcp()
    {
        if (_mcp is not { } mcp) return;
        McpTitle.Text = HakoStrings.Get("McpTitle");
        McpDescription.Text = HakoStrings.Get("McpDescription");
        AutomationProperties.SetName(McpSwitch, HakoStrings.Get("McpSwitch"));
        McpSwitch.OnContent = McpSwitch.OffContent = HakoStrings.Get("McpSwitch");
        McpEndpoint.Text = string.Format(HakoStrings.Get("McpEndpoint"), mcp.Endpoint);
        CopyMcpConfigButton.Content = HakoStrings.Get("McpCopyConfig");
        RenewMcpTokenButton.Content = HakoStrings.Get("McpRenewToken");
        McpStatus.Text = HakoStrings.Get(mcp.ErrorResourceKey ?? (mcp.Running ? "McpStatusRunning" : "McpStatusOff"));
        CopyMcpConfigButton.IsEnabled = RenewMcpTokenButton.IsEnabled = mcp.Enabled;
        _updatingMcp = true;
        McpSwitch.IsOn = mcp.Enabled;
        _updatingMcp = false;
    }

    private async void McpSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_updatingMcp || _mcp is not { } mcp) return;
        var enabled = McpSwitch.IsOn;
        McpSwitch.IsEnabled = false;
        await Task.Run(() => mcp.SetEnabledAsync(enabled));
        McpSwitch.IsEnabled = true;
    }

    private async void CopyMcpConfigButton_Click(object sender, RoutedEventArgs e)
    {
        if (_mcp is not { } mcp) return;
        if (await Task.Run(mcp.CreateClientConfiguration) is not { } configuration)
        {
            McpStatus.Text = HakoStrings.Get("McpErrorToken");
            return;
        }

        try
        {
            var data = new DataPackage();
            data.SetText(configuration);
            // The configuration contains the token, so it stays out of the clipboard history and other devices.
            var copied = Clipboard.SetContentWithOptions(data,
                new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false });
            Clipboard.Flush();
            McpStatus.Text = HakoStrings.Get(copied ? "McpCopied" : "McpErrorCopy");
        }
        catch (Exception)
        {
            McpStatus.Text = HakoStrings.Get("McpErrorCopy");
        }
    }

    private async void RenewMcpTokenButton_Click(object sender, RoutedEventArgs e)
    {
        if (_mcp is not { } mcp) return;
        var answer = await HakoDialogs.ConfirmAsync(HakoStrings.Get("McpRenewTokenTitle"), HakoStrings.Get("McpRenewTokenMessage"),
            HakoStrings.Get("McpRenewToken"), HakoStrings.Get("CancelButton"), destructive: true);
        if (answer != ContentDialogResult.Primary) return;
        await Task.Run(mcp.RenewTokenAsync);
        // Mcp_Changed has already queued a refresh of the status; this text follows it.
        if (mcp.ErrorResourceKey is null) DispatcherQueue.TryEnqueue(() => McpStatus.Text = HakoStrings.Get("McpRenewed"));
    }
}
