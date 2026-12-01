using System.IO;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using PsApp.Core.Auth;

namespace PsApp.Windows;

/// <summary>
/// Hosts Sony's official sign-in page in WebView2, so credentials are only ever entered there.
/// The user confirms once Sony's verification is done, and the window closes after the OAuth exchange.
/// </summary>
public sealed partial class SonyLoginWindow : Window
{
    private const string SignInUrl = "https://www.playstation.com/acct/management";
    private const string SsoCookieUrl = "https://ca.account.sony.com/api/v1/ssocookie";
    private readonly Func<string, CancellationToken, Task<PsnTokens>> _exchangeLogin;
    private readonly TaskCompletionSource<PsnTokens?> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _lifetime = new();
    private bool _closed;
    private bool _checking;

    internal SonyLoginWindow(Func<string, CancellationToken, Task<PsnTokens>> exchangeLogin)
    {
        _exchangeLogin = exchangeLogin;
        InitializeComponent();
        Title = Loc.T("login.windowTitle");
        LoadingText.Text = Loc.T("login.loading");
        CheckSessionButton.Content = Loc.T("login.checkSession");
        Loaded += async (_, _) => await InitAsync();
        Closed += (_, _) =>
        {
            _closed = true;
            _lifetime.Cancel();
            _lifetime.Dispose();
            Browser.Dispose();
            _result.TrySetResult(null);
        };
    }

    internal static async Task<PsnTokens?> ShowAndSignInAsync(Window owner, Func<string, CancellationToken, Task<PsnTokens>> exchangeLogin)
    {
        var win = new SonyLoginWindow(exchangeLogin) { Owner = owner };
        win.Show();
        return await win._result.Task;
    }

    private async Task InitAsync()
    {
        try
        {
            var profileDir = LocalStore.SecretsPath("webview2");
            Directory.CreateDirectory(profileDir);
            var env = await CoreWebView2Environment.CreateAsync(userDataFolder: profileDir);
            if (_closed) return;
            var options = env.CreateCoreWebView2ControllerOptions();
            options.IsInPrivateModeEnabled = true;
            await Browser.EnsureCoreWebView2Async(env, options);
            if (_closed) return;
            var web = Browser.CoreWebView2;
            web.NavigationCompleted += OnNavigationCompleted;
            web.SourceChanged += (_, _) =>
                HostText.Text = Uri.TryCreate(web.Source, UriKind.Absolute, out var uri) ? uri.Host : "";
            web.Navigate(SignInUrl);
        }
        catch (Exception ex) when (!_closed)
        {
            LoadingText.Text = Loc.T("login.webViewUnavailable");
            SessionLog.Write("accesso", "WebView2: " + ex.GetType().Name);
        }
        catch (Exception) when (_closed) { }
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (_closed) return;
        LoadingOverlay.Visibility = Visibility.Collapsed;
        CheckSessionButton.IsEnabled = e.IsSuccess && !_checking;
        if (e.IsSuccess && LoginStatusText.Visibility == Visibility.Collapsed) ShowStatus("login.finishSony");
    }

    private async void CheckSession_Click(object sender, RoutedEventArgs e)
    {
        if (_closed || _checking || Browser.CoreWebView2 is not { } web) return;
        _checking = true;
        CheckSessionButton.IsEnabled = false;
        ShowStatus("login.verifying");
        var cancellationToken = _lifetime.Token;
        try
        {
            var cookies = await web.CookieManager.GetCookiesAsync(SsoCookieUrl);
            if (_closed) return;
            var cookie = cookies.FirstOrDefault(c => c.Name == "npsso" && (c.IsSession || c.Expires > DateTime.UtcNow));
            if (string.IsNullOrWhiteSpace(cookie?.Value))
            {
                ShowStatus("login.sessionNotFound");
                return;
            }

            // Sony may set the cookie while two-step verification is still in progress,
            // so keep the same page open until the exchange succeeds.
            var tokens = await _exchangeLogin(cookie.Value, cancellationToken);
            if (!_closed && _result.TrySetResult(tokens)) Close();
        }
        catch (Exception ex)
        {
            if (_closed) return;
            SessionLog.Write("accesso", "Verifica sessione Sony: " + ex.GetType().Name);
            ShowStatus(ex is PsnAuthException ? "login.sessionNotFound" : "login.verifyFailed");
        }
        finally
        {
            _checking = false;
            if (!_closed) CheckSessionButton.IsEnabled = true;
        }
    }

    private void ShowStatus(string key)
    {
        LoginStatusText.Text = Loc.T(key);
        LoginStatusText.Visibility = Visibility.Visible;
    }
}
