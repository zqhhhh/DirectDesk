using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace DirectDesk
{
    internal static partial class Checks
    {
        private static void GitHubAuthorizationUriCheck()
        {
            const string authorization = "https://github.com/login/oauth/authorize";
            const string query = "?client_id=fixture&state=example%2Bnonce";
            Uri uri;
            Require(NativeRustDeskAccountBrowser.TryGetAuthorizationUri(authorization + query,out uri) &&
                uri != null && uri.AbsoluteUri == authorization + query,
                "the official GitHub authorization page or its query was changed");
            Require(NativeRustDeskAccountBrowser.TryGetAuthorizationUri(
                "https://github.com:443/login/oauth/authorize" + query,out uri) && uri.IsDefaultPort,
                "the default HTTPS port was not accepted");

            foreach (string target in new[]
            {
                null,
                "",
                "/login/oauth/authorize" + query,
                "http://github.com/login/oauth/authorize" + query,
                "https://user:password@github.com/login/oauth/authorize" + query,
                "https://github.com@example.test/login/oauth/authorize" + query,
                "https://github.com:8443/login/oauth/authorize" + query,
                "https://github.com.example.test/login/oauth/authorize" + query,
                "https://login.github.com/login/oauth/authorize" + query,
                "https://github.example/login/oauth/authorize" + query,
                "https://github.com/login/oauth/access_token" + query,
                "https://github.com/login/oauth/authorize/" + query,
                authorization + query + "#fragment",
                authorization + query + "#",
                authorization,
                authorization + "?"
            })
                Require(!NativeRustDeskAccountBrowser.TryGetAuthorizationUri(target,out uri),
                    "an unexpected GitHub authorization address was accepted: " + (target ?? "<null>"));
        }

        private static void GitHubAccountRowCheck(Window window)
        {
            var row = window.FindName("NativeRustAccountRow") as FrameworkElement;
            var login = window.FindName("NativeRustAccountButton") as Button;
            Require(row != null && login != null && Parents(login).Contains(row),
                "the account row or its login button was missing");
            if (NativeRustDeskEngine.IsBundled)
                Require(row.Visibility == Visibility.Visible && login.IsEnabled &&
                    string.Equals(login.Content as string,"GitHub 登录",StringComparison.Ordinal),
                    "the native account row did not offer GitHub login");
            else
                Require(row.Visibility == Visibility.Collapsed,"the fallback edition exposed native account login");
        }
    }
}
