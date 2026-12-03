using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using KsaAgent.Commands;
using KsaAgent.Common;
using KsaAgent.Configuration;

namespace KsaAgent.Deployment;

/// <summary>Fetches text and files over HTTP. Behind an interface so installs can be checked without a network.</summary>
internal interface IDownloader
{
    string GetText(Uri uri);

    void Download(Uri uri, string destination);
}

/// <summary>
/// The real downloader. It sends a generic User-Agent (GitHub requires one) and nothing that identifies the user
/// or the machine.
/// </summary>
internal sealed class HttpDownloader : IDownloader
{
    private static readonly HttpClient Client = CreateClient();

    public string GetText(Uri uri)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using HttpResponseMessage response = Send(request, uri);
        using var reader = new StreamReader(response.Content.ReadAsStream());
        return reader.ReadToEnd();
    }

    public void Download(Uri uri, string destination)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using HttpResponseMessage response = Send(request, uri);
        using Stream body = response.Content.ReadAsStream();
        using FileStream file = File.Create(destination);
        body.CopyTo(file);
    }

    private static HttpResponseMessage Send(HttpRequestMessage request, Uri uri)
    {
        HttpResponseMessage response;
        try
        {
            response = Client.Send(request, HttpCompletionOption.ResponseHeadersRead);
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or IOException)
        {
            throw new AgentException(ErrorCodes.DownloadFailed, $"Could not reach {uri}: {error.Message}");
        }

        if (!response.IsSuccessStatusCode)
        {
            int status = (int)response.StatusCode;
            response.Dispose();
            throw new AgentException(ErrorCodes.DownloadFailed, $"{uri} answered HTTP {status}.");
        }

        return response;
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ksa-agent", "1"));
        return client;
    }
}

/// <summary>A loader release: its tag, the zip's address and the zip's SHA-256.</summary>
internal sealed record StarMapRelease(string Version, Uri Url, string Sha256);

/// <summary>What an install did.</summary>
internal sealed record StarMapInstall(string Version, string Folder, string Zip, bool Downloaded, bool Extracted)
{
    public JsonObject ToJson() => new()
    {
        ["version"] = Version,
        ["dir"] = Folder,
        ["zip"] = Zip,
        ["downloaded"] = Downloaded,
        ["extracted"] = Extracted,
    };
}

/// <summary>
/// Downloads, verifies and unpacks the StarMap loader into <c>&lt;home&gt;/starmap/&lt;version&gt;</c>. A zip whose
/// SHA-256 does not match is deleted and refused; an unpack that fails half way never leaves a folder that looks
/// installed, because it is unpacked under a temporary name and renamed at the end.
/// </summary>
internal sealed class StarMapInstaller(IDownloader downloader, ProgressLog log)
{
    public const string Repository = "StarMapLoader/StarMap";

    /// <summary>
    /// Decides what to install. A pinned version with a hash needs no network; "latest", or a version without a
    /// hash, asks the GitHub API for the tag, the asset address and its published digest.
    /// </summary>
    public StarMapRelease Resolve(string version, string sha256)
    {
        if (version != "latest" && sha256.Length > 0)
        {
            return new StarMapRelease(version, AssetUri(version), sha256);
        }

        string api = version == "latest"
            ? $"https://api.github.com/repos/{Repository}/releases/latest"
            : $"https://api.github.com/repos/{Repository}/releases/tags/{Uri.EscapeDataString(version)}";
        log.Info($"asking GitHub for StarMap release '{version}'");
        string text = downloader.GetText(new Uri(api));
        return ParseRelease(text, sha256);
    }

    /// <summary>Reads a GitHub release document: the tag, the StarMap zip asset and its "sha256:..." digest.</summary>
    public static StarMapRelease ParseRelease(string json, string pinnedSha256 = "")
    {
        JsonObject release;
        try
        {
            release = JsonNode.Parse(json) as JsonObject ?? throw new FormatException("not an object");
        }
        catch (Exception error) when (error is JsonException or FormatException)
        {
            throw new AgentException(ErrorCodes.DownloadFailed, $"The GitHub release answer is not readable: {error.Message}");
        }

        string tag = (string?)release["tag_name"] ?? throw new AgentException(ErrorCodes.DownloadFailed, "The GitHub release has no tag_name.");
        string expectedName = $"StarMap-{tag}.zip";
        JsonObject[] assets = [.. (release["assets"] as JsonArray ?? []).OfType<JsonObject>()];
        JsonObject? asset = assets.FirstOrDefault(a => (string?)a["name"] == expectedName)
            ?? assets.FirstOrDefault(a => ((string?)a["name"])?.StartsWith("StarMap", StringComparison.Ordinal) == true &&
                                         ((string?)a["name"])?.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) == true);
        if (asset is null)
        {
            throw new AgentException(ErrorCodes.DownloadFailed, $"StarMap release {tag} has no {expectedName} asset.");
        }

        string url = (string?)asset["browser_download_url"] ?? throw new AgentException(ErrorCodes.DownloadFailed, $"The {expectedName} asset has no download address.");
        string digest = (string?)asset["digest"] ?? string.Empty;
        string sha = pinnedSha256.Length > 0
            ? pinnedSha256
            : digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? digest[7..].ToLowerInvariant() : string.Empty;
        if (sha.Length != 64)
        {
            throw new AgentException(ErrorCodes.DownloadFailed,
                $"GitHub publishes no SHA-256 digest for {expectedName}, so it cannot be verified. Pin starmap.version and starmap.sha256 in ksa-agent.json.");
        }

        return new StarMapRelease(tag, new Uri(url), sha);
    }

    public static Uri AssetUri(string version) =>
        new($"https://github.com/{Repository}/releases/download/{Uri.EscapeDataString(version)}/StarMap-{Uri.EscapeDataString(version)}.zip");

    public StarMapInstall Install(StarMapRelease release, AgentLayout layout, bool force)
    {
        string folder = layout.StarMapDir(release.Version);
        string zip = layout.StarMapZip(release.Version);
        if (force)
        {
            DeleteIfExists(zip);
            if (Directory.Exists(folder))
            {
                FolderSync.DeleteFolder(folder);
            }
        }

        if (File.Exists(Path.Combine(folder, "StarMap.dll")))
        {
            return new StarMapInstall(release.Version, folder, zip, false, false);
        }

        bool downloaded = false;
        if (File.Exists(zip) && !HashMatches(zip, release.Sha256))
        {
            log.Warn($"{zip} does not match the expected SHA-256; downloading it again");
            File.Delete(zip);
        }

        if (!File.Exists(zip))
        {
            Directory.CreateDirectory(layout.Downloads);
            string partial = zip + ".partial";
            DeleteIfExists(partial);
            log.Info($"downloading {release.Url}");
            try
            {
                downloader.Download(release.Url, partial);
            }
            catch
            {
                DeleteIfExists(partial);
                throw;
            }

            string actual = Sha256(partial);
            if (actual != release.Sha256)
            {
                File.Delete(partial);
                throw new AgentException(ErrorCodes.HashMismatch,
                    $"The download from {release.Url} has SHA-256 {actual}, not the expected {release.Sha256}; it was deleted.",
                    new JsonObject { ["expected"] = release.Sha256, ["actual"] = actual });
            }

            File.Move(partial, zip, overwrite: true);
            downloaded = true;
        }

        Directory.CreateDirectory(layout.StarMapRoot);
        string temporary = Path.Combine(layout.StarMapRoot, $".{release.Version}.unpack-{Guid.NewGuid():N}");
        try
        {
            ZipFile.ExtractToDirectory(zip, temporary);
            if (!File.Exists(Path.Combine(temporary, "StarMap.dll")))
            {
                throw new AgentException(ErrorCodes.DownloadFailed, $"{zip} has no StarMap.dll at its top level; it is not a StarMap release.");
            }

            if (Directory.Exists(folder))
            {
                FolderSync.DeleteFolder(folder);
            }

            Directory.Move(temporary, folder);
        }
        catch (InvalidDataException error)
        {
            throw new AgentException(ErrorCodes.DownloadFailed, $"{zip} is not a readable zip file: {error.Message}");
        }
        finally
        {
            if (Directory.Exists(temporary))
            {
                FolderSync.DeleteFolder(temporary);
            }
        }

        log.Info($"StarMap {release.Version} installed in {folder}");
        return new StarMapInstall(release.Version, folder, zip, downloaded, true);
    }

    public static string Sha256(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static bool HashMatches(string path, string sha256) => Sha256(path) == sha256;

    private static void DeleteIfExists(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }
}
