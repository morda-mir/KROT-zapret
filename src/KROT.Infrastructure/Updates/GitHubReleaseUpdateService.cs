using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using KROT.Core.Contracts;
using KROT.Core.Models;
using KROT.Core.Updates;
using KROT.Infrastructure.Storage;
using Newtonsoft.Json;

namespace KROT.Infrastructure.Updates;

public sealed class GitHubReleaseUpdateService : IReleaseUpdateService
{
    private const int MaxDescriptionLength = 320;
    private const int MaxChecksumBytes = 1024;
    private const int MaxInstallerBytes = 200 * 1024 * 1024;
    private const string ReleaseDownloadRoot = "https://github.com/morda-mir/KROT-zapret/releases/download/";
    private static readonly Uri ReleasesEndpoint = new(
        "https://api.github.com/repos/morda-mir/KROT-zapret/releases?per_page=20");
    private static readonly HttpClient SharedHttpClient = CreateHttpClient();
    private readonly HttpClient _httpClient;
    private readonly Uri _releasesEndpoint;
    private readonly string _stagingDirectory;

    public GitHubReleaseUpdateService(
        HttpClient? httpClient = null,
        Uri? releasesEndpoint = null,
        string? stagingDirectory = null)
    {
        _httpClient = httpClient ?? SharedHttpClient;
        _releasesEndpoint = releasesEndpoint ?? ReleasesEndpoint;
        _stagingDirectory = stagingDirectory ?? Path.Combine(AppPaths.UserDataRoot, "updates");
    }

    public async Task<ReleaseUpdateInfo?> CheckForUpdateAsync(
        string currentVersion,
        CancellationToken cancellationToken)
    {
        if (!ReleaseVersion.TryParse(currentVersion, out var installedVersion)
            || installedVersion == null)
        {
            throw new InvalidOperationException(
                $"The installed version '{currentVersion}' is not a numeric release version.");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        using var request = new HttpRequestMessage(HttpMethod.Get, _releasesEndpoint);
        request.Headers.TryAddWithoutValidation(
            "Accept",
            "application/vnd.github+json");
        request.Headers.TryAddWithoutValidation(
            "User-Agent",
            $"KROT-zapret/{currentVersion}");

        using var response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var releases = JsonConvert.DeserializeObject<List<GitHubRelease>>(json)
            ?? new List<GitHubRelease>();

        GitHubRelease? selectedRelease = null;
        ReleaseVersion? selectedVersion = null;
        foreach (var release in releases.Where(item => !item.Draft && !item.PreRelease))
        {
            if (!ReleaseVersion.TryParse(release.TagName, out var releaseVersion)
                || releaseVersion == null
                || releaseVersion.CompareTo(installedVersion) <= 0
                || selectedVersion != null
                && releaseVersion.CompareTo(selectedVersion) <= 0
                || !IsSafeReleaseUrl(release.HtmlUrl))
            {
                continue;
            }

            selectedRelease = release;
            selectedVersion = releaseVersion;
        }

        return selectedRelease == null
            ? null
            : new ReleaseUpdateInfo
            {
                VersionTag = selectedRelease.TagName.Trim(),
                Description = SanitizeDescription(selectedRelease.Body),
                ReleaseUrl = selectedRelease.HtmlUrl,
                CanInstall = HasReleaseAssets(selectedRelease)
            };
    }

    public async Task<DownloadedUpdate> DownloadInstallerAsync(
        ReleaseUpdateInfo update,
        IProgress<int?> progress,
        CancellationToken cancellationToken)
    {
        if (!update.CanInstall || !ReleaseVersion.TryParse(update.VersionTag, out _))
        {
            throw new InvalidOperationException("The release does not provide a verified installer.");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        var token = timeout.Token;
        var version = update.VersionTag.Trim();
        var name = InstallerName(version);
        var expectedHash = await DownloadChecksumAsync(version, name, token).ConfigureAwait(false);
        var directory = Path.Combine(_stagingDirectory, Guid.NewGuid().ToString("N"));
        var installerPath = Path.Combine(directory, name);
        CleanStaleDownloads();
        Directory.CreateDirectory(directory);
        try
        {
            using var response = await OpenAssetAsync(AssetUri(version, name), token).ConfigureAwait(false);
            var length = response.Content.Headers.ContentLength;
            if (length is <= 0 or > MaxInstallerBytes)
            {
                throw new InvalidDataException("Invalid installer size.");
            }

            using var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var output = new FileStream(installerPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, true);
            var downloaded = await CopyWithLimitAsync(input, output, MaxInstallerBytes, length, progress, token)
                .ConfigureAwait(false);
            if (downloaded == 0 || (length.HasValue && downloaded != length.Value))
            {
                throw new InvalidDataException("The installer download was incomplete.");
            }

            output.Position = 0;
            using var sha256 = SHA256.Create();
            var actualHash = BitConverter.ToString(sha256.ComputeHash(output)).Replace("-", string.Empty);
            token.ThrowIfCancellationRequested();
            if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The installer SHA-256 does not match the release checksum.");
            }

            progress.Report(100);
            return new DownloadedUpdate(installerPath, expectedHash);
        }
        catch
        {
            DeleteStagedDirectory(directory);
            throw;
        }
    }

    private async Task<string> DownloadChecksumAsync(string version, string name, CancellationToken token)
    {
        using var response = await OpenAssetAsync(AssetUri(version, name + ".sha256"), token).ConfigureAwait(false);
        using var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        using var buffer = new MemoryStream();
        await CopyWithLimitAsync(input, buffer, MaxChecksumBytes, null, null, token).ConfigureAwait(false);
        var content = Encoding.ASCII.GetString(buffer.ToArray()).Trim();
        var match = Regex.Match(content, "\\A([0-9a-fA-F]{64})[ \\t]+\\*?" + Regex.Escape(name) + "\\z");
        if (!match.Success)
        {
            throw new InvalidDataException("The release checksum does not name this installer.");
        }

        return match.Groups[1].Value;
    }

    private async Task<HttpResponseMessage> OpenAssetAsync(Uri uri, CancellationToken token)
    {
        for (var redirect = 0; redirect <= 5; redirect++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("KROT-zapret/updater");
            var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.OK)
            {
                return response;
            }

            using (response)
            {
                var location = response.Headers.Location;
                if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) || location == null)
                {
                    throw new HttpRequestException($"Installer download returned HTTP {(int)response.StatusCode}.");
                }

                uri = new Uri(uri, location);
                if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0
                    || uri.Host is not ("github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
                {
                    throw new InvalidDataException("The release redirected outside GitHub.");
                }
            }
        }

        throw new HttpRequestException("Too many redirects for the release asset.");
    }

    private static async Task<long> CopyWithLimitAsync(
        Stream input, Stream output, int limit, long? length, IProgress<int?>? progress, CancellationToken token)
    {
        var buffer = new byte[Math.Min(limit, 65536)];
        long total = 0;
        var lastPercent = 0;
        progress?.Report(length.HasValue ? 0 : (int?)null);
        int read;
        while ((read = await input.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > limit)
            {
                throw new InvalidDataException("The release asset exceeds its size limit.");
            }

            await output.WriteAsync(buffer, 0, read, token).ConfigureAwait(false);
            if (progress != null && length.HasValue)
            {
                var percent = (int)Math.Min(99, total * 100 / length.Value);
                if (percent > lastPercent)
                {
                    progress.Report(percent);
                    lastPercent = percent;
                }
            }
        }

        return total;
    }

    private void CleanStaleDownloads()
    {
        if (!Directory.Exists(_stagingDirectory))
        {
            return;
        }

        foreach (var directory in Directory.GetDirectories(_stagingDirectory))
        {
            if (Guid.TryParseExact(Path.GetFileName(directory), "N", out _)
                && (File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0
                && Directory.GetLastWriteTimeUtc(directory) < DateTime.UtcNow.AddDays(-1))
            {
                DeleteStagedDirectory(directory);
            }
        }
    }

    private static void DeleteStagedDirectory(string directory)
    {
        try
        {
            foreach (var file in Directory.GetFiles(directory, "KROT-Setup-*-x64.exe"))
            {
                File.Delete(file);
            }

            Directory.Delete(directory);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static string InstallerName(string version) => $"KROT-Setup-{version}-x64.exe";

    private static Uri AssetUri(string version, string name) => new(ReleaseDownloadRoot + version + "/" + name);

    private static bool HasReleaseAssets(GitHubRelease release)
    {
        var version = release.TagName.Trim();
        var name = InstallerName(version);
        return HasAsset(name) && HasAsset(name + ".sha256");

        bool HasAsset(string fileName) => release.Assets?.Any(asset =>
            asset.Name == fileName && asset.DownloadUrl == AssetUri(version, fileName).AbsoluteUri) == true;
    }

    private static HttpClient CreateHttpClient() =>
        new(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = 512 * 1024
        };

    private static bool IsSafeReleaseUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
        && string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase);

    private static string SanitizeDescription(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var text = value!.Replace("\r", string.Empty);
        text = Regex.Replace(text, @"\[([^\]]+)\]\([^)]+\)", "$1");
        text = Regex.Replace(text, @"<[^>]+>", string.Empty);
        text = text
            .Replace("**", string.Empty)
            .Replace("__", string.Empty)
            .Replace("`", string.Empty);
        text = Regex.Replace(text, @"(?m)^\s{0,3}[#>]+\s?", string.Empty);
        text = Regex.Replace(text, @"\n{3,}", "\n\n").Trim();
        return text.Length <= MaxDescriptionLength
            ? text
            : text.Substring(0, MaxDescriptionLength).TrimEnd() + "…";
    }

    private sealed class GitHubRelease
    {
        [JsonProperty("tag_name")]
        public string TagName { get; set; } = string.Empty;

        [JsonProperty("html_url")]
        public string HtmlUrl { get; set; } = string.Empty;

        [JsonProperty("body")]
        public string Body { get; set; } = string.Empty;

        [JsonProperty("draft")]
        public bool Draft { get; set; }

        [JsonProperty("prerelease")]
        public bool PreRelease { get; set; }

        [JsonProperty("assets")]
        public List<GitHubReleaseAsset>? Assets { get; set; }
    }

    private sealed class GitHubReleaseAsset
    {
        [JsonProperty("name")]
        public string Name { get; set; } = string.Empty;

        [JsonProperty("browser_download_url")]
        public string DownloadUrl { get; set; } = string.Empty;
    }
}
