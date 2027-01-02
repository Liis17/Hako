using Hako.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using static Hako.HakoStrings;

namespace Hako;

public sealed partial class CubicleLoginPage : Page
{
    private readonly CancellationTokenSource _lifetime = new();
    private AppCoordinator _app = null!;
    private Cubicle.PublicApi.EmailChallenge? _challenge;

    public CubicleLoginPage()
    {
        InitializeComponent();
        Back.Content = Get("BackButton");
        Heading.Text = Get("CubicleTitle");
        Hint.Text = Get("CubicleIntro");
        Username.PlaceholderText = Get("CubicleUsername");
        Secret.PlaceholderText = Get("CubiclePassword");
        Email.PlaceholderText = Get("CubicleEmail");
        Code.PlaceholderText = Get("CubicleCode");
        Submit.Content = Get("CubicleEnter");
        Resend.Content = Get("CubicleResend");
    }

    protected override void OnNavigatedTo(NavigationEventArgs e) => _app = (AppCoordinator)e.Parameter;

    protected override void OnNavigatedFrom(NavigationEventArgs e) => CloseForm();

    internal void CloseForm()
    {
        _lifetime.Cancel();
        Secret.Password = Code.Text = "";
        _challenge = null;
    }

    private void Back_Click(object sender, RoutedEventArgs e) => _app.OpenSettings(SettingsSection.Profile);

    private async Task ShowCodeAsync(TimeSpan delay, string? email)
    {
        Email.Visibility = Visibility.Collapsed;
        Code.Visibility = Resend.Visibility = Visibility.Visible;
        Hint.Text = Get("CubicleVerify") + " " + email;
        Submit.Content = Get("CubicleConfirm");
        Resend.IsEnabled = false;
        try
        {
            await Task.Delay(delay, _lifetime.Token);
            Resend.IsEnabled = true;
        }
        catch (OperationCanceledException) { }
    }

    private async void Submit_Click(object sender, RoutedEventArgs e)
    {
        var token = _lifetime.Token;
        if (Busy.IsActive) return;
        var resend = ReferenceEquals(sender, Resend);
        Submit.IsEnabled = false;
        Busy.IsActive = true;
        ErrorText.Visibility = Visibility.Collapsed;
        try
        {
            if (_challenge == null)
            {
                _challenge = await App.Cubicle.LoginAsync(Username.Text.Trim(), Secret.Password, token);
                Secret.Password = "";
                if (_challenge != null)
                {
                    Username.Visibility = Secret.Visibility = Visibility.Collapsed;
                    if (_challenge.IsEmailMissing)
                    {
                        Email.Visibility = Visibility.Visible;
                        Hint.Text = Get("CubicleEmail");
                        Submit.Content = Get("CubicleSend");
                    }
                    else _ = ShowCodeAsync(_challenge.ResendAfter, _challenge.MaskedEmail);
                    return;
                }
            }
            else if (resend || Email.Visibility == Visibility.Visible)
            {
                var wait = await App.Cubicle.SendCodeAsync(resend ? null : Email.Text.Trim(), token);
                _ = ShowCodeAsync(wait.ResendAfter, wait.MaskedEmail);
                return;
            }
            else await App.Cubicle.ConfirmAsync(Code.Text.Trim(), token);
            if (!token.IsCancellationRequested) _app.OpenSettings(SettingsSection.Profile);
        }
        catch (Exception ex)
        {
            ErrorText.Text = Get(ex is Cubicle.PublicApi.CubicleApiException { StatusCode: Grpc.Core.StatusCode.FailedPrecondition or Grpc.Core.StatusCode.InvalidArgument }
                ? "CubicleRejected" : "CubicleError");
            ErrorText.Visibility = Visibility.Visible;
        }
        finally
        {
            Busy.IsActive = false;
            Submit.IsEnabled = true;
        }
    }
}
