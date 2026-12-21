// @purpose: Service for extracting compressed medical archives (.zip, .rar, .7z, .tar, .gz) into isolated temporary folders so DICOM files can be loaded, viewed, imported to database, or sent to PACS.
// @depends: System.IO.Compression, SharpCompress.Archives, SharpCompress.Common
// @exports: ArchiveExtractionService

using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using SharpCompress.Archives;
using SharpCompress.Common;

namespace OpenRadViewer.Core.Services;

public static class ArchiveExtractionService
{
    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".rar", ".7z", ".tar", ".gz", ".tgz"
    };

    public static string TempArchivesRoot =>
        Path.Combine(Path.GetTempPath(), "ParsecArchives");

    /// <summary>
    /// Checks whether the given file path has a supported archive extension.
    /// </summary>
    public static bool IsArchiveFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string ext = Path.GetExtension(path);
        return SupportedExtensions.Contains(ext);
    }

    /// <summary>
    /// Extracts an archive file into a unique isolated temporary folder.
    /// Returns the target directory containing the extracted files, or null if extraction failed.
    /// </summary>
    public static async Task<string?> ExtractArchiveAsync(
        string archivePath,
        IProgress<(int current, int total, string message)>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
            return null;

        string safeName = Path.GetFileNameWithoutExtension(archivePath);
        foreach (char c in Path.GetInvalidFileNameChars()) safeName = safeName.Replace(c, '_');
        if (string.IsNullOrWhiteSpace(safeName)) safeName = "Archive";

        string targetDir = Path.Combine(TempArchivesRoot, $"{safeName}_{Guid.NewGuid():N}");

        try
        {
            Directory.CreateDirectory(targetDir);

            string? gunzipped = null;
            try
            {
            await Task.Run(() =>
            {
                string ext = Path.GetExtension(archivePath).ToLowerInvariant();
                string source = archivePath;

                // .gz / .tgz: SharpCompress cannot open a gzipped tar as an archive
                // ("Cannot determine compressed stream type"), so un-gzip first.
                // A tar inside goes on to SharpCompress; anything else (x.dcm.gz) is one file.
                if (ext is ".gz" or ".tgz")
                {
                    Directory.CreateDirectory(TempArchivesRoot);
                    gunzipped = Path.Combine(TempArchivesRoot, $"gunzip_{Guid.NewGuid():N}.tmp");
                    using (var input = File.OpenRead(archivePath))
                    using (var gz = new GZipStream(input, CompressionMode.Decompress))
                    using (var output = File.Create(gunzipped))
                        gz.CopyTo(output);

                    if (!IsTar(gunzipped))
                    {
                        string inner = ext == ".tgz" ? safeName + ".tar" : Path.GetFileNameWithoutExtension(archivePath);
                        foreach (char c in Path.GetInvalidFileNameChars()) inner = inner.Replace(c, '_');
                        if (string.IsNullOrWhiteSpace(inner)) inner = "file";
                        File.Move(gunzipped, Path.Combine(targetDir, inner));
                        gunzipped = null;
                        progress?.Report((1, 1, $"Dezarhivare {Path.GetFileName(archivePath)} (1/1)..."));
                        return;
                    }
                    source = gunzipped;
                }

                // 1. Try fast native .NET ZipArchive for .zip with entry-by-entry progress
                if (ext == ".zip")
                {
                    try
                    {
                        using var zip = ZipFile.OpenRead(archivePath);
                        var validEntries = zip.Entries.Where(e => !string.IsNullOrEmpty(e.Name)).ToList();
                        int totalZip = validEntries.Count;
                        int currZip = 0;

                        foreach (var entry in validEntries)
                        {
                            if (ct.IsCancellationRequested) break;
                            string destPath = Path.Combine(targetDir, entry.FullName);
                            string? dirName = Path.GetDirectoryName(destPath);
                            if (!string.IsNullOrEmpty(dirName)) Directory.CreateDirectory(dirName);
                            entry.ExtractToFile(destPath, overwrite: true);
                            currZip++;

                            if (progress != null && (currZip % 5 == 0 || currZip == totalZip))
                            {
                                progress.Report((currZip, totalZip, $"Dezarhivare {Path.GetFileName(archivePath)} ({currZip}/{totalZip})..."));
                            }
                        }

                        if (currZip > 0) return;
                    }
                    catch (Exception zipEx)
                    {
                        Debug.WriteLine($"[ArchiveExtractionService] Native ZipArchive failed, falling back to SharpCompress: {zipEx.Message}");
                    }
                }

                // 2. Extract with SharpCompress (handles RAR, 7z, TAR, GZ, and fallback ZIP)
                using var archive = ArchiveFactory.OpenArchive(source);
                var entries = archive.Entries.Where(e => !e.IsDirectory).ToList();
                int total = entries.Count;
                int current = 0;

                var opt = new ExtractionOptions
                {
                    ExtractFullPath = true,
                    Overwrite = true
                };

                foreach (var entry in entries)
                {
                    if (ct.IsCancellationRequested) break;
                    try
                    {
                        entry.WriteToDirectory(targetDir, opt);
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[ArchiveExtractionService] Error extracting {entry.Key}: {ex.Message}");
                    }

                    current++;
                    if (progress != null && (current % 5 == 0 || current == total))
                    {
                        progress.Report((current, total, $"Dezarhivare {Path.GetFileName(archivePath)} ({current}/{total})..."));
                    }
                }
            }, ct);
            }
            finally
            {
                if (gunzipped != null) try { File.Delete(gunzipped); } catch { }
            }

            // Verify if at least one file was extracted
            if (Directory.Exists(targetDir) && Directory.EnumerateFileSystemEntries(targetDir).Any())
            {
                return targetDir;
            }

            return null;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ArchiveExtractionService] Failed to extract archive {archivePath}: {ex.Message}");
            try
            {
                if (Directory.Exists(targetDir)) Directory.Delete(targetDir, true);
            }
            catch { }
            return null;
        }
    }

    /// <summary>True when the file has the POSIX tar magic "ustar" at offset 257.</summary>
    private static bool IsTar(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            if (fs.Length < 262) return false;
            var buf = new byte[5];
            fs.Seek(257, SeekOrigin.Begin);
            return fs.Read(buf, 0, 5) == 5 && buf[0] == 'u' && buf[1] == 's' && buf[2] == 't' && buf[3] == 'a' && buf[4] == 'r';
        }
        catch { return false; }
    }

    /// <summary>
    /// Removes old temporary archive directories created by Parsec (default: older than 24 hours).
    /// </summary>
    public static void CleanOldTempArchives(int maxAgeHours = 24)
    {
        try
        {
            if (!Directory.Exists(TempArchivesRoot)) return;
            var cutoff = DateTime.Now.AddHours(-maxAgeHours);

            foreach (var dir in Directory.EnumerateDirectories(TempArchivesRoot))
            {
                try
                {
                    var di = new DirectoryInfo(dir);
                    if (di.CreationTime < cutoff && di.LastWriteTime < cutoff)
                    {
                        Directory.Delete(dir, true);
                    }
                }
                catch { }
            }
        }
        catch { }
    }

    /// <summary>
    /// Registers Windows Explorer context menu ("Open with Parsec") for .zip, .rar, and .7z
    /// in HKCU\Software\Classes\SystemFileAssociations without requiring administrator rights.
    /// </summary>
    public static void RegisterShellOpenWithContextMenus()
    {
        try
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
                exePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Parsec.exe");
            if (!File.Exists(exePath)) return;

            string[] exts = { ".zip", ".rar", ".7z", ".tar", ".gz", ".tgz" };
            foreach (var ext in exts)
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey($@"Software\Classes\SystemFileAssociations\{ext}\shell\Parsec");
                if (key != null)
                {
                    key.SetValue("", "Open with Parsec");
                    key.SetValue("Icon", $"\"{exePath}\",0");
                    using var cmdKey = key.CreateSubKey("command");
                    cmdKey?.SetValue("", $"\"{exePath}\" \"%1\"");
                }
            }
        }
        catch { }
    }
}
