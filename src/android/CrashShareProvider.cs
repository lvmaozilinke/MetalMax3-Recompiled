using Android.Content;
using Android.Database;
using Android.OS;
using Android.Provider;
using AndroidNetUri = Android.Net.Uri;

namespace MetalMax3.Android;

/// <summary>
/// Read-only <see cref="ContentProvider"/> exposing crash report bundles under
/// <c>AndroidPaths.LogDir/crashes</c> so Android's Share Sheet (QQ, WeChat, email, etc.)
/// can read the zip without requiring storage permissions or AndroidX FileProvider.
/// </summary>
[ContentProvider(new[] { Authority }, Exported = false, GrantUriPermissions = true)]
public sealed class CrashShareProvider : ContentProvider
{
    public const string Authority = "io.github.mm3recomp.android.crashprovider";

    /// <summary>Builds a content URI for a crash report file inside the <c>crashes</c> directory.</summary>
    public static AndroidNetUri GetUriForFile(string fileName)
    {
        string safeName = Path.GetFileName(fileName);
        return AndroidNetUri.Parse($"content://{Authority}/{AndroidNetUri.Encode(safeName)}")!;
    }

    public override bool OnCreate() => true;

    public override string? GetType(AndroidNetUri uri)
    {
        string? name = ResolveFile(uri)?.Name;
        if (name is not null && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            return "application/zip";
        }

        return "text/plain";
    }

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
            throw new Java.IO.FileNotFoundException($"Crash report not found: {uri}");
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

            // Reject traversal attempts or nested paths strictly.
            if (rawSegment.Contains("..", StringComparison.Ordinal) ||
                rawSegment.Contains('/') ||
                rawSegment.Contains('\\'))
            {
                return null;
            }

            string logDir = AndroidPaths.LogDir;
            if (string.IsNullOrWhiteSpace(logDir) && Context?.FilesDir?.AbsolutePath is string filesDir)
            {
                logDir = Path.Combine(filesDir, "logs");
            }

            if (string.IsNullOrWhiteSpace(logDir))
            {
                return null;
            }

            string crashesRoot = Path.GetFullPath(Path.Combine(logDir, CrashReporter.CrashesDirName));
            if (!crashesRoot.EndsWith(Path.DirectorySeparatorChar))
            {
                crashesRoot += Path.DirectorySeparatorChar;
            }

            string candidate = Path.GetFullPath(Path.Combine(crashesRoot, rawSegment));
            if (!candidate.StartsWith(crashesRoot, StringComparison.Ordinal))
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
