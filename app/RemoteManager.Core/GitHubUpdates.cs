using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace RemoteManager.Files;

/// <summary>Release discovery and verified asset downloads shared by desktop and Android.</summary>
internal static class GitHubUpdates
{
    internal const string Repository = "https://github.com/Clarkufa/sshmanager";
    private const string Releases = "https://api.github.com/repos/Clarkufa/sshmanager/releases?per_page=30";
    private static readonly string[] Hosts = ["api.github.com", "github.com", "objects.githubusercontent.com",
        "release-assets.githubusercontent.com", "github-releases.githubusercontent.com"];
    private static readonly Regex Tag = new(@"\Av[0-9]+\.[0-9]+\.[0-9]+(?:-beta\.[0-9]+)?\z", RegexOptions.CultureInvariant);

    internal sealed record Update(string Version, string Asset, string Url, long Size, string Digest, string Page);

    internal static async Task<Update> CheckAsync(string current, string asset, long maximumSize, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(20));
        using var http = Client();
        using var response = await Get(http, Releases, lifetime.Token).ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync(lifetime.Token).ConfigureAwait(false);
        return Find(json, current, asset, maximumSize);
    }

    internal static Update Find(string json, string current, string asset, long maximumSize)
    {
        bool beta = current.Contains('-');
        Update best = null;
        using var document = JsonDocument.Parse(json);
        foreach (var release in document.RootElement.EnumerateArray())
        {
            if (release.GetProperty("draft").GetBoolean()) continue;
            bool pre = release.GetProperty("prerelease").GetBoolean();
            string tag = release.GetProperty("tag_name").GetString() ?? "";
            if (!Tag.IsMatch(tag) || (!beta && (pre || tag.Contains('-')))) continue;
            string version = tag[1..];
            if (AppUpdates.Compare(version, current) <= 0 ||
                best != null && AppUpdates.Compare(version, best.Version) <= 0) continue;
            foreach (var file in release.GetProperty("assets").EnumerateArray())
            {
                if (file.GetProperty("name").GetString() != asset) continue;
                string digest = file.TryGetProperty("digest", out var value) ? value.GetString() ?? "" : "";
                long size = file.GetProperty("size").GetInt64();
                if (file.GetProperty("state").GetString() != "uploaded" || size < 1 || size > maximumSize ||
                    !digest.StartsWith("sha256:", StringComparison.Ordinal) || digest.Length != 71 ||
                    !digest[7..].All(Uri.IsHexDigit)) break;
                best = new Update(version, asset, Repository + "/releases/download/" + tag + "/" + asset,
                    size, digest[7..], Repository + "/releases/tag/" + tag);
                break;
            }
        }
        return best;
    }

    internal static async Task DownloadAsync(Update update, string path, IProgress<int> progress, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        lifetime.CancelAfter(TimeSpan.FromMinutes(10));
        bool created = false;
        try
        {
            using var http = Client();
            using var response = await Get(http, update.Url, lifetime.Token).ConfigureAwait(false);
            await using (var source = await response.Content.ReadAsStreamAsync(lifetime.Token).ConfigureAwait(false))
            await using (var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                created = true;
                var buffer = new byte[65536];
                long received = 0;
                int count, reported = -1;
                while ((count = await source.ReadAsync(buffer, lifetime.Token).ConfigureAwait(false)) > 0)
                {
                    received += count;
                    if (received > update.Size) throw new InvalidDataException("Файл обновления больше, чем указано в релизе.");
                    await target.WriteAsync(buffer.AsMemory(0, count), lifetime.Token).ConfigureAwait(false);
                    int percent = (int)(received * 100 / update.Size);
                    if (percent != reported) progress?.Report(reported = percent);
                }
                if (received != update.Size) throw new IOException("Загрузка обновления прервалась.");
            }
            Verify(path, update.Digest);
        }
        catch
        {
            if (created)
            {
                try { File.Delete(path); } catch (IOException) { }
            }
            throw;
        }
    }

    internal static void Verify(string file, string digest)
    {
        using var stream = File.OpenRead(file);
        string actual = Convert.ToHexString(SHA256.HashData(stream));
        if (!actual.Equals(digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Контрольная сумма файла обновления не совпадает с релизом.");
    }

    private static HttpClient Client()
    {
        var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("RemoteManager");
        http.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        return http;
    }

    private static async Task<HttpResponseMessage> Get(HttpClient http, string url, CancellationToken token)
    {
        var uri = new Uri(url);
        for (int attempt = 0; attempt <= 5; attempt++)
        {
            if (uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || !Hosts.Contains(uri.Host))
                throw new InvalidDataException("Неожиданный адрес обновления.");
            var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return response;
            using (response)
            {
                if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or
                    HttpStatusCode.RedirectMethod or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect &&
                    response.Headers.Location is { } location)
                    uri = new Uri(uri, location);
                else throw new IOException($"GitHub ответил кодом {(int)response.StatusCode}.");
            }
        }
        throw new IOException("GitHub перенаправил загрузку слишком много раз.");
    }
}
