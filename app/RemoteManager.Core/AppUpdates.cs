using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Net.Http;
using System.Text.Json;

namespace RemoteManager.Files;

/// <summary>
/// Update check of 2.0: the project's GitHub releases tagged v2.*. A beta build is offered newer betas and
/// releases; a release build only releases. Nothing about the user is sent (a generic User-Agent, no parameters).
/// The release page opens in the browser; installing stays the user's step while 2.0 is in beta.
/// </summary>
internal static class AppUpdates
{
    public sealed record Release(string Version, string Url);

    private const string Feed = "https://api.github.com/repos/Clarkufa/sshmanager/releases?per_page=30";

    public static async Task<Release> CheckAsync(string current, CancellationToken token)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("RemoteManager");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        string json = await http.GetStringAsync(Feed, token);
        return Newest(json, current);
    }

    /// <summary>The newest v2 release in the GitHub answer that is newer than <paramref name="current"/>, or null.</summary>
    internal static Release Newest(string json, string current)
    {
        bool beta = current.Contains('-');
        Release best = null;
        using var document = JsonDocument.Parse(json);
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (item.TryGetProperty("draft", out var draft) && draft.GetBoolean()) continue;
            string tag = item.GetProperty("tag_name").GetString() ?? "";
            if (!tag.StartsWith("v2.", StringComparison.Ordinal)) continue;
            string version = tag[1..];
            if (!beta && version.Contains('-')) continue;
            if (Compare(version, current) <= 0 || (best != null && Compare(version, best.Version) <= 0)) continue;
            best = new Release(version, item.GetProperty("html_url").GetString());
        }
        return best;
    }

    /// <summary>2.0.0-beta.1 &lt; 2.0.0-beta.2 &lt; 2.0.0 &lt; 2.0.1.</summary>
    internal static int Compare(string left, string right)
    {
        var (a, aPre) = Split(left);
        var (b, bPre) = Split(right);
        for (int i = 0; i < 3; i++) if (a[i] != b[i]) return a[i].CompareTo(b[i]);
        if (aPre == null || bPre == null) return aPre == null ? (bPre == null ? 0 : 1) : -1;
        int aNumber = Number(aPre), bNumber = Number(bPre);
        return aNumber != bNumber ? aNumber.CompareTo(bNumber) : string.CompareOrdinal(aPre, bPre);
    }

    private static (int[] Parts, string Pre) Split(string version)
    {
        int dash = version.IndexOf('-');
        string main = dash < 0 ? version : version[..dash];
        var parts = main.Split('.').Select(part => int.TryParse(part, out int value) ? value : 0).Concat(new[] { 0, 0, 0 }).Take(3).ToArray();
        return (parts, dash < 0 ? null : version[(dash + 1)..]);
    }

    private static int Number(string pre) => int.TryParse(pre.Split('.').Last(), out int value) ? value : 0;
}
