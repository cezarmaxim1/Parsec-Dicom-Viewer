// @purpose: Lung Nodules (AI) queue, opened from the Database window: runs RadAI on several studies one after another without opening them, with progress on the taskbar.
// @depends: RadAiService, DatabaseRecordModel, MainViewModel, TaskbarProgress
// @exports: LungNodulesQueueWindow, LungNodulesJob

using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using OpenRadViewer.Core.Models;
using OpenRadViewer.Core.Services;
using OpenRadViewer.ViewModels;

namespace OpenRadViewer.Views;

public enum LungNodulesJobState { Waiting, Running, Done, Failed, Cancelled, Skipped }

/// <summary>One study in the queue.</summary>
public partial class LungNodulesJob : ObservableObject
{
    private static readonly Brush Muted = new SolidColorBrush(Color.FromRgb(0xA0, 0xA0, 0xA0));
    private static readonly Brush Normal = new SolidColorBrush(Color.FromRgb(0xE0, 0xE0, 0xE0));
    private static readonly Brush Good = new SolidColorBrush(Color.FromRgb(0xF5, 0xAF, 0x28));
    private static readonly Brush Bad = new SolidColorBrush(Color.FromRgb(0xEF, 0x9A, 0x9A));

    public DatabaseRecordModel Record { get; }
    public List<DatabaseSeriesRecord> Candidates { get; }
    public List<string> SeriesChoices { get; } = new();
    public string PatientName => Record.PatientName;
    public string StudyDate => DicomLoaderService.FormatDicomDate(Record.StudyDate);

    [ObservableProperty] private int _selectedSeriesIndex;
    [ObservableProperty] private string _status = string.Empty;
    [ObservableProperty] private double _percent;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEdit), nameof(StatusBrush), nameof(ProgressVisibility))]
    private LungNodulesJobState _state;

    public string ReportText { get; set; } = string.Empty;
    public bool CanEdit => State == LungNodulesJobState.Waiting && Candidates.Count > 0;
    public Visibility ProgressVisibility => State == LungNodulesJobState.Running ? Visibility.Visible : Visibility.Collapsed;
    public Brush StatusBrush => State switch
    {
        LungNodulesJobState.Done => Good,
        LungNodulesJobState.Failed => Bad,
        LungNodulesJobState.Running => Normal,
        _ => Muted
    };

    public LungNodulesJob(DatabaseRecordModel record)
    {
        Record = record;
        Candidates = RadAiService.CandidateSeries(record);
        SeriesChoices.Add("Automatic (RadAI chooses)");
        foreach (var s in Candidates)
            SeriesChoices.Add($"#{s.SeriesNumber}  {s.Description}  ({s.ImageCount} img)");
        Reset();
    }

    public void Reset()
    {
        Percent = 0;
        ReportText = string.Empty;
        if (Candidates.Count == 0)
        {
            State = LungNodulesJobState.Skipped;
            Status = "Skipped: no CT series with at least 60 images";
            return;
        }
        State = LungNodulesJobState.Waiting;
        Status = RadAiService.HasPreviousRun(Record.FolderPath) ? "Waiting (analysed before, will be replaced)" : "Waiting";
    }

    /// <summary>SeriesInstanceUID to pass to RadAI; empty lets RadAI choose.</summary>
    public string SeriesUid => SelectedSeriesIndex > 0 && SelectedSeriesIndex <= Candidates.Count
        ? Candidates[SelectedSeriesIndex - 1].SeriesInstanceUid : string.Empty;
}

public partial class LungNodulesQueueWindow : Window
{
    private static LungNodulesQueueWindow? _instance;

    private readonly MainViewModel _mainVm;
    private readonly ObservableCollection<LungNodulesJob> _jobs = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly Stopwatch _stepClock = new();
    private CancellationTokenSource? _cts;
    private LungNodulesJob? _current;
    private int _reported;

    // Expected length of the slow steps, to keep the bar moving while RadAI is silent (same as LungNodulesWindow)
    private static readonly Dictionary<int, (int next, double seconds)> SlowSteps = new()
    {
        [10] = (70, 150),
        [70] = (84, 40),
        [2] = (6, 15),
        [6] = (10, 15),
    };

    /// <summary>Adds the studies to the queue window, opening it if needed. Studies already waiting or running are not added twice.</summary>
    public static void Enqueue(MainViewModel mainVm, IEnumerable<DatabaseRecordModel> records)
    {
        if (_instance == null)
        {
            _instance = new LungNodulesQueueWindow(mainVm);
            _instance.Closed += (_, _) => _instance = null;
            _instance.Show();
        }
        _instance.Add(records);
        if (_instance.WindowState == WindowState.Minimized) _instance.WindowState = WindowState.Normal;
        _instance.Activate();
    }

    /// <summary>Brings the queue window back when it runs; false when there is none running.</summary>
    public static bool ShowIfRunning()
    {
        if (_instance == null || !_instance.IsRunning) return false;
        if (_instance.WindowState == WindowState.Minimized) _instance.WindowState = WindowState.Normal;
        _instance.Activate();
        return true;
    }

    private LungNodulesQueueWindow(MainViewModel mainVm)
    {
        InitializeComponent();
        DarkWindowHelper.ApplyDarkTitleBar(this);
        _mainVm = mainVm;
        GridJobs.ItemsSource = _jobs;
        _timer.Tick += OnTick;
        bool installed = RadAiService.IsInstalled();
        PanelMissing.Visibility = installed ? Visibility.Collapsed : Visibility.Visible;
        TxtMissing.Text = $"RadAI was not found in {RadAiService.RootFolder}. Choose its folder once from Extras > Lung Nodules (AI) in the viewer.";
        UpdateButtons();
    }

    private void Add(IEnumerable<DatabaseRecordModel> records)
    {
        foreach (var r in records)
        {
            var existing = _jobs.FirstOrDefault(j => string.Equals(j.Record.FolderPath, r.FolderPath, StringComparison.OrdinalIgnoreCase) &&
                                                     string.Equals(j.Record.StudyInstanceUid, r.StudyInstanceUid, StringComparison.Ordinal));
            if (existing == null) _jobs.Add(new LungNodulesJob(r));
            else if (existing.State != LungNodulesJobState.Waiting && existing.State != LungNodulesJobState.Running) existing.Reset();
        }
        UpdateOverall();
        UpdateButtons();
    }

    private bool IsRunning => _cts != null;

    /// <summary>True while the queue works, also between two studies.</summary>
    public static bool IsQueueRunning => _instance?.IsRunning == true;

    private void UpdateButtons()
    {
        bool anyWaiting = _jobs.Any(j => j.State == LungNodulesJobState.Waiting);
        BtnStart.Visibility = IsRunning ? Visibility.Collapsed : Visibility.Visible;
        BtnStart.IsEnabled = anyWaiting && RadAiService.IsInstalled();
        BtnStop.Visibility = IsRunning ? Visibility.Visible : Visibility.Collapsed;
        var sel = GridJobs.SelectedItem as LungNodulesJob;
        BtnRemove.IsEnabled = sel != null && sel.State != LungNodulesJobState.Running;
        BtnCopy.IsEnabled = sel != null && sel.ReportText.Length > 0;
    }

    private async void OnStart(object sender, RoutedEventArgs e)
    {
        if (IsRunning) return;
        if (!double.TryParse(TxtThreshold.Text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double threshold) ||
            threshold < 0.05 || threshold > 0.95)
        {
            MessageBox.Show(this, "Enter a detection threshold between 0.05 and 0.95 (default 0.5).", "Lung Nodules",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        string? risk = CmbRisk.SelectedIndex switch { 1 => "mic", 2 => "mare", _ => null };

        _cts = new CancellationTokenSource();
        CmbRisk.IsEnabled = TxtThreshold.IsEnabled = false;
        UpdateButtons();
        _timer.Start();
        int done = 0, failed = 0;
        try
        {
            // Studies added while the queue runs are picked up too
            while (!_cts.IsCancellationRequested && _jobs.FirstOrDefault(j => j.State == LungNodulesJobState.Waiting) is { } job)
            {
                await RunJobAsync(job, risk, threshold, _cts.Token);
                if (job.State == LungNodulesJobState.Done) done++;
                else if (job.State == LungNodulesJobState.Failed) failed++;
            }
        }
        finally
        {
            _timer.Stop();
            _cts.Dispose();
            _cts = null;
            _current = null;
            CmbRisk.IsEnabled = TxtThreshold.IsEnabled = true;
            TaskbarProgress.Set(null);
            UpdateOverall();
            UpdateButtons();
        }
        _mainVm.StatusMessage = $"Lung Nodules: {done} studies analysed" + (failed > 0 ? $", {failed} failed." : ".");
    }

    private async Task RunJobAsync(LungNodulesJob job, string? risk, double threshold, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(job.Record.FolderPath) || !Directory.Exists(job.Record.FolderPath))
        {
            job.State = LungNodulesJobState.Failed;
            job.Status = "Failed: study folder not found";
            return;
        }

        _current = job;
        _reported = 0;
        _stepClock.Restart();
        job.Percent = 0;
        job.State = LungNodulesJobState.Running;
        job.Status = "Starting RadAI...";
        var clock = Stopwatch.StartNew();
        var options = new RadAiRunOptions
        {
            StudyFolder = job.Record.FolderPath,
            SeriesInstanceUid = job.SeriesUid,
            Risk = risk,
            Threshold = threshold
        };
        var progress = new Progress<(int percent, string step)>(p =>
        {
            if (p.percent < 0)
            {
                job.Status = p.step;
                return;
            }
            if (p.percent != _reported) _stepClock.Restart();
            _reported = Math.Max(_reported, p.percent);
            job.Percent = Math.Max(job.Percent, _reported);
            if (p.step.Length > 0) job.Status = $"{LungNodulesWindow.TranslateStep(p.step)}  {_reported}%";
            UpdateOverall();
        });

        RadAiResult? result = null;
        try
        {
            result = await Task.Run(() => RadAiService.RunAsync(options, progress, ct));
        }
        catch (OperationCanceledException)
        {
            job.State = LungNodulesJobState.Cancelled;
            job.Status = "Stopped";
            return;
        }
        catch (Exception ex)
        {
            job.State = LungNodulesJobState.Failed;
            job.Status = $"Failed: {ex.Message}";
            return;
        }

        if (!result.Success)
        {
            string last = result.ErrorText.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim() ?? "RadAI stopped with an error";
            job.State = LungNodulesJobState.Failed;
            job.Status = $"Failed: {last}";
            job.ReportText = result.ErrorText;
            return;
        }

        job.ReportText = result.ReportText;
        int nodules = Regex.Matches(result.ReportText, @"^N\d+\s", RegexOptions.Multiline).Count;
        int weak = Regex.Match(result.ReportText, @"Candidati sub prag[^\r\n]*") is { Success: true } m ? Regex.Matches(m.Value, @"\bC\d+\b").Count : 0;
        job.Percent = 100;
        job.State = LungNodulesJobState.Done;
        job.Status = $"Done in {(int)clock.Elapsed.TotalMinutes}:{clock.Elapsed.Seconds:00}: " +
                     (nodules == 0 ? "no nodule above the threshold" : nodules == 1 ? "1 nodule" : $"{nodules} nodules") +
                     (weak > 0 ? $", {weak} under the threshold" : string.Empty);
        if (GridJobs.SelectedItem == job) ShowReport(job);

        // The record in the Database lists the new AI series
        if (result.AiSeriesFolder != null)
        {
            string aiFolder = result.AiSeriesFolder, studyUid = job.Record.StudyInstanceUid;
            try { await Task.Run(() => RadAiService.AttachToDatabase(studyUid, aiFolder)); }
            catch { }
        }

        // When the study is open in the viewer, its AI series appears there at once
        if (result.AiSeriesFolder != null && FindOpenSeries(job, result.AiSeriesFolder) is { } source)
        {
            try { await _mainVm.AddDerivedSeriesAfterAsync(result.AiSeriesFolder, source); }
            catch { }
        }
    }

    private SeriesModel? FindOpenSeries(LungNodulesJob job, string aiFolder)
    {
        var series = _mainVm.Patients.SelectMany(p => p.Studies)
            .Where(st => string.Equals(st.StudyInstanceUid, job.Record.StudyInstanceUid, StringComparison.Ordinal))
            .SelectMany(st => st.Series).ToList();
        if (series.Count == 0) return null;
        if (job.SeriesUid.Length > 0) return series.FirstOrDefault(s => s.SeriesInstanceUid == job.SeriesUid);
        var m = Regex.Match(Path.GetFileName(aiFolder.TrimEnd('\\')), @"RadAI_AI_S(\d+)$");
        return m.Success && int.TryParse(m.Groups[1].Value, out int number)
            ? series.FirstOrDefault(s => s.SeriesNumber == number && !s.SeriesDescription.Contains("Lung Nodules", StringComparison.OrdinalIgnoreCase))
            : null;
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_current is { State: LungNodulesJobState.Running } job && SlowSteps.TryGetValue(_reported, out var slow))
        {
            double span = slow.next - _reported - 1;
            double creep = Math.Min(span, span * _stepClock.Elapsed.TotalSeconds / slow.seconds);
            job.Percent = Math.Max(job.Percent, _reported + creep);
        }
        UpdateOverall();
    }

    private void UpdateOverall()
    {
        var counted = _jobs.Where(j => j.State != LungNodulesJobState.Skipped).ToList();
        int finished = counted.Count(j => j.State is LungNodulesJobState.Done or LungNodulesJobState.Failed or LungNodulesJobState.Cancelled);
        int total = counted.Count;
        double fraction = total == 0 ? 0 : (finished + (_current?.State == LungNodulesJobState.Running ? _current.Percent / 100.0 : 0)) / total;
        PbOverall.Value = fraction;
        if (IsRunning)
        {
            int position = Math.Min(finished + 1, total);
            TxtOverall.Text = $"Study {position} of {total}";
            Title = $"{(int)(fraction * 100)}% - Lung Nodules (AI) - queue";
            TaskbarProgress.Set(fraction);
            _mainVm.IsAiRunning = true;
            _mainVm.AiProgressPercent = fraction * 100;
            _mainVm.AiProgressText = total > 1
                ? $"Lung Nodules {position}/{total}: {(int)(_current?.Percent ?? 0)}%"
                : $"Lung Nodules: {(int)(_current?.Percent ?? 0)}%";
        }
        else
        {
            int waiting = counted.Count(j => j.State == LungNodulesJobState.Waiting);
            TxtOverall.Text = total == 0 ? string.Empty : $"{finished} of {total} finished, {waiting} waiting";
            Title = "Lung Nodules (AI) - queue";
            _mainVm.IsAiRunning = false;
        }
    }

    private void OnJobSelected(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (GridJobs.SelectedItem is LungNodulesJob job) ShowReport(job);
        UpdateButtons();
    }

    private void ShowReport(LungNodulesJob job)
    {
        TxtReport.Text = job.ReportText.Length > 0 ? job.ReportText : job.Status;
        BtnCopy.IsEnabled = job.ReportText.Length > 0;
    }

    private void OnCopyReport(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(TxtReport.Text);
            _mainVm.StatusMessage = "Lung Nodules report copied to the clipboard.";
        }
        catch { }
    }

    private void OnRemove(object sender, RoutedEventArgs e)
    {
        if (GridJobs.SelectedItem is LungNodulesJob job && job.State != LungNodulesJobState.Running) _jobs.Remove(job);
        UpdateOverall();
        UpdateButtons();
    }

    private void OnStop(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        if (_current != null) _current.Status = "Stopping...";
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        // When Parsec closes, MainWindow has already asked and stopped RadAI
        if (IsRunning && !RadAiService.IsStopped)
        {
            var answer = MessageBox.Show(this, "RadAI is still running. Stop it and close the queue?", "Lung Nodules",
                MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
            _cts?.Cancel();
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        TaskbarProgress.Set(null);
        base.OnClosed(e);
    }
}
