using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using RecluseEdit.Core.Models;

namespace RecluseEdit.Core.Services;

/// <summary>
/// Service responsible for checking, verifying, downloading, and applying updates from GitHub Releases.
/// </summary>
public class UpdateService
{
    private const string DefaultRepoOwner = "indoctrinatedrecluse";
    private const string DefaultRepoName = "RecluseEdit";
    private static readonly TimeSpan BackgroundCheckThrottle = TimeSpan.FromHours(12);

    private readonly HttpClient _httpClient;
    private readonly string _repoOwner;
    private readonly string _repoName;
    private readonly string _cacheFilePath;
    private readonly string _currentVersion;

    public UpdateService(
        string repoOwner = DefaultRepoOwner,
        string repoName = DefaultRepoName,
        string? currentVersionOverride = null,
        HttpClient? httpClient = null)
    {
        _repoOwner = repoOwner;
        _repoName = repoName;
        _currentVersion = currentVersionOverride ??
                          Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ??
                          "6.3.0";

        _httpClient = httpClient ?? new HttpClient();
        if (!_httpClient.DefaultRequestHeaders.Contains("User-Agent"))
        {
            _httpClient.DefaultRequestHeaders.Add("User-Agent", $"RecluseEdit-Updater/{_currentVersion}");
        }

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var dir = Path.Combine(appData, "RecluseEdit");
        _cacheFilePath = Path.Combine(dir, "update_cache.json");
    }

    public string CurrentVersion => _currentVersion;

    /// <summary>
    /// Checks for updates against the GitHub Releases API.
    /// If isManual is false, checks the local cache (validating against the active app version) to avoid API rate limits.
    /// </summary>
    public async Task<UpdateCheckResult> CheckForUpdatesAsync(bool isManual = false, CancellationToken ct = default)
    {
        try
        {
            // 1. Throttling check for background automated calls (invalidate if app version changed since cache write)
            if (!isManual)
            {
                var cached = LoadCachedResult();
                if (cached != null &&
                    cached.Result.IsSuccess &&
                    DateTime.UtcNow - cached.LastCheckedUtc < BackgroundCheckThrottle &&
                    string.Equals(NormalizeVersionString(cached.Result.CurrentVersion), NormalizeVersionString(_currentVersion), StringComparison.OrdinalIgnoreCase))
                {
                    if (!cached.Result.IsUpdateAvailable || IsNewerVersion(_currentVersion, cached.Result.LatestVersion))
                    {
                        return cached.Result;
                    }
                }
            }

            var apiUrl = $"https://api.github.com/repos/{_repoOwner}/{_repoName}/releases/latest";
            using var response = await _httpClient.GetAsync(apiUrl, HttpCompletionOption.ResponseHeadersRead, ct);

            if (!response.IsSuccessStatusCode)
            {
                var err = $"GitHub API returned {(int)response.StatusCode} ({response.ReasonPhrase})";
                return UpdateCheckResult.Failed(_currentVersion, err);
            }

            var jsonString = await response.Content.ReadAsStringAsync(ct);
            var parsed = ParseGitHubReleaseJson(jsonString, _currentVersion);

            // Cache result
            SaveCachedResult(new CachedUpdateData
            {
                LastCheckedUtc = DateTime.UtcNow,
                Result = parsed
            });

            return parsed;
        }
        catch (OperationCanceledException)
        {
            return UpdateCheckResult.Failed(_currentVersion, "Update check was cancelled.");
        }
        catch (Exception ex)
        {
            return UpdateCheckResult.Failed(_currentVersion, $"Failed to check for updates: {ex.Message}");
        }
    }

    /// <summary>
    /// Parses the JSON response from the GitHub Releases API.
    /// </summary>
    public static UpdateCheckResult ParseGitHubReleaseJson(string json, string currentVersion)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var tagName = root.TryGetProperty("tag_name", out var tagProp) ? tagProp.GetString() ?? "" : "";
            var title = root.TryGetProperty("name", out var nameProp) ? nameProp.GetString() ?? tagName : tagName;
            var body = root.TryGetProperty("body", out var bodyProp) ? bodyProp.GetString() ?? "" : "";
            var htmlUrl = root.TryGetProperty("html_url", out var htmlProp) ? htmlProp.GetString() ?? "" : "";

            DateTime? publishedAt = null;
            if (root.TryGetProperty("published_at", out var pubProp) && pubProp.TryGetDateTime(out var dt))
            {
                publishedAt = dt;
            }

            var latestVersion = NormalizeVersionString(tagName);
            var hasUpdate = IsNewerVersion(currentVersion, latestVersion);

            // Parse assets
            var assetsList = new List<UpdateAssetInfo>();
            if (root.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in assetsProp.EnumerateArray())
                {
                    var assetName = item.TryGetProperty("name", out var aName) ? aName.GetString() ?? "" : "";
                    var downloadUrl = item.TryGetProperty("browser_download_url", out var aUrl) ? aUrl.GetString() ?? "" : "";
                    var size = item.TryGetProperty("size", out var aSize) && aSize.TryGetInt64(out var s) ? s : 0;

                    string? digest = null;
                    if (item.TryGetProperty("digest", out var digestProp) && digestProp.ValueKind == JsonValueKind.String)
                    {
                        var rawDigest = digestProp.GetString();
                        if (!string.IsNullOrWhiteSpace(rawDigest) && rawDigest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                        {
                            digest = rawDigest["sha256:".Length..].Trim();
                        }
                    }

                    var assetType = DetermineAssetType(assetName);
                    assetsList.Add(new UpdateAssetInfo
                    {
                        Name = assetName,
                        DownloadUrl = downloadUrl,
                        SizeBytes = size,
                        AssetType = assetType,
                        Sha256Checksum = digest
                    });
                }
            }

            var matchingAsset = SelectMatchingAsset(assetsList);

            if (hasUpdate)
            {
                return UpdateCheckResult.SuccessUpdateAvailable(
                    currentVersion,
                    latestVersion,
                    title,
                    body,
                    publishedAt,
                    htmlUrl,
                    matchingAsset);
            }

            return UpdateCheckResult.SuccessUpToDate(currentVersion, latestVersion, htmlUrl);
        }
        catch (Exception ex)
        {
            return UpdateCheckResult.Failed(currentVersion, $"Unable to parse release information: {ex.Message}");
        }
    }

    /// <summary>
    /// Selects the best matching asset for Windows distribution.
    /// Matches zip pattern: RecluseEdit.*windows.*\.zip or *.zip with RecluseEdit.
    /// </summary>
    public static UpdateAssetInfo? SelectMatchingAsset(IEnumerable<UpdateAssetInfo> assets)
    {
        var list = assets.ToList();
        if (list.Count == 0) return null;

        // 1. Prefer Windows portable zip archive
        var zipAsset = list.FirstOrDefault(a =>
            a.AssetType == UpdateAssetType.ZipArchive &&
            (Regex.IsMatch(a.Name, @"^RecluseEdit.*windows.*\.zip$", RegexOptions.IgnoreCase) ||
             a.Name.Contains("windows", StringComparison.OrdinalIgnoreCase)));

        if (zipAsset != null) return zipAsset;

        // 2. Fallback to any RecluseEdit zip
        var anyZip = list.FirstOrDefault(a => a.AssetType == UpdateAssetType.ZipArchive);
        if (anyZip != null) return anyZip;

        // 3. Fallback to executable installer
        var exeAsset = list.FirstOrDefault(a => a.AssetType == UpdateAssetType.ExecutableInstaller);
        return exeAsset ?? list.FirstOrDefault();
    }

    /// <summary>
    /// Categorizes the asset type based on filename patterns.
    /// </summary>
    public static UpdateAssetType DetermineAssetType(string filename)
    {
        if (string.IsNullOrWhiteSpace(filename)) return UpdateAssetType.Unknown;

        if (filename.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            return UpdateAssetType.ZipArchive;
        }

        if (filename.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return UpdateAssetType.ExecutableInstaller;
        }

        return UpdateAssetType.Unknown;
    }

    /// <summary>
    /// Normalizes a version string (e.g. "v6.3.0" -> "6.3.0").
    /// </summary>
    public static string NormalizeVersionString(string version)
    {
        if (string.IsNullOrWhiteSpace(version)) return "0.0.0";
        var trimmed = version.Trim();
        if (trimmed.StartsWith("v", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[1..];
        }
        return trimmed;
    }

    /// <summary>
    /// Compares two version strings (supports Semantic Versioning components).
    /// Returns true if latest > current.
    /// </summary>
    public static bool IsNewerVersion(string currentVersion, string latestVersion)
    {
        var normCurrent = NormalizeVersionString(currentVersion);
        var normLatest = NormalizeVersionString(latestVersion);

        // Strip any prerelease tags for primary numeric comparison
        var cleanCurrent = normCurrent.Split('-')[0];
        var cleanLatest = normLatest.Split('-')[0];

        if (Version.TryParse(cleanCurrent, out var vCurrent) &&
            Version.TryParse(cleanLatest, out var vLatest))
        {
            if (vLatest > vCurrent) return true;
            if (vLatest < vCurrent) return false;

            // Same numeric version: if current has a prerelease (e.g. -beta) and latest does not, latest is newer
            if (normCurrent.Contains('-') && !normLatest.Contains('-'))
            {
                return true;
            }

            return false;
        }

        // Fallback to string comparison
        return string.Compare(normLatest, normCurrent, StringComparison.OrdinalIgnoreCase) > 0;
    }

    /// <summary>
    /// Downloads an update asset atomically with progress + speed reporting into a temporary directory,
    /// then verifies archive integrity and computes SHA-256 checksum.
    /// </summary>
    public async Task<string> DownloadUpdateAsync(
        UpdateAssetInfo asset,
        IProgress<UpdateProgressReport>? progress = null,
        CancellationToken ct = default)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "RecluseEdit_Update");
        if (!Directory.Exists(tempDir))
        {
            Directory.CreateDirectory(tempDir);
        }

        var safeFileName = Path.GetFileName(asset.Name);
        var destinationFile = Path.Combine(tempDir, safeFileName);
        var partialFile = destinationFile + ".partial";

        if (File.Exists(partialFile)) File.Delete(partialFile);

        var expectedSha256 = asset.Sha256Checksum;

        using var response = await _httpClient.GetAsync(asset.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        var totalBytes = response.Content.Headers.ContentLength ?? asset.SizeBytes;
        long totalBytesRead = 0;

        try
        {
            await using (var contentStream = await response.Content.ReadAsStreamAsync(ct))
            await using (var fileStream = new FileStream(partialFile, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                var buffer = new byte[81920];
                int bytesRead;
                var stopwatch = Stopwatch.StartNew();
                var lastReportMs = 0L;

                while ((bytesRead = await contentStream.ReadAsync(buffer, 0, buffer.Length, ct)) > 0)
                {
                    await fileStream.WriteAsync(buffer, 0, bytesRead, ct);
                    totalBytesRead += bytesRead;

                    var elapsedMs = stopwatch.ElapsedMilliseconds;
                    if (progress != null && (elapsedMs - lastReportMs >= 80 || (totalBytes > 0 && totalBytesRead >= totalBytes)))
                    {
                        lastReportMs = elapsedMs;
                        double seconds = Math.Max(0.05, stopwatch.Elapsed.TotalSeconds);
                        double bps = totalBytesRead / seconds;
                        string speedLabel = bps >= 1048576.0
                            ? $"{(bps / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture)} MB/s"
                            : $"{(bps / 1024.0).ToString("0", CultureInfo.InvariantCulture)} KB/s";

                        double percentage = totalBytes > 0 ? Math.Min(100.0, (double)totalBytesRead / totalBytes * 100.0) : 0.0;
                        double receivedMb = totalBytesRead / 1048576.0;
                        string statusMsg = totalBytes > 0
                            ? $"Downloading: {receivedMb.ToString("0.0", CultureInfo.InvariantCulture)} MB of {(totalBytes / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture)} MB ({speedLabel})"
                            : $"Downloading: {receivedMb.ToString("0.0", CultureInfo.InvariantCulture)} MB ({speedLabel})";

                        progress.Report(new UpdateProgressReport
                        {
                            BytesReceived = totalBytesRead,
                            TotalBytes = totalBytes,
                            Percentage = percentage,
                            BytesPerSecond = bps,
                            StatusMessage = statusMsg
                        });
                    }
                }
            }

            // Atomically move .partial to final filename
            if (File.Exists(destinationFile)) File.Delete(destinationFile);
            File.Move(partialFile, destinationFile);

            // Verify integrity & archive structure before returning
            var (isValid, sha256, verifyError) = VerifyPackageIntegrity(destinationFile, asset.AssetType, expectedSha256);
            if (!isValid)
            {
                try { File.Delete(destinationFile); } catch { }
                throw new InvalidDataException(verifyError ?? "Downloaded update package failed integrity verification.");
            }

            asset.Sha256Checksum = sha256;
            return destinationFile;
        }
        catch
        {
            try { if (File.Exists(partialFile)) File.Delete(partialFile); } catch { }
            throw;
        }
    }

    /// <summary>
    /// Verifies that a downloaded update package is non-empty, passes optional SHA-256 digest matching,
    /// and (for ZIP archives) opens cleanly and contains RecluseEdit.exe.
    /// </summary>
    public static (bool IsValid, string Sha256, string? ErrorMessage) VerifyPackageIntegrity(
        string filePath,
        UpdateAssetType assetType,
        string? expectedSha256 = null)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return (false, string.Empty, "Update package file does not exist.");

        var info = new FileInfo(filePath);
        if (info.Length == 0)
            return (false, string.Empty, "Update package file is empty.");

        string computedSha256;
        using (var fs = File.OpenRead(filePath))
        {
            var hash = SHA256.HashData(fs);
            computedSha256 = Convert.ToHexStringLower(hash);
        }

        if (!string.IsNullOrWhiteSpace(expectedSha256) &&
            !string.Equals(computedSha256, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return (false, computedSha256, $"SHA-256 checksum mismatch. Expected {expectedSha256}, got {computedSha256}.");
        }

        if (assetType == UpdateAssetType.ZipArchive)
        {
            try
            {
                using var zip = ZipFile.OpenRead(filePath);
                bool hasExe = zip.Entries.Any(e => e.Name.Equals("RecluseEdit.exe", StringComparison.OrdinalIgnoreCase));
                if (!hasExe)
                {
                    return (false, computedSha256, "Update archive does not contain RecluseEdit.exe.");
                }
            }
            catch (Exception ex)
            {
                return (false, computedSha256, $"Update archive is corrupted: {ex.Message}");
            }
        }

        return (true, computedSha256, null);
    }

    /// <summary>
    /// Applies the update and restarts the application.
    /// If zip: verifies & extracts files to staged folder and launches a detached PowerShell updater script that
    /// waits for the current process to exit, retries copying files on transient locks, cleans up temp staging, and relaunches the editor.
    /// If exe: launches the installer and exits.
    /// </summary>
    public void PrepareAndApplyUpdate(string downloadedFilePath, UpdateAssetInfo asset)
    {
        var (isValid, _, error) = VerifyPackageIntegrity(downloadedFilePath, asset.AssetType);
        if (!isValid)
        {
            throw new InvalidOperationException(error ?? "Update package verification failed.");
        }

        var currentProcess = Process.GetCurrentProcess();
        var currentPid = currentProcess.Id;
        var appDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\', '/');
        var mainExe = currentProcess.MainModule?.FileName ?? Path.Combine(appDir, "RecluseEdit.exe");

        if (asset.AssetType == UpdateAssetType.ExecutableInstaller)
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = downloadedFilePath,
                UseShellExecute = true
            });
            Application.Current.Dispatcher.Invoke(() => Application.Current.Shutdown());
            return;
        }

        var updateRoot = Path.Combine(Path.GetTempPath(), "RecluseEdit_Update");
        var stagedDir = Path.Combine(updateRoot, "staged");

        if (Directory.Exists(stagedDir))
        {
            Directory.Delete(stagedDir, true);
        }
        Directory.CreateDirectory(stagedDir);

        ZipFile.ExtractToDirectory(downloadedFilePath, stagedDir, true);

        // Locate folder containing RecluseEdit.exe inside stagedDir (handles nested package root)
        var exeFiles = Directory.GetFiles(stagedDir, "RecluseEdit.exe", SearchOption.AllDirectories);
        var sourceDir = stagedDir;
        if (exeFiles.Length > 0)
        {
            sourceDir = Path.GetDirectoryName(exeFiles[0]) ?? stagedDir;
        }

        var scriptPath = Path.Combine(updateRoot, "apply_update.ps1");
        var scriptContent = GenerateUpdaterScriptContent(appDir, sourceDir, currentPid, mainExe, stagedDir, downloadedFilePath);
        File.WriteAllText(scriptPath, scriptContent);

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true
        };

        Process.Start(psi);

        // Clear cached update notification so updated version starts clean
        try { if (File.Exists(_cacheFilePath)) File.Delete(_cacheFilePath); } catch { }

        Application.Current.Dispatcher.Invoke(() => Application.Current.Shutdown());
    }

    /// <summary>
    /// Generates the PowerShell script content used to wait for PID, replace files safely with retries, and relaunch.
    /// </summary>
    public static string GenerateUpdaterScriptContent(
        string targetDir,
        string sourceDir,
        int parentPid,
        string exePath,
        string? cleanupStagedDir = null,
        string? cleanupZipPath = null)
    {
        var stagedCleanup = (cleanupStagedDir ?? sourceDir).Replace("'", "''");
        var zipCleanup = (cleanupZipPath ?? string.Empty).Replace("'", "''");

        return $@"
# RecluseEdit Detached Auto-Updater Runner
$target = '{targetDir.Replace("'", "''")}'
$source = '{sourceDir.Replace("'", "''")}'
$stagedRoot = '{stagedCleanup}'
$zipFile = '{zipCleanup}'
$pidToWait = {parentPid}
$exeToLaunch = '{exePath.Replace("'", "''")}'
$logFile = Join-Path (Split-Path -Parent $stagedRoot) 'updater.log'

Start-Transcript -Path $logFile -Force | Out-Null

# 1. Wait for parent process to exit
Write-Host ""Waiting for RecluseEdit (PID $pidToWait) to terminate...""
$timeoutSeconds = 30
$elapsed = 0
while ($elapsed -lt $timeoutSeconds) {{
    $proc = Get-Process -Id $pidToWait -ErrorAction SilentlyContinue
    if ($null -eq $proc) {{ break }}
    Start-Sleep -Milliseconds 250
    $elapsed += 0.25
}}

# Grace period to release OS & WebView2 file locks
Start-Sleep -Milliseconds 600

# 2. Force-replace all files in target directory with retries
$copied = $false
for ($attempt = 1; $attempt -le 5; $attempt++) {{
    try {{
        Copy-Item -Path ""$source\*"" -Destination ""$target"" -Recurse -Force -ErrorAction Stop
        $copied = $true
        break
    }} catch {{
        Write-Host ""Copy attempt $attempt failed: $($_.Exception.Message)""
        Start-Sleep -Milliseconds 700
    }}
}}

if (-not $copied) {{
    robocopy ""$source"" ""$target"" /e /is /it /r:5 /w:1 | Out-Null
}}

# 3. Relaunch updated application
if (Test-Path ""$exeToLaunch"") {{
    Start-Process -FilePath ""$exeToLaunch""
}}

# 4. Cleanup staging folder and downloaded archive
Start-Sleep -Seconds 1
try {{
    if (Test-Path ""$stagedRoot"") {{ Remove-Item -Path ""$stagedRoot"" -Recurse -Force -ErrorAction SilentlyContinue }}
    if (-not [string]::IsNullOrWhiteSpace($zipFile) -and (Test-Path ""$zipFile"")) {{ Remove-Item -Path ""$zipFile"" -Force -ErrorAction SilentlyContinue }}
}} catch {{}}
Stop-Transcript | Out-Null
";
    }

    private CachedUpdateData? LoadCachedResult()
    {
        try
        {
            if (!File.Exists(_cacheFilePath)) return null;
            var json = File.ReadAllText(_cacheFilePath);
            return JsonSerializer.Deserialize<CachedUpdateData>(json);
        }
        catch
        {
            return null;
        }
    }

    private void SaveCachedResult(CachedUpdateData data)
    {
        try
        {
            var dir = Path.GetDirectoryName(_cacheFilePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
            var json = JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(_cacheFilePath, json);
        }
        catch
        {
            // Ignore cache write errors
        }
    }

    private class CachedUpdateData
    {
        public DateTime LastCheckedUtc { get; set; }
        public UpdateCheckResult Result { get; set; } = new();
    }
}
