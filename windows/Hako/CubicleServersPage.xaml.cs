using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Linq;

namespace Hako;

public sealed partial class CubicleServersPage : Page
{
    private readonly CancellationTokenSource _lifetime = new();

    public CubicleServersPage()
    {
        InitializeComponent();
        Heading.Text = HakoStrings.Get("CubicleServers");
        ToolTipService.SetToolTip(Reload, HakoStrings.Get("CubicleRefresh"));
    }

    protected override void OnNavigatedTo(NavigationEventArgs e) => _ = LoadAsync();
    protected override void OnNavigatedFrom(NavigationEventArgs e) => _lifetime.Cancel();
    private void Reload_Click(object sender, RoutedEventArgs e) => _ = LoadAsync();

    private async Task LoadAsync()
    {
        Reload.IsEnabled = false;
        Busy.IsActive = true;
        Status.Text = "";
        try
        {
            var result = await App.Cubicle.ServersAsync(_lifetime.Token);
            var servers = result?.Servers ?? [];
            Servers.ItemsSource = servers.Select(server => new CubicleRow(server.FullName,
                $"Minecraft {server.McVersion}   ·   {server.Domain}:{server.Port}",
                Uri.TryCreate(server.Media?.Icon?.FileUrl, UriKind.Absolute, out var uri) && uri.Scheme == "https"
                    ? new BitmapImage(uri) { DecodePixelWidth = 112 } : null)).ToArray();
            if (servers.Length == 0) Status.Text = HakoStrings.Get("CubicleEmpty");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception)
        {
            Servers.ItemsSource = null;
            Status.Text = HakoStrings.Get("CubicleError");
        }
        finally
        {
            Reload.IsEnabled = true;
            Busy.IsActive = false;
        }
    }
}

public sealed record CubicleRow(string Name, string Details, BitmapImage? Icon)
{
    public override string ToString() => Name;
}
