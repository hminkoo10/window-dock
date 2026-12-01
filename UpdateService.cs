using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace WindowDock;

internal sealed record UpdateRelease(Version Version, string Tag, long Size, string Digest);

internal sealed record PreparedUpdate(UpdateRelease Release, string Path);

internal sealed class UpdateService
{
    private const string Repository = "hminkoo10/window-dock";
    private const string AssetName = "WindowDock-Setup-win-x64.exe";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{8CAEC22E-477E-4F44-AB78-EC1CC6BBABDD}_is1";
    private const string DigestPrefix = "sha256:";
    private const int BufferSize = 64 * 1024;
    private const int MetadataLimit = 2 * 1024 * 1024;
    private const long DownloadLimit = 100L * 1024 * 1024;
    private const int MaxRedirects = 3;

    private static readonly Uri LatestReleaseUrl = new($"https://api.github.com/repos/{Repository}/releases/latest");
    private static readonly HttpClient SharedClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        Credentials = null,
        ConnectTimeout = TimeSpan.FromSeconds(10)
    })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    private readonly HttpClient client;

    public UpdateService(HttpClient? client = null) => this.client = client ?? SharedClient;

    public async Task<UpdateRelease?> CheckAsync(Version currentVersion, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var operation = timeout.Token;

        try
        {
            using var request = CreateRequest(LatestReleaseUrl);
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, operation)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > MetadataLimit)
                throw new InvalidDataException("Unexpected GitHub release response size.");

            await using var stream = await response.Content.ReadAsStreamAsync(operation).ConfigureAwait(false);
            using var metadata = new MemoryStream();
            await CopyBoundedAsync(stream, metadata, MetadataLimit, null, operation).ConfigureAwait(false);
            operation.ThrowIfCancellationRequested();
            metadata.Position = 0;
            using var document = JsonDocument.Parse(metadata);
            return ParseRelease(document.RootElement, currentVersion);
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("The GitHub release check timed out.", error);
        }
    }

    public async Task<PreparedUpdate> DownloadAsync(UpdateRelease release, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var digest = ValidateRelease(release);
        var destination = GetCachePath(release.Tag);
        var directory = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $"{Guid.NewGuid():N}.download");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        var operation = timeout.Token;

        try
        {
            if (File.Exists(destination))
            {
                await using var cached = File.OpenRead(destination);
                if (cached.Length == release.Size && CryptographicOperations.FixedTimeEquals(
                        await SHA256.HashDataAsync(cached, operation).ConfigureAwait(false), digest))
                {
                    return new PreparedUpdate(release, destination);
                }
            }

            using var response = await OpenDownloadAsync(GetAssetUrl(release.Tag), operation).ConfigureAwait(false);
            if (response.Content.Headers.ContentLength is long length && length != release.Size)
                throw new InvalidDataException("The installer size does not match the release.");

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var download = await response.Content.ReadAsStreamAsync(operation).ConfigureAwait(false))
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var bytes = await CopyBoundedAsync(download, file, release.Size, hash, operation).ConfigureAwait(false);
                if (bytes != release.Size || !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), digest))
                    throw new InvalidDataException("The installer does not match the release checksum.");

                await file.FlushAsync(operation).ConfigureAwait(false);
            }

            operation.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite: true);
            return new PreparedUpdate(release, destination);
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("The installer download timed out.", error);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    public static string? GetInstalledDirectory()
    {
        try
        {
            using var user = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
            using var installation = user.OpenSubKey(UninstallKey, writable: false);
            if (installation?.GetValue("InstallLocation", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string directory ||
                !Path.IsPathFullyQualified(directory) || Environment.ProcessPath is not string executable)
            {
                return null;
            }

            var actual = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
            var registered = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            var expectedExecutable = Path.Combine(registered, App.DisplayName + ".exe");
            return string.Equals(actual, registered, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Path.GetFullPath(executable), expectedExecutable, StringComparison.OrdinalIgnoreCase)
                ? actual : null;
        }
        catch (Exception error) when (error is IOException or SecurityException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    public static void LaunchInstaller(PreparedUpdate update, string installDirectory, bool quiet)
    {
        var actual = GetInstalledDirectory();
        if (actual is null || !string.Equals(actual, installDirectory, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The running app is outside its registered installation.");

        var digest = ValidateRelease(update.Release);
        var expectedPath = GetCachePath(update.Release.Tag);
        if (!string.Equals(expectedPath, update.Path, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The installer is outside the update cache.");

        // Block changes to the installer between verification and CreateProcess.
        using var file = new FileStream(expectedPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length != update.Release.Size || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(file), digest))
            throw new InvalidDataException("The cached installer failed verification.");

        var startInfo = new ProcessStartInfo(expectedPath) { UseShellExecute = false, WorkingDirectory = actual };
        startInfo.ArgumentList.Add($"/DIR={actual}");
        startInfo.ArgumentList.Add($"/UPDATEPID={Environment.ProcessId}");
        if (quiet)
        {
            startInfo.ArgumentList.Add("/SP-");
            startInfo.ArgumentList.Add("/VERYSILENT");
            startInfo.ArgumentList.Add("/SUPPRESSMSGBOXES");
            startInfo.ArgumentList.Add("/NORESTART");
        }

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("The installer did not start.");
    }

    private static UpdateRelease? ParseRelease(JsonElement root, Version currentVersion)
    {
        if (root.ValueKind != JsonValueKind.Object || !IsBoolean(root, "draft") || !IsBoolean(root, "prerelease"))
            throw new InvalidDataException("Unexpected GitHub release response.");
        if (root.GetProperty("draft").GetBoolean() || root.GetProperty("prerelease").GetBoolean())
            return null;

        var tag = ReadString(root, "tag_name");
        if (string.IsNullOrEmpty(tag) || tag[0] != 'v' ||
            !Version.TryParse(tag.AsSpan(1), out var version) || !IsStableTag(tag, version))
            throw new InvalidDataException("The GitHub release does not have a stable version tag.");
        var current = new Version(currentVersion.Major, currentVersion.Minor, Math.Max(currentVersion.Build, 0));
        if (version <= current) return null;

        if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The GitHub release does not include installer metadata.");

        foreach (var asset in assets.EnumerateArray())
        {
            if (asset.ValueKind != JsonValueKind.Object || ReadString(asset, "name") != AssetName) continue;
            if (ReadString(asset, "state") != "uploaded" ||
                !asset.TryGetProperty("size", out var sizeField) || sizeField.ValueKind != JsonValueKind.Number ||
                !sizeField.TryGetInt64(out var size) || ReadString(asset, "browser_download_url") != GetAssetUrl(tag).AbsoluteUri)
            {
                break;
            }

            var release = new UpdateRelease(version, tag, size, ReadString(asset, "digest") ?? "");
            ValidateRelease(release);
            return release;
        }

        throw new InvalidDataException("The GitHub release does not include a compatible installer.");
    }

    private static byte[] ValidateRelease(UpdateRelease release)
    {
        if (!IsStableTag(release.Tag, release.Version) || release.Size is <= 0 or > DownloadLimit ||
            release.Digest?.Length != DigestPrefix.Length + 64 || !release.Digest.StartsWith(DigestPrefix, StringComparison.Ordinal))
        {
            throw new InvalidDataException("The installer metadata is invalid.");
        }

        try { return Convert.FromHexString(release.Digest.AsSpan(DigestPrefix.Length)); }
        catch (FormatException error) { throw new InvalidDataException("The installer checksum is invalid.", error); }
    }

    private async Task<HttpResponseMessage> OpenDownloadAsync(Uri uri, CancellationToken token)
    {
        for (var redirects = 0; ; redirects++)
        {
            using var request = CreateRequest(uri);
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return response;

            using (response)
            {
                if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308))
                    response.EnsureSuccessStatusCode();

                if (redirects >= MaxRedirects || response.Headers.Location is not Uri location ||
                    !Uri.TryCreate(uri, location, out var next) || !IsAssetRedirect(next))
                {
                    throw new InvalidDataException("The installer download redirected outside GitHub release assets.");
                }

                uri = next;
            }
        }
    }

    private static async Task<long> CopyBoundedAsync(Stream source, Stream destination, long limit,
        IncrementalHash? hash, CancellationToken token)
    {
        var buffer = new byte[BufferSize];
        var total = 0L;
        int bytes;
        while ((bytes = await source.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) != 0)
        {
            if (bytes > limit - total) throw new InvalidDataException("The download exceeded its expected size.");
            hash?.AppendData(buffer, 0, bytes);
            await destination.WriteAsync(buffer.AsMemory(0, bytes), token).ConfigureAwait(false);
            total += bytes;
        }

        return total;
    }

    private static HttpRequestMessage CreateRequest(Uri uri)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd("WindowDock-Updater/1.0");
        return request;
    }

    private static bool IsBoolean(JsonElement root, string property) => root.TryGetProperty(property, out var value) &&
        value.ValueKind is JsonValueKind.True or JsonValueKind.False;

    private static string? ReadString(JsonElement root, string property) =>
        root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool IsStableTag(string tag, Version version) => version.Build >= 0 && version.Revision == -1 &&
        string.Equals(tag, "v" + version.ToString(3), StringComparison.Ordinal);

    private static Uri GetAssetUrl(string tag) => new($"https://github.com/{Repository}/releases/download/{tag}/{AssetName}");

    private static string GetCachePath(string tag) => Path.GetFullPath(Path.Combine(Preferences.DataDirectory, "Updates", tag, AssetName));

    private static bool IsAssetRedirect(Uri uri) => uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
        uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 &&
        uri.IdnHost is "release-assets.githubusercontent.com" or "objects.githubusercontent.com";
}
