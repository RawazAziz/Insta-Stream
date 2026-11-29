using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace InstaStream.UI.Services;

public sealed record AppUpdateDownloadProgress(long BytesReceived, long? TotalBytes)
{
    public double? Fraction => TotalBytes is > 0
        ? Math.Clamp((double)BytesReceived / TotalBytes.Value, 0.0, 1.0)
        : null;
}

public sealed record AppUpdateInfo(
    bool UpdateAvailable,
    Version CurrentVersion,
    Version LatestVersion,
    string TagName,
    string ReleaseName,
    string ReleaseNotes,
    string ReleasePageUrl,
    string? AssetName,
    string? DownloadUrl,
    long AssetSizeBytes,
    string? ExpectedSha256);

public sealed class AppUpdateService
{
    public const string DefaultLatestReleaseEndpoint =
        "https://api.github.com/repos/RawazAziz/Insta-Stream/releases/latest";

    private static readonly HttpClient SharedHttpClient = CreateDefaultHttpClient();

    private static readonly Regex Sha256LineRegex = new(
        @"(?<hash>[0-9a-fA-F]{64})\s+(?<file>[^\s`]+)",
        RegexOptions.Compiled);

    private readonly HttpClient _httpClient;
    private readonly Uri _latestReleaseEndpoint;
    private readonly Version _installedVersionOverride;

    public AppUpdateService(
        HttpClient? httpClient = null,
        string? latestReleaseEndpoint = null,
        Version? installedVersion = null)
    {
        _httpClient = httpClient ?? SharedHttpClient;
        _latestReleaseEndpoint = new Uri(
            string.IsNullOrWhiteSpace(latestReleaseEndpoint) ? DefaultLatestReleaseEndpoint : latestReleaseEndpoint,
            UriKind.Absolute);
        _installedVersionOverride = NormalizeVersion(installedVersion ?? GetInstalledVersion());
    }

    public Version InstalledVersion => _installedVersionOverride;

    public static Version GetInstalledVersion()
    {
        var asm = Assembly.GetExecutingAssembly();
        var infoAttr = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (TryParseReleaseVersion(infoAttr, out var infoVer))
        {
            return infoVer;
        }

        var asmVer = asm.GetName().Version;
        if (asmVer != null)
        {
            return NormalizeVersion(asmVer);
        }

        return new Version(1, 0, 0, 0);
    }

    public static string GetInstalledDisplayVersion(Version? version = null)
    {
        var v = version ?? GetInstalledVersion();
        int build = Math.Max(0, v.Build);
        int rev = v.Revision > 0 ? v.Revision : 0;
        return rev > 0 ? $"{v.Major}.{v.Minor}.{build}.{rev}" : $"{v.Major}.{v.Minor}.{build}";
    }

    public static bool TryParseReleaseVersion(string? raw, out Version parsed)
    {
        parsed = new Version(0, 0, 0, 0);
        if (string.IsNullOrWhiteSpace(raw)) return false;

        string s = raw.Trim();
        if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase))
        {
            s = s[1..].Trim();
        }

        int plusIdx = s.IndexOf('+');
        if (plusIdx >= 0) s = s[..plusIdx];

        int dashIdx = s.IndexOf('-');
        if (dashIdx >= 0) s = s[..dashIdx];

        if (!Version.TryParse(s, out var rawVer) || rawVer == null)
        {
            return false;
        }

        parsed = NormalizeVersion(rawVer);
        return true;
    }

    public static Version NormalizeVersion(Version version) => new(
        Math.Max(0, version.Major),
        Math.Max(0, version.Minor),
        Math.Max(0, version.Build),
        Math.Max(0, version.Revision));

    public async Task<AppUpdateInfo> CheckForUpdateAsync(CancellationToken cancellationToken = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(12));

        using var req = new HttpRequestMessage(HttpMethod.Get, _latestReleaseEndpoint);
        req.Headers.Accept.ParseAdd("application/vnd.github+json");
        req.Headers.UserAgent.ParseAdd($"InstaStream-Updater/{GetInstalledDisplayVersion(_installedVersionOverride)}");
        req.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");

        using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
            .ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        await using var stream = await resp.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: timeoutCts.Token).ConfigureAwait(false);
        var root = doc.RootElement;

        bool isDraft = root.TryGetProperty("draft", out var draftProp) && draftProp.ValueKind == JsonValueKind.True;
        bool isPrerelease = root.TryGetProperty("prerelease", out var preProp) && preProp.ValueKind == JsonValueKind.True;
        string tagName = GetString(root, "tag_name") ?? string.Empty;
        string releaseName = GetString(root, "name") ?? tagName;
        string body = GetString(root, "body") ?? string.Empty;
        string htmlUrl = GetString(root, "html_url") ?? "https://github.com/RawazAziz/Insta-Stream/releases";

        if (isDraft || isPrerelease || !TryParseReleaseVersion(tagName, out var latestVersion))
        {
            return new AppUpdateInfo(
                UpdateAvailable: false,
                CurrentVersion: _installedVersionOverride,
                LatestVersion: _installedVersionOverride,
                TagName: tagName,
                ReleaseName: releaseName,
                ReleaseNotes: body,
                ReleasePageUrl: htmlUrl,
                AssetName: null,
                DownloadUrl: null,
                AssetSizeBytes: 0,
                ExpectedSha256: null);
        }

        var (assetName, downloadUrl, assetSize, apiDigest) = SelectInstallerAsset(root);
        string? sha256 = ExtractExpectedSha256(apiDigest, body, assetName);
        bool updateAvailable = latestVersion > _installedVersionOverride;

        return new AppUpdateInfo(
            UpdateAvailable: updateAvailable,
            CurrentVersion: _installedVersionOverride,
            LatestVersion: latestVersion,
            TagName: tagName,
            ReleaseName: string.IsNullOrWhiteSpace(releaseName) ? tagName : releaseName,
            ReleaseNotes: body,
            ReleasePageUrl: htmlUrl,
            AssetName: assetName,
            DownloadUrl: downloadUrl,
            AssetSizeBytes: assetSize,
            ExpectedSha256: sha256);
    }

    public async Task<string> DownloadInstallerAsync(
        AppUpdateInfo update,
        IProgress<AppUpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(update.DownloadUrl) ||
            !Uri.TryCreate(update.DownloadUrl, UriKind.Absolute, out var downloadUri) ||
            (downloadUri.Scheme != Uri.UriSchemeHttps &&
             !(downloadUri.Scheme == Uri.UriSchemeHttp && downloadUri.IsLoopback)))
        {
            throw new InvalidOperationException("No valid installer download URL was found in the release.");
        }

        string safeAssetName = Path.GetFileName(string.IsNullOrWhiteSpace(update.AssetName)
            ? "InstaStreamSetup-x64.exe"
            : update.AssetName);
        if (!safeAssetName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Release asset is not a Windows .exe installer.");
        }

        string safeTag = Regex.Replace(
            string.IsNullOrWhiteSpace(update.TagName) ? GetInstalledDisplayVersion(update.LatestVersion) : update.TagName,
            @"[^a-zA-Z0-9._-]",
            "_");
        string updateDir = Path.Combine(Path.GetTempPath(), "InstaStreamUpdates", safeTag);
        Directory.CreateDirectory(updateDir);

        string targetPath = Path.Combine(updateDir, safeAssetName);
        string partPath = targetPath + ".part";

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, downloadUri);
            req.Headers.UserAgent.ParseAdd($"InstaStream-Updater/{GetInstalledDisplayVersion(_installedVersionOverride)}");

            using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            long? totalBytes = resp.Content.Headers.ContentLength ?? (update.AssetSizeBytes > 0 ? update.AssetSizeBytes : null);
            long totalReceived = 0;

            await using (var remoteStream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var fileStream = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                byte[] buffer = new byte[81920];
                int read;
                while ((read = await remoteStream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    totalReceived += read;
                    progress?.Report(new AppUpdateDownloadProgress(totalReceived, totalBytes));
                }
            }

            if (totalReceived <= 0)
            {
                throw new InvalidDataException("Downloaded installer file is empty.");
            }

            if (update.AssetSizeBytes > 0 && totalReceived != update.AssetSizeBytes)
            {
                throw new InvalidDataException(
                    $"Downloaded size ({totalReceived:N0} bytes) does not match expected size ({update.AssetSizeBytes:N0} bytes).");
            }

            if (!string.IsNullOrWhiteSpace(update.ExpectedSha256))
            {
                string actualSha = await ComputeSha256Async(partPath, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(actualSha, update.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("Downloaded installer SHA-256 verification failed.");
                }
            }

            File.Move(partPath, targetPath, overwrite: true);
            return targetPath;
        }
        catch
        {
            try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
            throw;
        }
    }

    public static void LaunchInstaller(string installerPath)
    {
        if (string.IsNullOrWhiteSpace(installerPath) || !File.Exists(installerPath))
        {
            throw new FileNotFoundException("Downloaded installer file could not be found.", installerPath);
        }

        Process.Start(new ProcessStartInfo(installerPath)
        {
            UseShellExecute = true
        });
    }

    private static (string? AssetName, string? DownloadUrl, long SizeBytes, string? Digest) SelectInstallerAsset(JsonElement root)
    {
        if (!root.TryGetProperty("assets", out var assetsProp) || assetsProp.ValueKind != JsonValueKind.Array)
        {
            return (null, null, 0, null);
        }

        (string? Name, string? Url, long Size, string? Digest) fallback = default;
        foreach (var asset in assetsProp.EnumerateArray())
        {
            string? name = GetString(asset, "name");
            string? url = GetString(asset, "browser_download_url");
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url)) continue;
            if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;

            long size = asset.TryGetProperty("size", out var sizeProp) && sizeProp.TryGetInt64(out long parsedSize)
                ? parsedSize
                : 0;
            string? digest = GetString(asset, "digest");

            if (name.StartsWith("InstaStreamSetup", StringComparison.OrdinalIgnoreCase))
            {
                return (name, url, size, digest);
            }

            if (string.IsNullOrEmpty(fallback.Url))
            {
                fallback = (name, url, size, digest);
            }
        }

        return fallback;
    }

    private static string? ExtractExpectedSha256(string? apiDigest, string body, string? assetName)
    {
        if (!string.IsNullOrWhiteSpace(apiDigest) &&
            apiDigest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            string hex = apiDigest["sha256:".Length..].Trim();
            if (hex.Length == 64) return hex;
        }

        if (!string.IsNullOrWhiteSpace(body))
        {
            foreach (Match m in Sha256LineRegex.Matches(body))
            {
                string file = m.Groups["file"].Value.Trim();
                if (string.IsNullOrWhiteSpace(assetName) ||
                    string.Equals(file, assetName, StringComparison.OrdinalIgnoreCase))
                {
                    return m.Groups["hash"].Value;
                }
            }
        }

        return null;
    }

    private static async Task<string> ComputeSha256Async(string filePath, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        byte[] hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash);
    }

    private static string? GetString(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static HttpClient CreateDefaultHttpClient() => new()
    {
        Timeout = TimeSpan.FromMinutes(15)
    };
}
