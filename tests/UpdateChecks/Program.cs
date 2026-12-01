using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using WindowDock;

const string metadataUrl = "https://api.github.com/repos/hminkoo10/window-dock/releases/latest";
const string installerName = "WindowDock-Setup-win-x64.exe";
const string tag = "v1.1.1";
const string installerUrl = $"https://github.com/hminkoo10/window-dock/releases/download/{tag}/{installerName}";
const string redirectedUrl = "https://release-assets.githubusercontent.com/windowdock-test";
byte[] installer = [0x12, 0x34, 0x56, 0x78];
var digest = "sha256:" + Convert.ToHexString(SHA256.HashData(installer)).ToLowerInvariant();

HttpResponseMessage ReleaseMetadata(string? checksum, string assetUrl) => new(HttpStatusCode.OK)
{
    Content = JsonContent.Create(new
    {
        tag_name = tag,
        draft = false,
        prerelease = false,
        assets = new[]
        {
            new { name = installerName, state = "uploaded", size = installer.Length, digest = checksum, browser_download_url = assetUrl }
        }
    })
};

HttpResponseMessage Redirect(string url)
{
    var response = new HttpResponseMessage(HttpStatusCode.Redirect);
    response.Headers.Location = new Uri(url);
    return response;
}

var updateVersion = new Version(1, 1, 1);
var oldVersion = new Version(1, 1, 0);
using (var client = new HttpClient(new FakeResponses((metadataUrl, () => ReleaseMetadata(digest, installerUrl)))))
{
    if (await new UpdateService(client).CheckAsync(updateVersion, CancellationToken.None) is not null)
        throw new InvalidOperationException("An already installed version was offered as an update.");
}

foreach (var invalidAsset in new[] { (Checksum: (string?)null, Url: installerUrl), (Checksum: (string?)digest, Url: "https://example.com/setup.exe") })
{
    using var client = new HttpClient(new FakeResponses((metadataUrl, () => ReleaseMetadata(invalidAsset.Checksum, invalidAsset.Url))));
    await ExpectInvalidData(() => new UpdateService(client).CheckAsync(oldVersion, CancellationToken.None));
}

using (var client = new HttpClient(new FakeResponses(
    (metadataUrl, () => ReleaseMetadata(digest, installerUrl)),
    (installerUrl, () => Redirect(redirectedUrl)),
    (redirectedUrl, () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(installer) }))))
{
    var service = new UpdateService(client);
    var release = await service.CheckAsync(oldVersion, CancellationToken.None)
        ?? throw new InvalidOperationException("A newer version was not offered.");
    if (release.Version != updateVersion || release.Tag != tag || release.Digest != digest)
        throw new InvalidOperationException("Unexpected release metadata.");

    var prepared = await service.DownloadAsync(release, CancellationToken.None);
    if (!(await File.ReadAllBytesAsync(prepared.Path)).SequenceEqual(installer))
        throw new InvalidDataException("The prepared installer bytes do not match.");

    var reused = await service.DownloadAsync(release, CancellationToken.None);
    if (reused != prepared)
        throw new InvalidOperationException("The validated installer was not reused.");

    // Remove the valid cache so subsequent cases must attempt the invalid downloads.
    File.Delete(prepared.Path);

    using var redirectedClient = new HttpClient(new FakeResponses((installerUrl, () => Redirect("https://example.com/setup.exe"))));
    await ExpectInvalidData(() => new UpdateService(redirectedClient).DownloadAsync(release, CancellationToken.None));

    using var corruptedClient = new HttpClient(new FakeResponses(
        (installerUrl, () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([0, 1, 2, 3]) })));
    await ExpectInvalidData(() => new UpdateService(corruptedClient).DownloadAsync(release, CancellationToken.None));

    var cacheFolder = Path.GetDirectoryName(prepared.Path)!;
    if (Directory.EnumerateFiles(cacheFolder).Any())
        throw new InvalidOperationException("Failed verification left a cached installer or download.");
}

Console.WriteLine("PASS update version, release source, checksum, download, cache and failure cleanup");

static async Task ExpectInvalidData(Func<Task> action)
{
    try
    {
        await action();
    }
    catch (InvalidDataException)
    {
        return;
    }
    throw new InvalidOperationException("An invalid update was accepted.");
}

file sealed class FakeResponses(params (string Url, Func<HttpResponseMessage> Reply)[] replies) : HttpMessageHandler
{
    private readonly Queue<(string Url, Func<HttpResponseMessage> Reply)> pending = new(replies);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!pending.TryDequeue(out var expected) || request.Method != HttpMethod.Get ||
            request.RequestUri?.AbsoluteUri != expected.Url || request.Headers.Authorization is not null)
        {
            throw new InvalidOperationException($"Unexpected update request to {request.RequestUri}.");
        }
        return Task.FromResult(expected.Reply());
    }
}

namespace WindowDock
{
    // The shared updater reads these app values. The checks use a fresh disposable cache.
    internal static class Preferences
    {
        internal static string DataDirectory { get; } = Directory.CreateTempSubdirectory("WindowDock-UpdateChecks-").FullName;
    }

    internal static class App
    {
        internal const string DisplayName = "창을 지배하는 강한 사람이 돼라";
    }
}
