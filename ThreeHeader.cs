using System;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

internal static class ThreeHeader
{
    internal const string SceneUrl = "https://deep-cleaner.invalid/index.html";

    internal static async Task<WebView2> Mount(Panel host, string profile)
    {
        string assets = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ui");
        if (!File.Exists(Path.Combine(assets, "index.html"))) return null;

        var view = new WebView2 {
            Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(19, 38, 43),
            TabStop = false, AllowExternalDrop = false
        };
        try
        {
            host.Controls.Add(view);
            var environment = await CoreWebView2Environment.CreateAsync(null, profile);
            await view.EnsureCoreWebView2Async(environment);
            var browser = view.CoreWebView2;
            browser.Settings.AreDevToolsEnabled = false;
            browser.Settings.AreDefaultContextMenusEnabled = false;
            browser.Settings.AreHostObjectsAllowed = false;
            browser.Settings.IsWebMessageEnabled = false;
            browser.Settings.AreBrowserAcceleratorKeysEnabled = false;
            browser.NavigationStarting += (sender, args) => args.Cancel = args.Uri != SceneUrl;
            browser.NewWindowRequested += (sender, args) => args.Handled = true;
            browser.SetVirtualHostNameToFolderMapping("deep-cleaner.invalid", assets,
                CoreWebView2HostResourceAccessKind.DenyCors);
            browser.Navigate(SceneUrl);
            return view;
        }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine(error);
            view.Dispose();
            return null;
        }
    }
}
