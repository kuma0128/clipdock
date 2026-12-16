using System.Windows;
using Microsoft.Web.WebView2.Core;
using Localization = ClipDock.Core.Localization;

namespace ClipDock.App;

// A page's own pop-up in the sign-in session. "Sign in with ..." opens the other account's page this way; that page
// reports back to the one that opened it and closes itself, which works only in a window of its own.
public partial class SessionPopupWindow : Window
{
    internal SessionPopupWindow(Window owner)
    {
        InitializeComponent();
        ScreenFit.KeepOnScreen(this);
        FontFamily = UiFont.For(Localization.Language);
        Owner = owner;
        Closed += (_, _) => Web.Dispose();
    }

    internal async Task<CoreWebView2> StartAsync(CoreWebView2Environment environment)
    {
        await Web.EnsureCoreWebView2Async(environment);
        var core = Web.CoreWebView2;
        core.SourceChanged += (_, _) => Address.Text = core.Source;
        core.DocumentTitleChanged += (_, _) => { if (core.DocumentTitle.Length > 0) Title = core.DocumentTitle; };
        core.WindowCloseRequested += (_, _) => Close();
        return core;
    }
}
