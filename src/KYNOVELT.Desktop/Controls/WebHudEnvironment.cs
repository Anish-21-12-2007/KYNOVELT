using System.IO;
using Microsoft.Web.WebView2.Core;

namespace KYNOVELT.Desktop.Controls;

internal static class WebHudEnvironment
{
    internal const string VirtualHost = "webhud.kynovelt.local";
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static CoreWebView2Environment? sharedEnv;
    private static string? cacheDir;

    internal static string? ResolveWebHudDirectory()
    {
        string baseDir = Path.Combine(AppContext.BaseDirectory, "WebHud");
        if (Directory.Exists(baseDir))
            return baseDir;

        string? dir = AppContext.BaseDirectory;
        for (int i = 0; i < 6 && dir != null; i++)
        {
            string candidate = Path.Combine(dir, "src", "KYNOVELT.Desktop", "WebHud");
            if (Directory.Exists(candidate))
                return candidate;
            dir = Path.GetDirectoryName(dir);
        }

        return null;
    }

    internal static bool HasModule(string moduleFolder)
    {
        string? root = ResolveWebHudDirectory();
        return root != null && File.Exists(Path.Combine(root, moduleFolder, "index.html"));
    }

    internal static bool IsModuleDocument(string source, string module) =>
        IsModuleResource(source, module) && Uri.TryCreate(source, UriKind.Absolute, out var uri) &&
        uri.AbsolutePath == $"/{module}/index.html" && uri.Query.Length == 0 && uri.Fragment.Length == 0;

    private static bool IsModuleResource(string source, string module) =>
        Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Host.Equals(VirtualHost, StringComparison.OrdinalIgnoreCase) &&
        uri.AbsolutePath.StartsWith($"/{module}/", StringComparison.Ordinal);

    internal static async Task<CoreWebView2Environment?> GetEnvironmentAsync(CancellationToken token = default)
    {
        if (sharedEnv != null)
            return sharedEnv;

        await Gate.WaitAsync(token).ConfigureAwait(true);
        try
        {
            if (sharedEnv != null)
                return sharedEnv;

            cacheDir = Path.Combine(Path.GetTempPath(), "KYNOVELT", "WebHud", Environment.ProcessId.ToString());
            Directory.CreateDirectory(cacheDir);
            var options = new CoreWebView2EnvironmentOptions("--disable-background-networking --disable-component-update --no-first-run")
            {
                AreBrowserExtensionsEnabled = false
            };
            sharedEnv = await CoreWebView2Environment.CreateAsync(null, cacheDir, options).ConfigureAwait(true);
            return sharedEnv;
        }
        catch
        {
            return null;
        }
        finally
        {
            Gate.Release();
        }
    }

    internal static bool ConfigureLocalHudWebView(CoreWebView2 core, string allowedModule)
    {
        string? webHudDir = ResolveWebHudDirectory();
        if (webHudDir == null)
            return false;

        core.Settings.AreDevToolsEnabled = false;
        core.Settings.AreDefaultScriptDialogsEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsZoomControlEnabled = false;
        core.Settings.AreHostObjectsAllowed = false;

        core.SetVirtualHostNameToFolderMapping(
            VirtualHost,
            webHudDir,
                CoreWebView2HostResourceAccessKind.DenyCors);

        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
        core.WebResourceRequested += (_, args) =>
        {
            if (!IsModuleResource(args.Request.Uri, allowedModule))
                args.Response = core.Environment.CreateWebResourceResponse(Stream.Null, 403, "HUD resource denied", "");
        };
        core.NavigationStarting += (_, args) => args.Cancel = !IsModuleDocument(args.Uri, allowedModule);
        core.FrameNavigationStarting += (_, args) => args.Cancel = true;
        core.NewWindowRequested += (_, args) => args.Handled = true;
        core.DownloadStarting += (_, args) => args.Cancel = true;
        core.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
        return true;
    }

    internal static void CleanupCache()
    {
        if (cacheDir == null || !Directory.Exists(cacheDir))
            return;
        try
        {
            Directory.Delete(cacheDir, recursive: true);
        }
        catch
        {
            // Ignore locked WebView2 cache files at shutdown
        }
    }
}
