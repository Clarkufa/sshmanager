using Android.App;
using Android.Content;
using Android.Database;
using Android.OS;
using Android.Provider;
using SshManager;
using Uri = Android.Net.Uri;

namespace RemoteManager.Mobile;

/// <summary>Shares a single password-free .rdp document through a temporary Android URI grant.</summary>
[ContentProvider(new[] { Authority }, Exported = false, GrantUriPermissions = true)]
public sealed class RdpDocumentProvider : ContentProvider
{
    private const string Authority = "io.github.clarkufa.remotemanager.rdp";
    internal const string Mime = "application/x-rdp";

    internal static Uri Prepare(Context context, RdpProfile profile)
    {
        string directory = Root(context);
        Directory.CreateDirectory(directory);
        foreach (var old in new DirectoryInfo(directory).EnumerateFiles("*.rdp"))
        {
            if (old.LastWriteTimeUtc >= DateTime.UtcNow.AddDays(-1)) continue;
            try { old.Delete(); } catch (IOException) { }
        }
        string id = Guid.NewGuid().ToString("N");
        profile.Export(Path.Combine(directory, id + ".rdp"));
        return new Uri.Builder().Scheme("content")!.Authority(Authority)!.AppendPath(id)!
            .AppendPath(profile.Name + ".rdp")!.Build()!;
    }

    private static string Root(Context context) => Path.Combine(context.CacheDir!.AbsolutePath, "rdp-documents");

    private string Resolve(Uri uri)
    {
        var segments = uri.PathSegments;
        if (uri.Authority != Authority || segments?.Count != 2 || !Guid.TryParseExact(segments[0], "N", out _))
            throw new Java.IO.FileNotFoundException();
        return Path.Combine(Root(Context!), segments[0] + ".rdp");
    }

    public override bool OnCreate() => true;

    public override string GetType(Uri uri)
    {
        Resolve(uri);
        return Mime;
    }

    public override ParcelFileDescriptor OpenFile(Uri uri, string mode)
    {
        if (mode != "r") throw new Java.IO.FileNotFoundException();
        using var file = new Java.IO.File(Resolve(uri));
        return ParcelFileDescriptor.Open(file, ParcelFileMode.ReadOnly)!;
    }

    public override ICursor Query(Uri uri, string[] projection, string selection, string[] selectionArgs, string sortOrder)
    {
        string path = Resolve(uri);
        projection ??= [IOpenableColumns.DisplayName, IOpenableColumns.Size];
        var cursor = new MatrixCursor(projection);
        var row = cursor.NewRow()!;
        foreach (string column in projection)
        {
            if (column == IOpenableColumns.DisplayName) row.Add(new Java.Lang.String(uri.LastPathSegment));
            else if (column == IOpenableColumns.Size) row.Add(Java.Lang.Long.ValueOf(new FileInfo(path).Length));
            else row.Add(null);
        }
        return cursor;
    }

    public override Uri Insert(Uri uri, ContentValues values) => throw new Java.Lang.UnsupportedOperationException();
    public override int Update(Uri uri, ContentValues values, string selection, string[] selectionArgs) => throw new Java.Lang.UnsupportedOperationException();
    public override int Delete(Uri uri, string selection, string[] selectionArgs) => throw new Java.Lang.UnsupportedOperationException();
}
