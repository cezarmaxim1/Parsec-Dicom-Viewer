// @purpose: Runs the external RadAI lung-nodule pipeline (F:\RadAI\Torace\noduli.py) on one CT series and reports progress; one run at a time.
// @depends: System.Diagnostics, OpenRadViewer.Core.Models
// @exports: RadAiService, RadAiRunOptions, RadAiResult

using System.Diagnostics;
using System.IO;
using System.Text;
using OpenRadViewer.Core.Models;

namespace OpenRadViewer.Core.Services;

public sealed class RadAiRunOptions
{
    public string StudyFolder { get; init; } = string.Empty;
    /// <summary>Series to analyse; empty lets RadAI choose the thinnest suitable axial CT series itself.</summary>
    public string SeriesInstanceUid { get; init; } = string.Empty;
    /// <summary>"mic", "mare", or null for both Fleischner variants.</summary>
    public string? Risk { get; init; }
    public double Threshold { get; init; } = 0.5;
}

public sealed class RadAiResult
{
    public bool Success { get; init; }
    public string ReportText { get; init; } = string.Empty;
    public string? OutputFolder { get; init; }
    /// <summary>Folder with the AI series copied next to the study, or null when no nodule was found.</summary>
    public string? AiSeriesFolder { get; init; }
    public string ErrorText { get; init; } = string.Empty;
}

/// <summary>
/// Local-only integration with RadAI. RadAI is a separate Python project with its own environment and models;
/// the feature is offered only where it is installed. Patient data never leaves the computer.
/// </summary>
public static class RadAiService
{
    /// <summary>Only one RadAI run at a time: two at once would share the GPU and both be slower.</summary>
    private static readonly SemaphoreSlim RunLock = new(1, 1);

    private static readonly object ProcessLock = new();
    private static Process? _process;

    /// <summary>True while a RadAI process runs.</summary>
    public static bool IsRunning { get { lock (ProcessLock) return _process != null; } }

    /// <summary>True after <see cref="StopForExit"/>: Parsec is closing and no new analysis may start.</summary>
    public static bool IsStopped { get; private set; }

    /// <summary>
    /// Kills RadAI when Parsec closes. It does not go through the cancellation token, because the process could end
    /// before that takes effect and leave Python running alone.
    /// </summary>
    public static void StopForExit()
    {
        lock (ProcessLock)
        {
            IsStopped = true;
            try { _process?.Kill(entireProcessTree: true); } catch { }
        }
    }

    private static readonly System.Text.RegularExpressions.Regex NotForRadAi = new(
        @"bone|\bos\b|\bcor|\bsag|mip|scout|topo|monitor|prep|dose|screen|lung nodules",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static readonly string PathFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Parsec", "radai_path.txt");

    /// <summary>RadAI root folder (contains .venv and Torace). Saved in %AppData%\Parsec\radai_path.txt, default F:\RadAI.</summary>
    public static string RootFolder
    {
        get
        {
            try
            {
                if (File.Exists(PathFile))
                {
                    string saved = File.ReadAllText(PathFile).Trim();
                    if (!string.IsNullOrWhiteSpace(saved)) return saved;
                }
            }
            catch { }
            // C:\RadAI on the clinical PC, F:\RadAI on the laptop; the first one installed wins
            foreach (string candidate in new[] { @"C:\RadAI", @"F:\RadAI" })
            {
                if (IsInstalled(candidate)) return candidate;
            }
            return @"C:\RadAI";
        }
        set
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(PathFile)!);
                File.WriteAllText(PathFile, value ?? string.Empty);
            }
            catch { }
        }
    }

    public static string PythonExe => Path.Combine(RootFolder, ".venv", "Scripts", "python.exe");
    public static string ScriptPath => Path.Combine(RootFolder, "Torace", "noduli.py");

    public static bool IsInstalled(string? root = null)
    {
        string r = root ?? RootFolder;
        return File.Exists(Path.Combine(r, ".venv", "Scripts", "python.exe")) && File.Exists(Path.Combine(r, "Torace", "noduli.py"));
    }

    /// <summary>
    /// Thin axial CT series of the study that RadAI can analyse, best first, using RadAI's own rules:
    /// axial, at least 60 images, at most 2.5 mm, no bone / MIP / reformat / scout, thinnest first, lung kernel last.
    /// </summary>
    public static List<SeriesModel> CandidateSeries(StudyModel study)
    {
        var bad = NotForRadAi;
        var lungKernel = new System.Text.RegularExpressions.Regex(@"lung|pulm|plaman", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        return study.Series
            .Where(s => string.Equals(s.Modality, "CT", StringComparison.OrdinalIgnoreCase) && s.Slices.Count >= 60)
            .Where(s => IsAxial(s.Slices[0]) && s.Slices[0].SliceThickness > 0 && s.Slices[0].SliceThickness <= 2.5)
            .Where(s => !bad.IsMatch(s.SeriesDescription ?? string.Empty))
            .OrderBy(s => lungKernel.IsMatch(s.SeriesDescription ?? string.Empty) ? 1 : 0)
            .ThenBy(s => s.Slices[0].SliceThickness)
            .ThenByDescending(s => s.Slices.Count)
            .ToList();
    }

    /// <summary>
    /// Series of a Database record that RadAI may analyse: CT, at least 60 images, no bone / MIP / reformat / scout.
    /// The record stores no slice thickness or orientation, so RadAI checks those itself when it runs.
    /// </summary>
    public static List<DatabaseSeriesRecord> CandidateSeries(DatabaseRecordModel record) =>
        record.Series
            .Where(s => string.Equals(s.Modality, "CT", StringComparison.OrdinalIgnoreCase) && s.ImageCount >= 60)
            .Where(s => !NotForRadAi.IsMatch(s.Description ?? string.Empty))
            .OrderBy(s => s.SeriesNumber)
            .ToList();

    /// <summary>True when RadAI already wrote an AI series into the study folder.</summary>
    public static bool HasPreviousRun(string? studyFolder)
    {
        try
        {
            return !string.IsNullOrWhiteSpace(studyFolder) && Directory.Exists(studyFolder) &&
                   Directory.EnumerateDirectories(studyFolder, "RadAI_AI_S*").Any();
        }
        catch { return false; }
    }

    /// <summary>
    /// When the analysed study is in the local Database, makes sure its AI series is in the record's folder too (a study
    /// opened from PACS is analysed in the PACS cache) and lists it in the record. Reads and copies files: call off the UI thread.
    /// Returns true when the Database record changed.
    /// </summary>
    public static bool AttachToDatabase(string studyInstanceUid, string? aiSeriesFolder)
    {
        if (string.IsNullOrWhiteSpace(aiSeriesFolder) || !Directory.Exists(aiSeriesFolder)) return false;
        var record = DatabaseService.GetRecord(studyInstanceUid);
        if (record == null || string.IsNullOrWhiteSpace(record.FolderPath) || !Directory.Exists(record.FolderPath)) return false;

        string recordRoot = Path.GetFullPath(record.FolderPath).TrimEnd('\\') + "\\";
        string source = Path.GetFullPath(aiSeriesFolder).TrimEnd('\\');
        if (!source.StartsWith(recordRoot, StringComparison.OrdinalIgnoreCase))
        {
            string target = Path.Combine(record.FolderPath, Path.GetFileName(source));
            Directory.CreateDirectory(target);
            foreach (var old in Directory.GetFiles(target, "AI*.dcm")) File.Delete(old);
            foreach (var f in Directory.GetFiles(source, "AI*.dcm")) File.Copy(f, Path.Combine(target, Path.GetFileName(f)), true);
        }
        return DatabaseService.SyncRadAiSeries(record.StudyInstanceUid);
    }

    private static bool IsAxial(DicomSliceModel slice)
    {
        var o = slice.ImageOrientationPatient;
        if (o == null || o.Length < 6) return true;
        double nz = Math.Abs(o[0] * o[4] - o[1] * o[3]);
        return nz > 0.8;
    }

    /// <summary>Deepest folder that contains every file of the study, passed to RadAI as the study folder.</summary>
    public static string? StudyFolderOf(StudyModel study)
    {
        var dirs = study.Series.SelectMany(s => s.Slices).Select(sl => Path.GetDirectoryName(sl.FilePath))
            .Where(d => !string.IsNullOrWhiteSpace(d)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (dirs.Count == 0) return null;
        string common = dirs[0]!;
        foreach (var d in dirs.Skip(1))
        {
            while (!d!.StartsWith(common.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase) &&
                   !string.Equals(d, common, StringComparison.OrdinalIgnoreCase))
            {
                string? parent = Path.GetDirectoryName(common);
                if (parent == null) return null;
                common = parent;
            }
        }
        return common;
    }

    /// <summary>
    /// Runs noduli.py and reports "@@PROGRESS" lines as (percent, step text). Cancelling kills the Python process.
    /// Call from a background thread or await; nothing runs on the UI thread.
    /// Runs are serialized: while another one is running, progress reports (-1, "Waiting for ...").
    /// </summary>
    public static async Task<RadAiResult> RunAsync(RadAiRunOptions opt, IProgress<(int percent, string step)> progress, CancellationToken ct)
    {
        if (!RunLock.Wait(0))
        {
            progress.Report((-1, "Waiting for the other RadAI analysis to finish"));
            await RunLock.WaitAsync(ct);
        }
        try
        {
            return await RunLockedAsync(opt, progress, ct);
        }
        finally
        {
            RunLock.Release();
        }
    }

    private static async Task<RadAiResult> RunLockedAsync(RadAiRunOptions opt, IProgress<(int percent, string step)> progress, CancellationToken ct)
    {
        var args = new StringBuilder();
        args.Append('"').Append(ScriptPath).Append("\" \"").Append(opt.StudyFolder.TrimEnd('\\')).Append('"');
        if (!string.IsNullOrWhiteSpace(opt.SeriesInstanceUid)) args.Append(" --series-uid ").Append(opt.SeriesInstanceUid);
        args.Append(" --prag ").Append(opt.Threshold.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (!string.IsNullOrWhiteSpace(opt.Risk)) args.Append(" --risc ").Append(opt.Risk);

        var psi = new ProcessStartInfo
        {
            FileName = PythonExe,
            Arguments = args.ToString(),
            WorkingDirectory = Path.Combine(RootFolder, "Torace"),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        psi.Environment["PYTHONUNBUFFERED"] = "1";

        string? outputFolder = null, aiFolder = null;
        var errTail = new Queue<string>();
        using var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };

        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            string line = e.Data;
            if (line.StartsWith("@@PROGRESS ", StringComparison.Ordinal))
            {
                var parts = line.Substring(11).Split(' ', 2);
                if (int.TryParse(parts[0], out int pct)) progress.Report((pct, parts.Length > 1 ? parts[1] : string.Empty));
            }
            else if (line.StartsWith("@@RESULT ", StringComparison.Ordinal)) outputFolder = line.Substring(9).Trim();
            else if (line.StartsWith("@@AISERIES ", StringComparison.Ordinal)) aiFolder = line.Substring(11).Trim();
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            lock (errTail)
            {
                errTail.Enqueue(e.Data);
                while (errTail.Count > 15) errTail.Dequeue();
            }
        };

        lock (ProcessLock)
        {
            if (IsStopped) throw new OperationCanceledException();
            proc.Start();
            _process = proc;
        }

        try
        {
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            await proc.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw;
        }
        finally
        {
            lock (ProcessLock) _process = null;
        }
        if (IsStopped) throw new OperationCanceledException();

        string report = string.Empty;
        if (outputFolder != null)
        {
            try { report = await File.ReadAllTextAsync(Path.Combine(outputFolder, "raport.txt"), Encoding.UTF8, CancellationToken.None); }
            catch { }
        }

        string errors;
        lock (errTail) errors = string.Join(Environment.NewLine, errTail);
        return new RadAiResult
        {
            Success = proc.ExitCode == 0 && outputFolder != null,
            ReportText = report,
            OutputFolder = outputFolder,
            AiSeriesFolder = aiFolder,
            ErrorText = errors
        };
    }
}
