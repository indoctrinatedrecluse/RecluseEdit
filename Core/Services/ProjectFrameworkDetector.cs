using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using RecluseEdit.Core.Models;

namespace RecluseEdit.Core.Services;

/// <summary>
/// Detects web frameworks, package managers, dev-server commands, and page-to-route mappings
/// so RecluseEdit can preview entire projects and navigate directly to the active file's route.
/// </summary>
public static class ProjectFrameworkDetector
{
    private static readonly string[] ProjectMarkers =
    [
        "angular.json",
        "package.json",
        "pubspec.yaml",
        "artisan",
        "composer.json",
        "Trunk.toml",
        "manage.py",
        "Gemfile",
        "go.mod"
    ];

    /// <summary>
    /// Resolves the best project root directory starting from an explicit workspace root
    /// or by walking upwards from the active document path.
    /// </summary>
    public static string? FindProjectRoot(string? workspaceRoot, string? activeFilePath)
    {
        if (!string.IsNullOrWhiteSpace(activeFilePath))
        {
            var dir = Directory.Exists(activeFilePath)
                ? Path.GetFullPath(activeFilePath)
                : Path.GetDirectoryName(Path.GetFullPath(activeFilePath));

            while (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                if (HasProjectMarker(dir))
                    return dir;

                if (!string.IsNullOrWhiteSpace(workspaceRoot) &&
                    string.Equals(Path.GetFullPath(dir), Path.GetFullPath(workspaceRoot), StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                dir = Path.GetDirectoryName(dir);
            }
        }

        if (!string.IsNullOrWhiteSpace(workspaceRoot) && Directory.Exists(workspaceRoot))
        {
            return Path.GetFullPath(workspaceRoot);
        }

        if (!string.IsNullOrWhiteSpace(activeFilePath))
        {
            return Path.GetDirectoryName(Path.GetFullPath(activeFilePath));
        }

        return null;
    }

    private static bool HasProjectMarker(string dir)
    {
        foreach (var marker in ProjectMarkers)
        {
            if (File.Exists(Path.Combine(dir, marker)))
                return true;
        }

        try
        {
            if (Directory.EnumerateFiles(dir, "*.csproj", SearchOption.TopDirectoryOnly).Any())
                return true;
        }
        catch
        {
            // Ignore directory enumeration failures
        }

        return false;
    }

    /// <summary>
    /// Inspects a project directory and constructs a framework preview profile.
    /// </summary>
    public static ProjectPreviewProfile DetectProfile(string projectRoot)
    {
        var fullRoot = Path.GetFullPath(projectRoot);
        var profile = new ProjectPreviewProfile
        {
            ProjectRoot = fullRoot
        };

        if (!Directory.Exists(fullRoot))
            return profile;

        // 1. Angular (angular.json)
        var angularJsonPath = Path.Combine(fullRoot, "angular.json");
        var packageJsonPath = Path.Combine(fullRoot, "package.json");
        if (File.Exists(angularJsonPath) || HasNpmPackage(packageJsonPath, "@angular/core"))
        {
            var pkgMgr = DetectNodePackageManager(fullRoot);
            profile.Framework = ProjectFrameworkKind.Angular;
            profile.DisplayName = "Angular";
            profile.Icon = "🅰️";
            profile.BadgeColor = "#DD0031";
            profile.DefaultPort = 4200;
            profile.PackageManager = pkgMgr;

            PopulateNodeScripts(packageJsonPath, pkgMgr, profile);
            var preferred = SelectPreferredScript(profile.AvailableScripts, ["start", "serve", "dev"]);
            if (preferred != null)
            {
                profile.Command = preferred.Command;
                profile.Arguments = preferred.Arguments;
            }
            else
            {
                profile.Command = "npx";
                profile.Arguments = "ng serve --port 4200";
            }

            profile.AvailableScripts.Add(new PreviewScriptOption
            {
                Name = "ng serve",
                Command = "npx",
                Arguments = "ng serve"
            });

            AddStaticFallbackOption(profile);
            profile.DiscoveredRoutes.AddRange(DiscoverRoutes(fullRoot, profile));
            return profile;
        }

        // 2. Node.js Frontend Frameworks (package.json)
        if (File.Exists(packageJsonPath))
        {
            var pkgMgr = DetectNodePackageManager(fullRoot);
            profile.PackageManager = pkgMgr;
            var deps = ReadPackageDependencies(packageJsonPath);

            if (deps.Contains("next"))
            {
                profile.Framework = ProjectFrameworkKind.NextJs;
                profile.DisplayName = "Next.js";
                profile.Icon = "▲";
                profile.BadgeColor = "#3B82F6";
                profile.DefaultPort = 3000;
            }
            else if (deps.Contains("nuxt") || deps.Contains("nuxt3"))
            {
                profile.Framework = ProjectFrameworkKind.Nuxt;
                profile.DisplayName = "Nuxt";
                profile.Icon = "💚";
                profile.BadgeColor = "#00DC82";
                profile.DefaultPort = 3000;
            }
            else if (deps.Contains("@sveltejs/kit") || deps.Contains("svelte"))
            {
                profile.Framework = ProjectFrameworkKind.SvelteKit;
                profile.DisplayName = deps.Contains("@sveltejs/kit") ? "SvelteKit" : "Svelte";
                profile.Icon = "🧡";
                profile.BadgeColor = "#FF3E00";
                profile.DefaultPort = 5173;
            }
            else if (deps.Contains("astro"))
            {
                profile.Framework = ProjectFrameworkKind.Astro;
                profile.DisplayName = "Astro";
                profile.Icon = "🚀";
                profile.BadgeColor = "#BC52EE";
                profile.DefaultPort = 4321;
            }
            else if (deps.Contains("@remix-run/react") || deps.Contains("react-router"))
            {
                profile.Framework = deps.Contains("@remix-run/react")
                    ? ProjectFrameworkKind.Remix
                    : ProjectFrameworkKind.React;
                profile.DisplayName = deps.Contains("@remix-run/react") ? "Remix" : (deps.Contains("vite") ? "React + Vite" : "React");
                profile.Icon = "⚛️";
                profile.BadgeColor = "#61DAFB";
                profile.DefaultPort = deps.Contains("vite") ? 5173 : 3000;
            }
            else if (deps.Contains("react"))
            {
                profile.Framework = ProjectFrameworkKind.React;
                profile.DisplayName = deps.Contains("vite") ? "React + Vite" : "React";
                profile.Icon = "⚛️";
                profile.BadgeColor = "#61DAFB";
                profile.DefaultPort = deps.Contains("vite") ? 5173 : 3000;
            }
            else if (deps.Contains("vue"))
            {
                profile.Framework = ProjectFrameworkKind.Vue;
                profile.DisplayName = deps.Contains("vite") ? "Vue + Vite" : "Vue";
                profile.Icon = "💚";
                profile.BadgeColor = "#42B883";
                profile.DefaultPort = 5173;
            }
            else if (deps.Contains("vite"))
            {
                profile.Framework = ProjectFrameworkKind.Vite;
                profile.DisplayName = "Vite";
                profile.Icon = "⚡";
                profile.BadgeColor = "#646CFF";
                profile.DefaultPort = 5173;
            }
            else
            {
                profile.Framework = ProjectFrameworkKind.Custom;
                profile.DisplayName = "Node.js Web";
                profile.Icon = "🟩";
                profile.BadgeColor = "#339933";
                profile.DefaultPort = 3000;
            }

            PopulateNodeScripts(packageJsonPath, pkgMgr, profile);
            var preferred = SelectPreferredScript(profile.AvailableScripts, ["dev", "start", "serve", "preview"]);
            if (preferred != null)
            {
                profile.Command = preferred.Command;
                profile.Arguments = preferred.Arguments;
                AddStaticFallbackOption(profile);
            }
            else
            {
                profile.UsesBuiltInHttpServer = true;
                profile.DefaultPort = 5500;
                profile.AvailableScripts.Add(new PreviewScriptOption
                {
                    Name = "Built-in Live Server",
                    Command = "built-in",
                    Arguments = ""
                });
            }

            profile.DiscoveredRoutes.AddRange(DiscoverRoutes(fullRoot, profile));
            return profile;
        }

        // 3. Flutter Web (pubspec.yaml)
        var pubspecPath = Path.Combine(fullRoot, "pubspec.yaml");
        if (File.Exists(pubspecPath))
        {
            var pubspec = SafeReadText(pubspecPath);
            if (pubspec.Contains("flutter", StringComparison.OrdinalIgnoreCase))
            {
                profile.Framework = ProjectFrameworkKind.FlutterWeb;
                profile.DisplayName = "Flutter Web";
                profile.Icon = "🦋";
                profile.BadgeColor = "#02569B";
                profile.PackageManager = "flutter";
                profile.DefaultPort = 8080;
                profile.Command = "flutter";
                profile.Arguments = "run -d web-server --web-hostname 127.0.0.1 --web-port {PORT}";
                profile.SupportsHotReloadKey = true;
                profile.HotReloadKey = "r";
                profile.AvailableScripts.Add(new PreviewScriptOption
                {
                    Name = "flutter run (web-server)",
                    Command = "flutter",
                    Arguments = "run -d web-server --web-hostname 127.0.0.1 --web-port {PORT}"
                });
                profile.AvailableScripts.Add(new PreviewScriptOption
                {
                    Name = "flutter run (chrome)",
                    Command = "flutter",
                    Arguments = "run -d chrome"
                });
                profile.DiscoveredRoutes.AddRange(DiscoverRoutes(fullRoot, profile));
                return profile;
            }
        }

        // 4. Laravel / PHP
        if (File.Exists(Path.Combine(fullRoot, "artisan")))
        {
            profile.Framework = ProjectFrameworkKind.Laravel;
            profile.DisplayName = "Laravel";
            profile.Icon = "🔺";
            profile.BadgeColor = "#FF2D20";
            profile.PackageManager = "php";
            profile.DefaultPort = 8000;
            profile.Command = "php";
            profile.Arguments = "artisan serve --host=127.0.0.1 --port={PORT}";
            profile.AvailableScripts.Add(new PreviewScriptOption
            {
                Name = "php artisan serve",
                Command = "php",
                Arguments = "artisan serve --host=127.0.0.1 --port={PORT}"
            });
            profile.DiscoveredRoutes.AddRange(DiscoverRoutes(fullRoot, profile));
            return profile;
        }

        if (File.Exists(Path.Combine(fullRoot, "composer.json")) ||
            Directory.EnumerateFiles(fullRoot, "*.php", SearchOption.TopDirectoryOnly).Any())
        {
            profile.Framework = ProjectFrameworkKind.Php;
            profile.DisplayName = "PHP Built-in Server";
            profile.Icon = "🐘";
            profile.BadgeColor = "#777BB4";
            profile.PackageManager = "php";
            profile.DefaultPort = 8000;
            profile.Command = "php";
            var docRoot = Directory.Exists(Path.Combine(fullRoot, "public")) ? "public" : ".";
            profile.Arguments = $"-S 127.0.0.1:{{PORT}} -t \"{docRoot}\"";
            profile.AvailableScripts.Add(new PreviewScriptOption
            {
                Name = "php -S",
                Command = "php",
                Arguments = profile.Arguments
            });
            profile.DiscoveredRoutes.AddRange(DiscoverRoutes(fullRoot, profile));
            return profile;
        }

        // 5. .NET Web / Blazor (*.csproj)
        var csproj = Directory.EnumerateFiles(fullRoot, "*.csproj", SearchOption.TopDirectoryOnly).FirstOrDefault();
        if (csproj != null)
        {
            var csprojText = SafeReadText(csproj);
            if (csprojText.Contains("Microsoft.NET.Sdk.Web", StringComparison.OrdinalIgnoreCase) ||
                csprojText.Contains("Microsoft.NET.Sdk.BlazorWebAssembly", StringComparison.OrdinalIgnoreCase))
            {
                profile.Framework = ProjectFrameworkKind.DotNetWeb;
                profile.DisplayName = csprojText.Contains("Blazor", StringComparison.OrdinalIgnoreCase) ? "Blazor Web" : "ASP.NET Core";
                profile.Icon = "🟣";
                profile.BadgeColor = "#512BD4";
                profile.PackageManager = "dotnet";
                profile.DefaultPort = 5000;
                profile.Command = "dotnet";
                profile.Arguments = "watch run --urls http://127.0.0.1:{PORT}";
                profile.AvailableScripts.Add(new PreviewScriptOption
                {
                    Name = "dotnet watch run",
                    Command = "dotnet",
                    Arguments = "watch run --urls http://127.0.0.1:{PORT}"
                });
                profile.AvailableScripts.Add(new PreviewScriptOption
                {
                    Name = "dotnet run",
                    Command = "dotnet",
                    Arguments = "run --urls http://127.0.0.1:{PORT}"
                });
                profile.DiscoveredRoutes.AddRange(DiscoverRoutes(fullRoot, profile));
                return profile;
            }
        }

        // 6. Python Web (Django / FastAPI / Flask / Streamlit)
        if (File.Exists(Path.Combine(fullRoot, "manage.py")))
        {
            profile.Framework = ProjectFrameworkKind.Django;
            profile.DisplayName = "Django";
            profile.Icon = "🐍";
            profile.BadgeColor = "#092E20";
            profile.PackageManager = "python";
            profile.DefaultPort = 8000;
            profile.Command = "python";
            profile.Arguments = "manage.py runserver 127.0.0.1:{PORT}";
            profile.AvailableScripts.Add(new PreviewScriptOption
            {
                Name = "manage.py runserver",
                Command = "python",
                Arguments = profile.Arguments
            });
            return profile;
        }

        var mainPy = Directory.EnumerateFiles(fullRoot, "*.py", SearchOption.TopDirectoryOnly)
            .FirstOrDefault(f => Path.GetFileName(f) is "app.py" or "main.py" or "server.py");
        if (mainPy != null)
        {
            var pyText = SafeReadText(mainPy);
            var pyFile = Path.GetFileName(mainPy);
            var modName = Path.GetFileNameWithoutExtension(mainPy);

            if (pyText.Contains("streamlit", StringComparison.OrdinalIgnoreCase))
            {
                profile.Framework = ProjectFrameworkKind.Streamlit;
                profile.DisplayName = "Streamlit";
                profile.Icon = "🎈";
                profile.BadgeColor = "#FF4B4B";
                profile.PackageManager = "python";
                profile.DefaultPort = 8501;
                profile.Command = "streamlit";
                profile.Arguments = $"run \"{pyFile}\" --server.port {{PORT}} --server.headless true";
                profile.AvailableScripts.Add(new PreviewScriptOption { Name = "streamlit run", Command = "streamlit", Arguments = profile.Arguments });
                return profile;
            }
            if (pyText.Contains("FastAPI", StringComparison.OrdinalIgnoreCase))
            {
                profile.Framework = ProjectFrameworkKind.FastApi;
                profile.DisplayName = "FastAPI";
                profile.Icon = "⚡";
                profile.BadgeColor = "#009688";
                profile.PackageManager = "python";
                profile.DefaultPort = 8000;
                profile.Command = "uvicorn";
                profile.Arguments = $"{modName}:app --reload --host 127.0.0.1 --port {{PORT}}";
                profile.AvailableScripts.Add(new PreviewScriptOption { Name = "uvicorn --reload", Command = "uvicorn", Arguments = profile.Arguments });
                return profile;
            }
            if (pyText.Contains("Flask", StringComparison.OrdinalIgnoreCase))
            {
                profile.Framework = ProjectFrameworkKind.Flask;
                profile.DisplayName = "Flask";
                profile.Icon = "🧪";
                profile.BadgeColor = "#3776AB";
                profile.PackageManager = "python";
                profile.DefaultPort = 5000;
                profile.Command = "flask";
                profile.Arguments = $"--app \"{pyFile}\" run --debug --port {{PORT}}";
                profile.AvailableScripts.Add(new PreviewScriptOption { Name = "flask run --debug", Command = "flask", Arguments = profile.Arguments });
                return profile;
            }
        }

        // 7. Ruby on Rails
        if (File.Exists(Path.Combine(fullRoot, "Gemfile")) && File.Exists(Path.Combine(fullRoot, "bin", "rails")))
        {
            profile.Framework = ProjectFrameworkKind.Rails;
            profile.DisplayName = "Ruby on Rails";
            profile.Icon = "💎";
            profile.BadgeColor = "#CC0000";
            profile.PackageManager = "bundle";
            profile.DefaultPort = 3000;
            profile.Command = "bundle";
            profile.Arguments = "exec rails server -p {PORT}";
            profile.AvailableScripts.Add(new PreviewScriptOption { Name = "rails server", Command = "bundle", Arguments = profile.Arguments });
            return profile;
        }

        // 8. Rust Trunk (Yew/Leptos/Dioxus WASM)
        if (File.Exists(Path.Combine(fullRoot, "Trunk.toml")))
        {
            profile.Framework = ProjectFrameworkKind.RustTrunk;
            profile.DisplayName = "Rust Trunk";
            profile.Icon = "🦀";
            profile.BadgeColor = "#DEA584";
            profile.PackageManager = "trunk";
            profile.DefaultPort = 8080;
            profile.Command = "trunk";
            profile.Arguments = "serve --port {PORT}";
            profile.AvailableScripts.Add(new PreviewScriptOption { Name = "trunk serve", Command = "trunk", Arguments = profile.Arguments });
            return profile;
        }

        // 9. Go Web
        if (File.Exists(Path.Combine(fullRoot, "go.mod")) && File.Exists(Path.Combine(fullRoot, "main.go")))
        {
            var goMain = SafeReadText(Path.Combine(fullRoot, "main.go"));
            if (goMain.Contains("net/http", StringComparison.OrdinalIgnoreCase) ||
                goMain.Contains("gin.", StringComparison.OrdinalIgnoreCase) ||
                goMain.Contains("fiber.", StringComparison.OrdinalIgnoreCase) ||
                goMain.Contains("echo.", StringComparison.OrdinalIgnoreCase))
            {
                profile.Framework = ProjectFrameworkKind.GoWeb;
                profile.DisplayName = "Go Web Server";
                profile.Icon = "🐹";
                profile.BadgeColor = "#00ADD8";
                profile.PackageManager = "go";
                profile.DefaultPort = 8080;
                profile.Command = "go";
                profile.Arguments = "run .";
                profile.AvailableScripts.Add(new PreviewScriptOption { Name = "go run .", Command = "go", Arguments = "run ." });
                AddStaticFallbackOption(profile);
                return profile;
            }
        }

        // 10. Default: Built-in Static Web Live Server
        profile.Framework = ProjectFrameworkKind.StaticWeb;
        profile.DisplayName = "Static Live Server";
        profile.Icon = "🌐";
        profile.BadgeColor = "#007ACC";
        profile.PackageManager = "built-in";
        profile.DefaultPort = 5500;
        profile.UsesBuiltInHttpServer = true;
        profile.AvailableScripts.Add(new PreviewScriptOption
        {
            Name = "Built-in Live Server",
            Command = "built-in",
            Arguments = ""
        });
        profile.DiscoveredRoutes.AddRange(DiscoverRoutes(fullRoot, profile));
        return profile;
    }

    /// <summary>
    /// Resolves the live URL route corresponding to an open source file inside the project.
    /// For instance:
    /// - Static: `pages/about.html` -> `/pages/about.html`
    /// - Next.js App Router: `app/dashboard/settings/page.tsx` -> `/dashboard/settings`
    /// - SvelteKit: `src/routes/pricing/+page.svelte` -> `/pricing`
    /// - Astro: `src/pages/blog.astro` -> `/blog`
    /// - Angular: matches component selector/name against `*.routes.ts`
    /// - Laravel: matches `resources/views/home.blade.php` against `routes/web.php`
    /// </summary>
    public static string ResolvePageRoute(string projectRoot, ProjectPreviewProfile profile, string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || string.IsNullOrWhiteSpace(projectRoot))
            return "/";

        string fullRoot;
        string fullFile;
        try
        {
            fullRoot = Path.GetFullPath(projectRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            fullFile = Path.GetFullPath(filePath);
        }
        catch
        {
            return "/";
        }

        if (!fullFile.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
            return "/";

        var rel = Path.GetRelativePath(fullRoot, fullFile).Replace('\\', '/');
        var lowerRel = rel.ToLowerInvariant();
        var ext = Path.GetExtension(lowerRel);

        switch (profile.Framework)
        {
            case ProjectFrameworkKind.NextJs:
                // App Router: app/.../page.tsx or src/app/.../page.tsx
                var appPrefix = lowerRel.StartsWith("src/app/") ? "src/app/" : (lowerRel.StartsWith("app/") ? "app/" : null);
                if (appPrefix != null && Regex.IsMatch(Path.GetFileName(lowerRel), @"^page\.(tsx|jsx|ts|js)$"))
                {
                    var inner = rel.Substring(appPrefix.Length);
                    var dir = Path.GetDirectoryName(inner)?.Replace('\\', '/') ?? "";
                    return NormalizeRouteSegments(dir, ignoreRouteGroups: true);
                }

                // Pages Router: pages/... or src/pages/...
                var pagesPrefix = lowerRel.StartsWith("src/pages/") ? "src/pages/" : (lowerRel.StartsWith("pages/") ? "pages/" : null);
                if (pagesPrefix != null && ext is ".tsx" or ".jsx" or ".ts" or ".js" or ".mdx")
                {
                    var inner = rel.Substring(pagesPrefix.Length);
                    inner = StripExtension(inner);
                    if (inner.EndsWith("/index", StringComparison.OrdinalIgnoreCase) || inner.Equals("index", StringComparison.OrdinalIgnoreCase))
                        inner = inner.Length > 5 ? inner[..^6] : "";
                    return NormalizeRouteSegments(inner, ignoreRouteGroups: false);
                }
                break;

            case ProjectFrameworkKind.SvelteKit:
                if (lowerRel.StartsWith("src/routes/"))
                {
                    var inner = rel.Substring("src/routes/".Length);
                    if (Regex.IsMatch(Path.GetFileName(lowerRel), @"^\+page\.(svelte|ts|js)$"))
                    {
                        var dir = Path.GetDirectoryName(inner)?.Replace('\\', '/') ?? "";
                        return NormalizeRouteSegments(dir, ignoreRouteGroups: true);
                    }
                }
                break;

            case ProjectFrameworkKind.Astro:
                if (lowerRel.StartsWith("src/pages/"))
                {
                    var inner = StripExtension(rel.Substring("src/pages/".Length));
                    if (inner.EndsWith("/index", StringComparison.OrdinalIgnoreCase) || inner.Equals("index", StringComparison.OrdinalIgnoreCase))
                        inner = inner.Length > 5 ? inner[..^6] : "";
                    return NormalizeRouteSegments(inner, ignoreRouteGroups: false);
                }
                break;

            case ProjectFrameworkKind.Nuxt:
                var nuxtPrefix = lowerRel.StartsWith("app/pages/") ? "app/pages/" : (lowerRel.StartsWith("pages/") ? "pages/" : null);
                if (nuxtPrefix != null && ext == ".vue")
                {
                    var inner = StripExtension(rel.Substring(nuxtPrefix.Length));
                    if (inner.EndsWith("/index", StringComparison.OrdinalIgnoreCase) || inner.Equals("index", StringComparison.OrdinalIgnoreCase))
                        inner = inner.Length > 5 ? inner[..^6] : "";
                    return NormalizeRouteSegments(inner, ignoreRouteGroups: false);
                }
                break;

            case ProjectFrameworkKind.Angular:
                var angularRoute = ResolveAngularRoute(fullRoot, fullFile);
                if (!string.IsNullOrEmpty(angularRoute))
                    return angularRoute;
                break;

            case ProjectFrameworkKind.React:
            case ProjectFrameworkKind.Vue:
            case ProjectFrameworkKind.Vite:
            case ProjectFrameworkKind.Remix:
                var spaRoute = ResolveSpaComponentRoute(fullRoot, fullFile);
                if (!string.IsNullOrEmpty(spaRoute))
                    return spaRoute;
                if (lowerRel.Contains("/routes/") || lowerRel.Contains("/pages/"))
                {
                    var match = Regex.Match(rel, @"(?:^|/)(?:routes|pages)/(.+)$", RegexOptions.IgnoreCase);
                    if (match.Success)
                    {
                        var inner = StripExtension(match.Groups[1].Value);
                        if (inner.EndsWith("/index", StringComparison.OrdinalIgnoreCase) || inner.Equals("index", StringComparison.OrdinalIgnoreCase))
                            inner = inner.Length > 5 ? inner[..^6] : "";
                        return NormalizeRouteSegments(inner, ignoreRouteGroups: false);
                    }
                }
                break;

            case ProjectFrameworkKind.Laravel:
                if (lowerRel.StartsWith("resources/views/") && lowerRel.EndsWith(".blade.php"))
                {
                    var viewName = rel.Substring("resources/views/".Length);
                    viewName = viewName[..^".blade.php".Length].Replace('/', '.');
                    var webPhp = Path.Combine(fullRoot, "routes", "web.php");
                    if (File.Exists(webPhp))
                    {
                        var content = SafeReadText(webPhp);
                        var m = Regex.Match(content, @"Route::(?:get|view)\s*\(\s*['""]([^'""]+)['""][^;]*?['""]" + Regex.Escape(viewName) + @"['""]", RegexOptions.Singleline);
                        if (m.Success)
                        {
                            var r = m.Groups[1].Value;
                            return r.StartsWith('/') ? r : "/" + r;
                        }
                    }
                }
                break;

            case ProjectFrameworkKind.Php:
                if (ext is ".php" or ".html" or ".htm")
                {
                    var phpRel = rel.StartsWith("public/", StringComparison.OrdinalIgnoreCase)
                        ? rel.Substring("public/".Length)
                        : rel;
                    if (phpRel.Equals("index.php", StringComparison.OrdinalIgnoreCase) || phpRel.Equals("index.html", StringComparison.OrdinalIgnoreCase))
                        return "/";
                    return "/" + phpRel.TrimStart('/');
                }
                break;

            case ProjectFrameworkKind.StaticWeb:
                if (ext is ".html" or ".htm" or ".xhtml" or ".svg")
                {
                    return "/" + rel.TrimStart('/');
                }
                // Check if project has root index.html when editing CSS/JS
                if (File.Exists(Path.Combine(fullRoot, "index.html")))
                {
                    return "/index.html";
                }
                break;
        }

        // Generic HTML page inside any project public/static directory
        if (lowerRel.StartsWith("public/") && ext is ".html" or ".htm")
        {
            return "/" + rel.Substring("public/".Length).TrimStart('/');
        }
        if (ext is ".html" or ".htm" && profile.UsesBuiltInHttpServer)
        {
            return "/" + rel.TrimStart('/');
        }

        return "/";
    }

    /// <summary>
    /// Scans the project directory for known navigable routes so the browser omnibox dropdown can list them.
    /// </summary>
    public static List<string> DiscoverRoutes(string projectRoot, ProjectPreviewProfile profile)
    {
        var routes = new SortedSet<string>(StringComparer.OrdinalIgnoreCase) { "/" };

        try
        {
            if (profile.Framework == ProjectFrameworkKind.StaticWeb || profile.UsesBuiltInHttpServer)
            {
                foreach (var html in Directory.EnumerateFiles(projectRoot, "*.html", SearchOption.AllDirectories)
                             .Where(p => !IsIgnoredFolder(p))
                             .Take(30))
                {
                    var rel = "/" + Path.GetRelativePath(projectRoot, html).Replace('\\', '/').TrimStart('/');
                    routes.Add(rel);
                }
            }
            else if (profile.Framework == ProjectFrameworkKind.SvelteKit && Directory.Exists(Path.Combine(projectRoot, "src", "routes")))
            {
                foreach (var page in Directory.EnumerateFiles(Path.Combine(projectRoot, "src", "routes"), "+page.*", SearchOption.AllDirectories).Take(30))
                {
                    routes.Add(ResolvePageRoute(projectRoot, profile, page));
                }
            }
            else if (profile.Framework == ProjectFrameworkKind.NextJs)
            {
                foreach (var folder in new[] { "src/app", "app", "src/pages", "pages" })
                {
                    var dir = Path.Combine(projectRoot, folder.Replace('/', Path.DirectorySeparatorChar));
                    if (!Directory.Exists(dir)) continue;
                    foreach (var f in Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories).Take(40))
                    {
                        var r = ResolvePageRoute(projectRoot, profile, f);
                        routes.Add(r);
                    }
                }
            }
            else if (profile.Framework is ProjectFrameworkKind.Astro or ProjectFrameworkKind.Nuxt)
            {
                foreach (var folder in new[] { "src/pages", "app/pages", "pages" })
                {
                    var dir = Path.Combine(projectRoot, folder.Replace('/', Path.DirectorySeparatorChar));
                    if (!Directory.Exists(dir)) continue;
                    foreach (var f in Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories).Take(40))
                    {
                        routes.Add(ResolvePageRoute(projectRoot, profile, f));
                    }
                }
            }
            else if (profile.Framework == ProjectFrameworkKind.Angular)
            {
                var srcDir = Path.Combine(projectRoot, "src");
                if (Directory.Exists(srcDir))
                {
                    foreach (var routeFile in Directory.EnumerateFiles(srcDir, "*route*.ts", SearchOption.AllDirectories).Take(10))
                    {
                        var txt = SafeReadText(routeFile);
                        foreach (Match m in Regex.Matches(txt, @"path\s*:\s*['""]([^'""*]*)['""]"))
                        {
                            var p = m.Groups[1].Value.Trim();
                            if (!p.Contains(':'))
                                routes.Add(string.IsNullOrEmpty(p) ? "/" : "/" + p.TrimStart('/'));
                        }
                    }
                }
            }
        }
        catch
        {
            // Ignore route discovery enumeration errors
        }

        return [.. routes];
    }

    private static string? ResolveAngularRoute(string projectRoot, string fullFile)
    {
        var srcDir = Path.Combine(projectRoot, "src");
        if (!Directory.Exists(srcDir)) return null;

        var baseName = Path.GetFileNameWithoutExtension(fullFile);
        // Handle e.g. about.component.html -> AboutComponent
        if (baseName.EndsWith(".component", StringComparison.OrdinalIgnoreCase))
            baseName = baseName[..^".component".Length];

        var normalizedTarget = baseName.Replace("-", "").Replace(".", "");
        try
        {
            foreach (var routeFile in Directory.EnumerateFiles(srcDir, "*route*.ts", SearchOption.AllDirectories).Take(10))
            {
                var content = SafeReadText(routeFile);
                var matches = Regex.Matches(content, @"path\s*:\s*['""]([^'""]*)['""][^}]*?(?:component|loadComponent)\s*:[^}\n]*?(\w+)", RegexOptions.Singleline);
                foreach (Match m in matches)
                {
                    var routePath = m.Groups[1].Value;
                    var compName = m.Groups[2].Value.Replace("Component", "", StringComparison.OrdinalIgnoreCase);
                    if (string.Equals(compName, normalizedTarget, StringComparison.OrdinalIgnoreCase))
                    {
                        return string.IsNullOrEmpty(routePath) ? "/" : "/" + routePath.TrimStart('/');
                    }
                }
            }
        }
        catch
        {
            // Ignore parse errors
        }
        return null;
    }

    private static string? ResolveSpaComponentRoute(string projectRoot, string fullFile)
    {
        var srcDir = Path.Combine(projectRoot, "src");
        if (!Directory.Exists(srcDir)) return null;

        var compName = Path.GetFileNameWithoutExtension(fullFile);
        if (string.IsNullOrEmpty(compName)) return null;

        try
        {
            var candidates = Directory.EnumerateFiles(srcDir, "*.*", SearchOption.AllDirectories)
                .Where(f => Path.GetFileName(f) is "App.tsx" or "App.jsx" or "router.ts" or "router.js" or "routes.tsx" or "routes.ts" or "index.ts" or "index.js")
                .Take(8);

            foreach (var file in candidates)
            {
                var txt = SafeReadText(file);
                // React Router JSX: <Route path="/about" element={<About ... />} />
                var mJsx = Regex.Match(txt, @"path\s*=\s*['""]([^'""]+)['""][^>\n]*?" + Regex.Escape(compName) + @"\b");
                if (mJsx.Success)
                    return mJsx.Groups[1].Value.StartsWith('/') ? mJsx.Groups[1].Value : "/" + mJsx.Groups[1].Value;

                // Object route config: { path: '/about', component: About }
                var mObj = Regex.Match(txt, @"path\s*:\s*['""]([^'""]+)['""][^}]*?" + Regex.Escape(compName) + @"\b", RegexOptions.Singleline);
                if (mObj.Success)
                    return mObj.Groups[1].Value.StartsWith('/') ? mObj.Groups[1].Value : "/" + mObj.Groups[1].Value;
            }
        }
        catch
        {
            // Ignore
        }
        return null;
    }

    private static string NormalizeRouteSegments(string path, bool ignoreRouteGroups)
    {
        if (string.IsNullOrWhiteSpace(path)) return "/";

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Where(s => !ignoreRouteGroups || !(s.StartsWith('(') && s.EndsWith(')')))
            .Where(s => !(s.StartsWith('[') && s.EndsWith(']'))) // skip dynamic parameters when navigating directly
            .ToArray();

        return segments.Length == 0 ? "/" : "/" + string.Join('/', segments);
    }

    private static string StripExtension(string path)
    {
        var idx = path.LastIndexOf('.');
        var slashIdx = path.LastIndexOf('/');
        return idx > slashIdx ? path[..idx] : path;
    }

    private static bool IsIgnoredFolder(string path)
    {
        return path.Contains("\\node_modules\\", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/node_modules/", StringComparison.OrdinalIgnoreCase)
            || path.Contains("\\.git\\", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/.git/", StringComparison.OrdinalIgnoreCase)
            || path.Contains("\\dist\\", StringComparison.OrdinalIgnoreCase)
            || path.Contains("\\build\\", StringComparison.OrdinalIgnoreCase)
            || path.Contains("\\.next\\", StringComparison.OrdinalIgnoreCase);
    }

    private static string DetectNodePackageManager(string projectRoot)
    {
        if (File.Exists(Path.Combine(projectRoot, "bun.lockb")) || File.Exists(Path.Combine(projectRoot, "bun.lock")))
            return "bun";
        if (File.Exists(Path.Combine(projectRoot, "pnpm-lock.yaml")))
            return "pnpm";
        if (File.Exists(Path.Combine(projectRoot, "yarn.lock")))
            return "yarn";
        return "npm";
    }

    private static void PopulateNodeScripts(string packageJsonPath, string pkgMgr, ProjectPreviewProfile profile)
    {
        if (!File.Exists(packageJsonPath)) return;
        try
        {
            using var doc = JsonDocument.Parse(SafeReadText(packageJsonPath));
            if (doc.RootElement.TryGetProperty("scripts", out var scriptsEl) && scriptsEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in scriptsEl.EnumerateObject())
                {
                    var name = prop.Name;
                    var cmdArgs = pkgMgr switch
                    {
                        "yarn" => name,
                        "pnpm" => $"run {name}",
                        "bun" => $"run {name}",
                        _ => name == "start" ? "start" : $"run {name}"
                    };

                    profile.AvailableScripts.Add(new PreviewScriptOption
                    {
                        Name = $"{pkgMgr} {(name == "start" && pkgMgr == "npm" ? "start" : $"run {name}")}",
                        Command = pkgMgr,
                        Arguments = cmdArgs
                    });
                }
            }
        }
        catch
        {
            // Ignore invalid package.json
        }
    }

    private static PreviewScriptOption? SelectPreferredScript(List<PreviewScriptOption> scripts, string[] priority)
    {
        foreach (var p in priority)
        {
            var found = scripts.FirstOrDefault(s =>
                s.Name.EndsWith($" {p}", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s.Name, p, StringComparison.OrdinalIgnoreCase));
            if (found != null) return found;
        }
        return scripts.FirstOrDefault();
    }

    private static void AddStaticFallbackOption(ProjectPreviewProfile profile)
    {
        profile.AvailableScripts.Add(new PreviewScriptOption
        {
            Name = "Built-in Static Server",
            Command = "built-in",
            Arguments = ""
        });
    }

    private static bool HasNpmPackage(string packageJsonPath, string packageName)
    {
        return ReadPackageDependencies(packageJsonPath).Contains(packageName);
    }

    private static HashSet<string> ReadPackageDependencies(string packageJsonPath)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(packageJsonPath)) return result;

        try
        {
            using var doc = JsonDocument.Parse(SafeReadText(packageJsonPath));
            foreach (var section in new[] { "dependencies", "devDependencies", "peerDependencies" })
            {
                if (doc.RootElement.TryGetProperty(section, out var obj) && obj.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in obj.EnumerateObject())
                    {
                        result.Add(prop.Name);
                    }
                }
            }
        }
        catch
        {
            // Ignore malformed JSON
        }

        return result;
    }

    private static string SafeReadText(string path)
    {
        try { return File.ReadAllText(path); } catch { return string.Empty; }
    }
}
