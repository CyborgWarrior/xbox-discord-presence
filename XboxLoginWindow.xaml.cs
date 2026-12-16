using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Web;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using XboxDiscordPresence.Services;

namespace XboxDiscordPresence
{
    public partial class XboxLoginWindow : Window
    {
        private readonly bool _forceAccountSelection;
        private readonly OAuthSignInRequest _request = OAuthSignInRequest.Create();
        private bool _isClosed;
        private bool _codeExtracted;

        public string? ExtractedAuthCode { get; private set; }
        public string CodeVerifier => _request.CodeVerifier;

        public XboxLoginWindow(bool forceAccountSelection = false)
        {
            _forceAccountSelection = forceAccountSelection;
            InitializeComponent();
            Loaded += XboxLoginWindow_Loaded;
            Closed += (_, _) =>
            {
                _isClosed = true;
                try { AuthWebView.Dispose(); } catch (Exception ex) { Debug.WriteLine($"[XboxLoginWindow] Dispose warning: {ex.Message}"); }
            };
        }

        public static string GetWebView2UserDataFolder() =>
            Path.Combine(SettingsService.GetAppDataDirectory(), "WebView2");

        public static void PurgeWebView2Cache()
        {
            try
            {
                string folder = GetWebView2UserDataFolder();
                if (Directory.Exists(folder))
                    Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[XboxLoginWindow] WebView2 cleanup warning: {ex.Message}");
            }
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            WindowThemeHelper.ApplyDarkTitleBar(this, captionColorRef: 0x00171412, borderColorRef: 0x00382C24);
        }

        private async void XboxLoginWindow_Loaded(object sender, RoutedEventArgs e)
        {
            try
            {
                string userDataFolder = GetWebView2UserDataFolder();
                var env = await CoreWebView2Environment.CreateAsync(null, userDataFolder);
                if (_isClosed)
                    return;

                // Use InPrivate mode so Microsoft login cookies & session storage are never left behind on disk
                var controllerOptions = env.CreateCoreWebView2ControllerOptions();
                controllerOptions.IsInPrivateModeEnabled = true;

                await AuthWebView.EnsureCoreWebView2Async(env, controllerOptions);
                if (_isClosed || AuthWebView.CoreWebView2 == null)
                    return;

                if (_forceAccountSelection)
                {
                    AuthWebView.CoreWebView2.CookieManager.DeleteAllCookies();
                }

                WebViewStatusText.Visibility = Visibility.Collapsed;
                AuthWebView.Source = new Uri(XboxLiveDirectClient.GetAuthorizationUrl(_forceAccountSelection, _request));
            }
            catch (Exception ex)
            {
                if (!_isClosed)
                {
                    WebViewStatusText.Text = $"WebView2 unavailable ({ex.Message}). Click 'Open in Browser' above, sign in, and paste the redirected URL.";
                }
            }
        }

        private void AuthWebView_NavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
        {
            if (TryAcceptAuthCode(e.Uri, allowRawCode: false))
            {
                e.Cancel = true;
            }
        }

        private void AuthWebView_NavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            if (!_isClosed && AuthWebView.Source != null)
            {
                TryAcceptAuthCode(AuthWebView.Source.ToString(), allowRawCode: false);
            }
        }

        private bool TryAcceptAuthCode(string? input, bool allowRawCode)
        {
            if (_isClosed || _codeExtracted)
                return false;

            string? code = TryParseAuthCode(input, allowRawCode, _request.State);
            if (string.IsNullOrWhiteSpace(code))
                return false;

            _codeExtracted = true;
            ExtractedAuthCode = code;
            try
            {
                DialogResult = true;
                Close();
            }
            catch (InvalidOperationException ex)
            {
                Debug.WriteLine($"[XboxLoginWindow] DialogResult close warning: {ex.Message}");
            }
            return true;
        }

        /// <summary>
        /// Extracts an OAuth2 authorization code from the exact official Microsoft desktop OAuth redirect URL
        /// (https://login.live.com/oauth20_desktop.srf?code=...) or, when allowRawCode is true for manual paste,
        /// a query fragment or raw code string. When expectedState is given, a URL or fragment must carry it.
        /// A raw code has no state; PKCE is what ties it to this sign-in.
        /// </summary>
        public static string? TryParseAuthCode(string? input, bool allowRawCode, string? expectedState = null)
        {
            if (string.IsNullOrWhiteSpace(input))
                return null;

            string trimmed = input.Trim();

            if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            {
                // Strictly validate official HTTPS host + exact registered redirect path so intermediate
                // federated SSO / IdP / error URLs containing '?code=' never prematurely abort sign-in.
                bool isOfficialRedirect =
                    string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(uri.Host, "login.live.com", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(uri.AbsolutePath, "/oauth20_desktop.srf", StringComparison.OrdinalIgnoreCase) &&
                    string.IsNullOrEmpty(uri.UserInfo);

                if (!isOfficialRedirect)
                    return null;

                var query = HttpUtility.ParseQueryString(uri.Query);
                if (expectedState != null && !string.Equals(query["state"], expectedState, StringComparison.Ordinal))
                    return null;

                string code = (query["code"] ?? "").Trim();
                return string.IsNullOrWhiteSpace(code) ? null : code;
            }

            if (!allowRawCode)
                return null;

            // Support manually pasting a query fragment like "?code=M.C512_..." or "code=M.C512_..."
            if (trimmed.Contains("code=", StringComparison.OrdinalIgnoreCase))
            {
                string queryPart = trimmed.StartsWith('?') ? trimmed : "?" + trimmed;
                var query = HttpUtility.ParseQueryString(queryPart);
                if (expectedState != null && !string.Equals(query["state"], expectedState, StringComparison.Ordinal))
                    return null;

                string code = (query["code"] ?? "").Trim();
                return string.IsNullOrWhiteSpace(code) ? null : code;
            }

            if (trimmed.Length >= 10 &&
                !trimmed.Any(char.IsWhiteSpace) &&
                !trimmed.Contains("://", StringComparison.Ordinal) &&
                !trimmed.Contains('?'))
            {
                return trimmed;
            }

            return null;
        }

        private void OpenBrowserBtn_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string authUrl = XboxLiveDirectClient.GetAuthorizationUrl(_forceAccountSelection, _request);
                if (!SharedHttp.IsHttpOrHttpsUri(authUrl, out var parsed) || parsed == null)
                    return;

                Process.Start(new ProcessStartInfo
                {
                    FileName = parsed.AbsoluteUri,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not launch browser: {ex.Message}", "Browser Error", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void SubmitCodeBtn_Click(object sender, RoutedEventArgs e)
        {
            string input = RedirectUrlBox.Text.Trim();
            if (!TryAcceptAuthCode(input, allowRawCode: true))
            {
                MessageBox.Show(
                    "Please paste the full redirected URL containing '?code=...' (or the raw code string) from a sign-in started in this window.",
                    "Invalid Redirect URL",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }

        private void CancelBtn_Click(object sender, RoutedEventArgs e)
        {
            if (!_isClosed)
            {
                DialogResult = false;
                Close();
            }
        }
    }
}
