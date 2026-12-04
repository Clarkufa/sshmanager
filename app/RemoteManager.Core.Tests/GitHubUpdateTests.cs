using System.Text.Json;
using RemoteManager.Files;
using Xunit;

namespace RemoteManager.Tests;

public sealed class GitHubUpdateTests
{
    private const string Apk = "RemoteManager-Android.apk";
    private const long Limit = 128L * 1024 * 1024;

    private static object Release(string tag, bool draft = false, bool prerelease = false, string asset = Apk,
        long size = 100, string digest = null, string state = "uploaded") => new
    {
        tag_name = tag, draft, prerelease,
        assets = new[] { new { name = asset, size, state, digest = digest ?? "sha256:" + new string('a', 64) } }
    };

    [Fact]
    public void StableBuildFindsNewestUsableAndroidAsset()
    {
        string feed = JsonSerializer.Serialize(new[]
        {
            Release("v2.0.5"), Release("v2.0.10-beta.1", prerelease: true),
            Release("v2.0.10", draft: true), Release("v2.0.9", asset: "SshManager.exe"),
            Release("v2.0.8", digest: "sha256:" + new string('z', 64)),
            Release("v2.0.7", size: Limit + 1), Release("v2.0.6")
        });
        var update = GitHubUpdates.Find(feed, "2.0.5", Apk, Limit);

        Assert.NotNull(update);
        Assert.Equal("2.0.6", update.Version);
        Assert.Equal("https://github.com/Clarkufa/sshmanager/releases/download/v2.0.6/" + Apk, update.Url);
    }

    [Fact]
    public void BetaCanUpdateButUnpublishedAssetCannot()
    {
        string feed = JsonSerializer.Serialize(new[]
        {
            Release("v2.1.0-beta.3", prerelease: true, state: "open"),
            Release("v2.1.0-beta.2", prerelease: true),
            Release("v2.1.0-beta.1", prerelease: true)
        });

        Assert.Equal("2.1.0-beta.2", GitHubUpdates.Find(feed, "2.1.0-beta.1", Apk, Limit)?.Version);
        Assert.Null(GitHubUpdates.Find(feed, "2.0.5", Apk, Limit));
    }

    [Fact]
    public void DigestRejectsModifiedBytes()
    {
        const string digest = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, "abc"u8.ToArray());
            GitHubUpdates.Verify(path, digest);
            File.WriteAllBytes(path, "abd"u8.ToArray());
            Assert.Throws<InvalidDataException>(() => GitHubUpdates.Verify(path, digest));
        }
        finally { File.Delete(path); }
    }
}
