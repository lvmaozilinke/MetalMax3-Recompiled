using Android.Content;
using Android.Database;
using Android.OS;
using Android.Provider;
using AndroidNetUri = Android.Net.Uri;

namespace MetalMax3.Android;

/// <summary>
/// Read-only <see cref="ContentProvider"/> exposing exported <c>.sav</c> and <c>.mm3state</c> files under
/// <c>files/shared_saves</c> so Android's Share Sheet (QQ, WeChat, email, etc.) can read them without
/// storage permissions or AndroidX FileProvider.
/// </summary>
[ContentProvider(new[] { Authority }, Exported = false, GrantUriPermissions = true)]
public sealed class SaveShareProvider : ContentProvider
{
    public const string Authority = "io.github.mm3recomp.android.saveprovider";
    public const string SharedSavesDirName = "shared_saves";

    public static string GetSharedSavesDir(Context? context = null)
    {
        string root = AndroidPaths.DataDir;
        if (string.IsNullOrWhiteSpace(root) && context?.FilesDir?.AbsolutePath is string filesDir)
        {
            root = filesDir;
        }

        string dir = Path.Combine(root, SharedSavesDirName);
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static AndroidNetUri GetUriForFile(string fileName)
    {
        string safeName = Path.GetFileName(fileName);
        return AndroidNetUri.Parse($"content://{Authority}/{AndroidNetUri.Encode(safeName)}")!;
    }

    public override bool OnCreate() => true;

    public override string? GetType(AndroidNetUri uri) => "application/octet-stream";

    public override ICursor? Query(
        AndroidNetUri uri,
        string[]? projection,
        string? selection,
        string[]? selectionArgs,
        string? sortOrder)
    {
        FileInfo? file = ResolveFile(uri);
        if (file is null || !file.Exists)
        {
            return null;
        }

        string[] cols = projection is { Length: > 0 }
            ? projection
            : [OpenableColumns.DisplayName, OpenableColumns.Size];

        var cursor = new MatrixCursor(cols, 1);
        var values = new Java.Lang.Object[cols.Length];
        for (int i = 0; i < cols.Length; i++)
        {
            if (cols[i] == OpenableColumns.DisplayName)
            {
                values[i] = new Java.Lang.String(file.Name);
            }
            else if (cols[i] == OpenableColumns.Size)
            {
                values[i] = new Java.Lang.Long(file.Length);
            }
            else
            {
                values[i] = new Java.Lang.String("");
            }
        }

        cursor.AddRow(values);
        return cursor;
    }

    public override ParcelFileDescriptor? OpenFile(AndroidNetUri uri, string mode)
    {
        FileInfo? file = ResolveFile(uri);
        if (file is null || !file.Exists)
        {
            throw new Java.IO.FileNotFoundException($"Shared save not found: {uri}");
        }

        return ParcelFileDescriptor.Open(
            new Java.IO.File(file.FullName),
            ParcelFileMode.ReadOnly);
    }

    public override AndroidNetUri? Insert(AndroidNetUri uri, ContentValues? values) => null;

    public override int Delete(AndroidNetUri uri, string? selection, string[]? selectionArgs) => 0;

    public override int Update(AndroidNetUri uri, ContentValues? values, string? selection, string[]? selectionArgs) => 0;

    private FileInfo? ResolveFile(AndroidNetUri uri)
    {
        try
        {
            string? rawSegment = uri.LastPathSegment;
            if (string.IsNullOrWhiteSpace(rawSegment))
            {
                return null;
            }

            if (rawSegment.Contains("..", StringComparison.Ordinal) ||
                rawSegment.Contains('/') ||
                rawSegment.Contains('\\'))
            {
                return null;
            }

            string dir = Path.GetFullPath(GetSharedSavesDir(Context));
            if (!dir.EndsWith(Path.DirectorySeparatorChar))
            {
                dir += Path.DirectorySeparatorChar;
            }

            string candidate = Path.GetFullPath(Path.Combine(dir, rawSegment));
            if (!candidate.StartsWith(dir, StringComparison.Ordinal))
            {
                return null;
            }

            return new FileInfo(candidate);
        }
        catch
        {
            return null;
        }
    }
}
