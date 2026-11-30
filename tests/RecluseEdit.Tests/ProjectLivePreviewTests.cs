using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RecluseEdit.Core.Models;
using RecluseEdit.Core.Services;

namespace RecluseEdit.Tests;

[TestClass]
public sealed class ProjectLivePreviewTests
{
    private string _tempDir = string.Empty;

    [TestInitialize]
    public void Setup()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "RecluseEdit_PreviewTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    [TestMethod]
    public void DetectProfile_RecognizesAngularProjectAndResolvesRoute()
    {
        File.WriteAllText(Path.Combine(_tempDir, "angular.json"), "{}");
        File.WriteAllText(Path.Combine(_tempDir, "package.json"), """
        {
          "dependencies": { "@angular/core": "^19.0.0" },
          "scripts": { "start": "ng serve" }
        }
        """);

        var routesDir = Path.Combine(_tempDir, "src", "app");
        Directory.CreateDirectory(routesDir);
        File.WriteAllText(Path.Combine(routesDir, "app.routes.ts"), """
        export const routes = [
          { path: '', component: HomeComponent },
          { path: 'about', component: AboutComponent }
        ];
        """);
        var aboutHtml = Path.Combine(routesDir, "about", "about.component.html");
        Directory.CreateDirectory(Path.GetDirectoryName(aboutHtml)!);
        File.WriteAllText(aboutHtml, "<h1>About</h1>");

        var profile = ProjectFrameworkDetector.DetectProfile(_tempDir);

        Assert.AreEqual(ProjectFrameworkKind.Angular, profile.Framework);
        Assert.AreEqual("npm", profile.PackageManager);
        Assert.AreEqual("start", profile.Arguments);

        var resolvedRoute = ProjectFrameworkDetector.ResolvePageRoute(_tempDir, profile, aboutHtml);
        Assert.AreEqual("/about", resolvedRoute);
        Assert.Contains("/about", profile.DiscoveredRoutes);
    }

    [TestMethod]
    public void DetectProfile_RecognizesReactViteWithPnpmAndResolvesRouterPath()
    {
        File.WriteAllText(Path.Combine(_tempDir, "pnpm-lock.yaml"), "lockfileVersion: 9.0");
        File.WriteAllText(Path.Combine(_tempDir, "package.json"), """
        {
          "dependencies": { "react": "^19.0.0", "react-router-dom": "^7.0.0" },
          "devDependencies": { "vite": "^6.0.0" },
          "scripts": { "dev": "vite", "build": "vite build" }
        }
        """);

        var srcDir = Path.Combine(_tempDir, "src");
        Directory.CreateDirectory(srcDir);
        File.WriteAllText(Path.Combine(srcDir, "App.tsx"), """
        <Routes>
          <Route path="/" element={<HomePage />} />
          <Route path="/pricing" element={<PricingPage />} />
        </Routes>
        """);
        var pricingFile = Path.Combine(srcDir, "pages", "PricingPage.tsx");
        Directory.CreateDirectory(Path.GetDirectoryName(pricingFile)!);
        File.WriteAllText(pricingFile, "export function PricingPage() { return null; }");

        var profile = ProjectFrameworkDetector.DetectProfile(_tempDir);

        Assert.AreEqual(ProjectFrameworkKind.React, profile.Framework);
        Assert.AreEqual("pnpm", profile.PackageManager);
        Assert.AreEqual("pnpm", profile.Command);
        Assert.AreEqual("run dev", profile.Arguments);

        var route = ProjectFrameworkDetector.ResolvePageRoute(_tempDir, profile, pricingFile);
        Assert.AreEqual("/pricing", route);
    }

    [TestMethod]
    public void DetectProfile_RecognizesSvelteKitWithYarnAndResolvesRoutes()
    {
        File.WriteAllText(Path.Combine(_tempDir, "yarn.lock"), "");
        File.WriteAllText(Path.Combine(_tempDir, "package.json"), """
        {
          "devDependencies": { "@sveltejs/kit": "^2.0.0", "svelte": "^5.0.0" },
          "scripts": { "dev": "vite dev" }
        }
        """);

        var pageFile = Path.Combine(_tempDir, "src", "routes", "dashboard", "billing", "+page.svelte");
        Directory.CreateDirectory(Path.GetDirectoryName(pageFile)!);
        File.WriteAllText(pageFile, "<h1>Billing</h1>");

        var profile = ProjectFrameworkDetector.DetectProfile(_tempDir);

        Assert.AreEqual(ProjectFrameworkKind.SvelteKit, profile.Framework);
        Assert.AreEqual("yarn", profile.PackageManager);
        Assert.AreEqual("/dashboard/billing", ProjectFrameworkDetector.ResolvePageRoute(_tempDir, profile, pageFile));
        Assert.Contains("/dashboard/billing", profile.DiscoveredRoutes);
    }

    [TestMethod]
    public void DetectProfile_RecognizesNextJsAppRouterWithRouteGroups()
    {
        File.WriteAllText(Path.Combine(_tempDir, "package.json"), """
        {
          "dependencies": { "next": "^15.0.0", "react": "^19.0.0" },
          "scripts": { "dev": "next dev" }
        }
        """);

        var pageFile = Path.Combine(_tempDir, "src", "app", "(marketing)", "features", "page.tsx");
        Directory.CreateDirectory(Path.GetDirectoryName(pageFile)!);
        File.WriteAllText(pageFile, "export default function Page() { return null; }");

        var profile = ProjectFrameworkDetector.DetectProfile(_tempDir);

        Assert.AreEqual(ProjectFrameworkKind.NextJs, profile.Framework);
        Assert.AreEqual("/features", ProjectFrameworkDetector.ResolvePageRoute(_tempDir, profile, pageFile));
    }

    [TestMethod]
    public void DetectProfile_RecognizesFlutterWebWithHotReload()
    {
        File.WriteAllText(Path.Combine(_tempDir, "pubspec.yaml"), """
        name: my_flutter_web_app
        dependencies:
          flutter:
            sdk: flutter
        """);

        var profile = ProjectFrameworkDetector.DetectProfile(_tempDir);

        Assert.AreEqual(ProjectFrameworkKind.FlutterWeb, profile.Framework);
        Assert.AreEqual("flutter", profile.Command);
        Assert.IsTrue(profile.SupportsHotReloadKey);
        Assert.Contains("web-server", profile.Arguments);
    }

    [TestMethod]
    public void DetectProfile_RecognizesLaravelAndResolvesBladeViewRoute()
    {
        File.WriteAllText(Path.Combine(_tempDir, "artisan"), "#!/usr/bin/env php");
        Directory.CreateDirectory(Path.Combine(_tempDir, "routes"));
        File.WriteAllText(Path.Combine(_tempDir, "routes", "web.php"), """
        <?php
        Route::view('/admin/users', 'admin.users');
        """);

        var bladePath = Path.Combine(_tempDir, "resources", "views", "admin", "users.blade.php");
        Directory.CreateDirectory(Path.GetDirectoryName(bladePath)!);
        File.WriteAllText(bladePath, "<h1>Users</h1>");

        var profile = ProjectFrameworkDetector.DetectProfile(_tempDir);

        Assert.AreEqual(ProjectFrameworkKind.Laravel, profile.Framework);
        Assert.AreEqual("/admin/users", ProjectFrameworkDetector.ResolvePageRoute(_tempDir, profile, bladePath));
    }

    [TestMethod]
    public async Task ProjectHttpServer_ServesStaticProjectAndLiveUnsavedBufferOverlay()
    {
        var indexPath = Path.Combine(_tempDir, "index.html");
        File.WriteAllText(indexPath, "<!DOCTYPE html><html><head></head><body><h1>On Disk</h1></body></html>");

        var subPage = Path.Combine(_tempDir, "pages", "about.html");
        Directory.CreateDirectory(Path.GetDirectoryName(subPage)!);
        File.WriteAllText(subPage, "<!DOCTYPE html><html><head></head><body><h1>About Page</h1></body></html>");

        string? inMemoryBuffer = "<!DOCTYPE html><html><head></head><body><h1>Live Unsaved Buffer</h1></body></html>";

        using var server = new ProjectHttpServer();
        server.OpenBufferResolver = path =>
            string.Equals(Path.GetFullPath(path), Path.GetFullPath(indexPath), StringComparison.OrdinalIgnoreCase)
                ? inMemoryBuffer
                : null;
        server.Start(_tempDir);

        Assert.IsTrue(server.IsRunning);
        Assert.IsGreaterThan(0, server.Port);

        using var http = new HttpClient();
        var rootHtml = await http.GetStringAsync($"{server.BaseUrl}/");
        Assert.Contains("Live Unsaved Buffer", rootHtml);
        Assert.Contains("recluse-live-reload", rootHtml);
        Assert.Contains("window.chrome.webview.postMessage", rootHtml);

        var aboutHtml = await http.GetStringAsync($"{server.BaseUrl}/pages/about.html");
        Assert.Contains("About Page", aboutHtml);

        // Live reload version tracking for CSS hot-swap
        server.NotifyChange(Path.Combine(_tempDir, "styles.css"));
        var versionJson = await http.GetStringAsync($"{server.BaseUrl}/__recluse_live_version");
        Assert.Contains("\"kind\":\"css\"", versionJson);

        // Path traversal guard
        var traversalResp = await http.GetAsync($"{server.BaseUrl}/../../Windows/win.ini");
        Assert.AreEqual(HttpStatusCode.NotFound, traversalResp.StatusCode);
    }

    [TestMethod]
    public void DevServerManager_BuiltInProfileStartsAndStopsCleanly()
    {
        File.WriteAllText(Path.Combine(_tempDir, "index.html"), "<html><body>Hi</body></html>");
        var profile = ProjectFrameworkDetector.DetectProfile(_tempDir);

        Assert.IsTrue(profile.UsesBuiltInHttpServer);

        using var manager = new DevServerManager();
        string? readyUrl = null;
        manager.ServerReady += url => readyUrl = url;

        manager.Start(profile);

        Assert.AreEqual(DevServerState.Running, manager.State);
        Assert.IsNotNull(readyUrl);
        Assert.StartsWith("http://127.0.0.1:", readyUrl);

        manager.Stop();
        Assert.AreEqual(DevServerState.Stopped, manager.State);
        Assert.IsNull(manager.ActiveBaseUrl);
    }

    [TestMethod]
    public void DevServerManager_StripAnsiRemovesTerminalEscapeCodes()
    {
        var raw = "\x1B[32m  VITE v6.0.0\x1B[39m  ready in \x1B[1m142 ms\x1B[22m\n  ➜  Local:   \x1B[36mhttp://localhost:\x1B[1m5173\x1B[22m/\x1B[39m";
        var clean = DevServerManager.StripAnsi(raw);

        Assert.Contains("VITE v6.0.0", clean);
        Assert.Contains("http://localhost:5173/", clean);
        Assert.DoesNotContain("\x1B[", clean);
    }
}
