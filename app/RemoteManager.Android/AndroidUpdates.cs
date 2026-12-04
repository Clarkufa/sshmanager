using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Database;
using Android.OS;
using RemoteManager.Files;
using Uri = Android.Net.Uri;

namespace RemoteManager.Mobile;

internal static class AndroidUpdates
{
    internal const string Asset = "RemoteManager-Android.apk";
    internal const long MaximumSize = 128L * 1024 * 1024;
    internal const string Mime = "application/vnd.android.package-archive";

    internal static string CacheFile(Context context) => Path.Combine(context.CacheDir!.AbsolutePath, "updates", Asset);

    internal static PackageInfo ReadPackage(Context context, string path = null)
    {
        var manager = context.PackageManager!;
        var flags = OperatingSystem.IsAndroidVersionAtLeast(28) ? PackageInfoFlags.SigningCertificates : PackageInfoFlags.Signatures;
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            using var options = PackageManager.PackageInfoFlags.Of((long)flags)!;
            return path == null ? manager.GetPackageInfo(context.PackageName!, options) : manager.GetPackageArchiveInfo(path, options);
        }
        return path == null ? manager.GetPackageInfo(context.PackageName!, flags) : manager.GetPackageArchiveInfo(path, flags);
    }

    private static long VersionCode(PackageInfo package) =>
        OperatingSystem.IsAndroidVersionAtLeast(28) ? package.LongVersionCode : package.VersionCode;

    private static byte[][] Signers(PackageInfo package) =>
        (OperatingSystem.IsAndroidVersionAtLeast(28) ? package.SigningInfo?.GetApkContentsSigners() : package.Signatures)?
        .Select(signature => signature.ToByteArray()!).ToArray() ?? [];

    internal static void VerifyPackage(Context context, string path, string version)
    {
        using var candidate = ReadPackage(context, path);
        using var current = ReadPackage(context);
        if (candidate == null || current == null || candidate.PackageName != context.PackageName)
            throw new InvalidDataException("Пакет обновления не соответствует Remote Manager.");
        if (candidate.VersionName != version || VersionCode(candidate) <= VersionCode(current))
            throw new InvalidDataException("Версия APK не соответствует обновлению.");
        byte[][] expected = Signers(current), found = Signers(candidate);
        if (expected.Length == 0 || expected.Length != found.Length ||
            !expected.All(certificate => found.Any(other => certificate.AsSpan().SequenceEqual(other))))
            throw new InvalidDataException("Подпись APK отличается от установленной сборки.");
    }

    internal static async Task<string> PrepareAsync(Context context, GitHubUpdates.Update release,
        IProgress<int> progress, CancellationToken token)
    {
        string ready = CacheFile(context);
        Directory.CreateDirectory(Path.GetDirectoryName(ready)!);
        if (File.Exists(ready))
        {
            try
            {
                GitHubUpdates.Verify(ready, release.Digest);
                VerifyPackage(context, ready, release.Version);
                return ready;
            }
            catch (InvalidDataException) { File.Delete(ready); }
        }
        // Keep the extension .apk for Android's archive parser.
        string partial = Path.Combine(Path.GetDirectoryName(ready)!, Guid.NewGuid().ToString("N") + ".apk");
        try
        {
            await GitHubUpdates.DownloadAsync(release, partial, progress, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            VerifyPackage(context, partial, release.Version);
            File.Move(partial, ready, overwrite: true);
            return ready;
        }
        finally { File.Delete(partial); }
    }
}

/// <summary>Shares the verified APK with Android's package installer via a read-only URI grant.</summary>
[ContentProvider(new[] { Authority }, Exported = false, GrantUriPermissions = true)]
public sealed class UpdateApkProvider : ContentProvider
{
    private const string Authority = "io.github.clarkufa.remotemanager.update";
    internal static Uri Downloaded => Uri.Parse("content://" + Authority + "/" + AndroidUpdates.Asset)!;

    public override bool OnCreate() => true;

    public override string GetType(Uri uri) => Valid(uri) ? AndroidUpdates.Mime : null;

    public override ParcelFileDescriptor OpenFile(Uri uri, string mode)
    {
        if (mode != "r" || !Valid(uri)) throw new Java.IO.FileNotFoundException();
        using var file = new Java.IO.File(AndroidUpdates.CacheFile(Context!));
        return ParcelFileDescriptor.Open(file, ParcelFileMode.ReadOnly)!;
    }

    private static bool Valid(Uri uri) => uri.Authority == Authority && uri.Path == "/" + AndroidUpdates.Asset;

    public override ICursor Query(Uri uri, string[] projection, string selection, string[] selectionArgs, string sortOrder)
    {
        if (!Valid(uri)) return null;
        projection ??= [global::Android.Provider.IOpenableColumns.DisplayName, global::Android.Provider.IOpenableColumns.Size];
        var cursor = new MatrixCursor(projection);
        var row = cursor.NewRow()!;
        foreach (string column in projection)
        {
            if (column == global::Android.Provider.IOpenableColumns.DisplayName) row.Add(new Java.Lang.String(AndroidUpdates.Asset));
            else if (column == global::Android.Provider.IOpenableColumns.Size)
                row.Add(Java.Lang.Long.ValueOf(new FileInfo(AndroidUpdates.CacheFile(Context!)).Length));
            else row.Add(null);
        }
        return cursor;
    }

    public override Uri Insert(Uri uri, ContentValues values) => throw new Java.Lang.UnsupportedOperationException();
    public override int Update(Uri uri, ContentValues values, string selection, string[] selectionArgs) => throw new Java.Lang.UnsupportedOperationException();
    public override int Delete(Uri uri, string selection, string[] selectionArgs) => throw new Java.Lang.UnsupportedOperationException();
}
