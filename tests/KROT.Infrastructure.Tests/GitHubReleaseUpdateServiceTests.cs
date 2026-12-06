using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using KROT.Infrastructure.Updates;
using KROT.Core.Models;
using Xunit;

namespace KROT.Infrastructure.Tests;

public sealed class GitHubReleaseUpdateServiceTests
{
    [Fact]
    public async Task CheckForUpdateAsync_ReturnsNewerNumericReleaseAndDescription()
    {
        const string json = """
            [
              {
                "tag_name": "1.1",
                "html_url": "https://github.com/morda-mir/KROT-zapret/releases/tag/1.1",
                "body": "**Новый релиз**\n\n[Подробнее](https://example.com)",
                "draft": false,
                "prerelease": false
              },
              {
                "tag_name": "1.0",
                "html_url": "https://github.com/morda-mir/KROT-zapret/releases/tag/1.0",
                "body": "",
                "draft": false,
                "prerelease": false
              },
              {
                "tag_name": "9.0",
                "html_url": "https://github.com/morda-mir/KROT-zapret/releases/tag/9.0",
                "body": "",
                "draft": false,
                "prerelease": true
              }
            ]
            """;
        using var client = new HttpClient(new StubHandler(json));
        var service = new GitHubReleaseUpdateService(
            client,
            new Uri("https://example.test/releases"));

        var update = await service.CheckForUpdateAsync(
            "1.0",
            CancellationToken.None);

        Assert.NotNull(update);
        Assert.Equal("1.1", update!.VersionTag);
        Assert.False(update.CanInstall);
        Assert.Contains("Новый релиз", update.Description);
        Assert.DoesNotContain("**", update.Description);
        Assert.DoesNotContain("https://example.com", update.Description);
    }

    [Fact]
    public async Task CheckForUpdateAsync_RecognizesTheOfficialInstallerAndItsChecksum()
    {
        const string json = """
            [{
              "tag_name": "2.1",
              "html_url": "https://github.com/morda-mir/KROT-zapret/releases/tag/2.1",
              "assets": [
                {"name":"KROT-Setup-2.1-x64.exe","browser_download_url":"https://github.com/morda-mir/KROT-zapret/releases/download/2.1/KROT-Setup-2.1-x64.exe"},
                {"name":"KROT-Setup-2.1-x64.exe.sha256","browser_download_url":"https://github.com/morda-mir/KROT-zapret/releases/download/2.1/KROT-Setup-2.1-x64.exe.sha256"}
              ]
            }]
            """;
        using var client = new HttpClient(new StubHandler(json));
        var update = await new GitHubReleaseUpdateService(client)
            .CheckForUpdateAsync("2.0", CancellationToken.None);

        Assert.True(update!.CanInstall);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownloadInstallerAsync_StagesOnlyAFileThatMatchesItsReleaseChecksum(bool corrupt)
    {
        var directory = Path.Combine(Path.GetTempPath(), "KROT-tests", Guid.NewGuid().ToString("N"));
        var bytes = Encoding.ASCII.GetBytes("an installer fixture");
        using var sha256 = SHA256.Create();
        var hash = BitConverter.ToString(sha256.ComputeHash(bytes)).Replace("-", string.Empty);
        var checksum = $"{hash}  KROT-Setup-2.1-x64.exe\r\n";
        var redirect = new Uri("https://release-assets.githubusercontent.com/installer-fixture");
        using var client = new HttpClient(new AssetHandler(uri =>
        {
            if (uri.AbsolutePath.EndsWith(".sha256"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(checksum) };
            }

            if (uri == redirect)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(corrupt ? new byte[bytes.Length] : bytes)
                };
            }

            var response = new HttpResponseMessage(HttpStatusCode.Redirect);
            response.Headers.Location = redirect;
            return response;
        }));
        var source = new GitHubReleaseUpdateService(client, stagingDirectory: directory);
        var progress = new RecordingProgress();
        var update = new ReleaseUpdateInfo { VersionTag = "2.1", CanInstall = true };
        try
        {
            if (corrupt)
            {
                await Assert.ThrowsAsync<InvalidDataException>(() => source.DownloadInstallerAsync(update, progress, CancellationToken.None));
                Assert.Empty(Directory.GetFileSystemEntries(directory));
            }
            else
            {
                var installer = await source.DownloadInstallerAsync(update, progress, CancellationToken.None);
                Assert.Equal(bytes, File.ReadAllBytes(installer.InstallerPath));
                Assert.Equal(hash, installer.Sha256);
                Assert.Equal(100, progress.Last);
            }
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task DownloadInstallerAsync_RefusesRedirectOutsideGitHub()
    {
        var requests = 0;
        using var client = new HttpClient(new AssetHandler(_ =>
        {
            requests++;
            var response = new HttpResponseMessage(HttpStatusCode.Redirect);
            response.Headers.Location = new Uri("https://example.test/untrusted-checksum");
            return response;
        }));
        var source = new GitHubReleaseUpdateService(client);
        var update = new ReleaseUpdateInfo { VersionTag = "2.1", CanInstall = true };

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            source.DownloadInstallerAsync(update, new RecordingProgress(), CancellationToken.None));
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task CheckForUpdateAsync_ReturnsNullForInstalledRelease()
    {
        const string json = """
            [{
              "tag_name": "1.0",
              "html_url": "https://github.com/morda-mir/KROT-zapret/releases/tag/1.0",
              "body": "",
              "draft": false
            }]
            """;
        using var client = new HttpClient(new StubHandler(json));
        var service = new GitHubReleaseUpdateService(
            client,
            new Uri("https://example.test/releases"));

        var update = await service.CheckForUpdateAsync(
            "1.0",
            CancellationToken.None);

        Assert.Null(update);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly string _json;

        public StubHandler(string json)
        {
            _json = json;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_json, Encoding.UTF8, "application/json")
            });
    }

    private sealed class AssetHandler : HttpMessageHandler
    {
        private readonly Func<Uri, HttpResponseMessage> _response;

        public AssetHandler(Func<Uri, HttpResponseMessage> response) => _response = response;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_response(request.RequestUri));
    }

    private sealed class RecordingProgress : IProgress<int?>
    {
        public int? Last { get; private set; }
        public void Report(int? value) => Last = value;
    }
}
