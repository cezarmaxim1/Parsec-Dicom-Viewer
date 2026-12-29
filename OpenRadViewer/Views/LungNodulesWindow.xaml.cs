// @purpose: Lung Nodules (AI) dialog: picks the CT series and Fleischner risk, runs RadAI with a progress bar (also on the taskbar), then adds the AI series and shows the report.
// @depends: RadAiService, MainViewModel, StudyModel
// @exports: LungNodulesWindow

using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using OpenRadViewer.Core.Models;
using OpenRadViewer.Core.Services;
using OpenRadViewer.ViewModels;

namespace OpenRadViewer.Views;

public partial class LungNodulesWindow : Window
{
    private readonly MainViewModel _mainVm;
    private readonly StudyModel _study;
    private readonly List<SeriesModel> _candidates;
    private CancellationTokenSource? _cts;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly Stopwatch _clock = new();
    private readonly Stopwatch _stepClock = new();
    private int _reported;

    // Expected length of the slow steps, to keep the bar moving while RadAI is silent
    private static readonly Dictionary<int, (int next, double seconds)> SlowSteps = new()
    {
        [10] = (70, 150),   // detection
        [70] = (84, 40),    // lobes
        [2] = (6, 15),      // reading headers
        [6] = (10, 15),     // loading the volume
    };

    public LungNodulesWindow(MainViewModel mainVm, StudyModel study, SeriesModel? current)
    {
        InitializeComponent();
        DarkWindowHelper.ApplyDarkTitleBar(this);
        MaxHeight = SystemParameters.WorkArea.Height - 40;
        _mainVm = mainVm;
        _study = study;
        _candidates = RadAiService.CandidateSeries(study);
        _timer.Tick += OnTick;

        foreach (var s in _candidates)
        {
            double th = s.Slices[0].SliceThickness;
            CmbSeries.Items.Add($"#{s.SeriesNumber}  {s.SeriesDescription}  ({s.Slices.Count} images, {th.ToString("0.##", CultureInfo.InvariantCulture)} mm)");
        }
        // The open series is preselected when it qualifies, otherwise RadAI's own choice
        int idx = current != null ? _candidates.IndexOf(current) : -1;
        CmbSeries.SelectedIndex = _candidates.Count == 0 ? -1 : Math.Max(idx, 0);
        if (_candidates.Count == 0)
        {
            CmbSeries.Visibility = Visibility.Collapsed;
            TxtNoSeries.Visibility = Visibility.Visible;
        }
        UpdateInstallState();
    }

    private void UpdateInstallState()
    {
        bool installed = RadAiService.IsInstalled();
        PanelMissing.Visibility = installed ? Visibility.Collapsed : Visibility.Visible;
        TxtMissing.Text = $"RadAI was not found in {RadAiService.RootFolder}. It needs its Python environment (.venv) and Torace\\noduli.py; run install.ps1 in the RadAI folder once.";
        BtnStart.IsEnabled = installed && _candidates.Count > 0;
    }

    private void OnBrowseRadAi(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "RadAI folder (contains .venv and Torace)" };
        if (dlg.ShowDialog(this) != true) return;
        if (!RadAiService.IsInstalled(dlg.FolderName))
        {
            MessageBox.Show(this, "That folder does not contain .venv\\Scripts\\python.exe and Torace\\noduli.py.", "Lung Nodules",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        RadAiService.RootFolder = dlg.FolderName;
        UpdateInstallState();
    }

    private async void OnStart(object sender, RoutedEventArgs e)
    {
        if (CmbSeries.SelectedIndex < 0) return;
        if (!double.TryParse(TxtThreshold.Text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double threshold) ||
            threshold < 0.05 || threshold > 0.95)
        {
            MessageBox.Show(this, "Enter a detection threshold between 0.05 and 0.95 (default 0.5).", "Lung Nodules",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var series = _candidates[CmbSeries.SelectedIndex];
        string? studyFolder = RadAiService.StudyFolderOf(_study);
        if (studyFolder == null)
        {
            MessageBox.Show(this, "The folder of this study could not be determined.", "Lung Nodules", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var options = new RadAiRunOptions
        {
            StudyFolder = studyFolder,
            SeriesInstanceUid = series.SeriesInstanceUid,
            Risk = CmbRisk.SelectedIndex switch { 1 => "mic", 2 => "mare", _ => null },
            Threshold = threshold
        };

        PanelOptions.IsEnabled = false;
        PanelProgress.Visibility = Visibility.Visible;
        PanelResult.Visibility = Visibility.Collapsed;
        BtnStart.Visibility = Visibility.Collapsed;
        BtnClose.Visibility = Visibility.Collapsed;
        BtnCancel.Visibility = Visibility.Visible;
        BtnCopy.Visibility = Visibility.Collapsed;
        _reported = 0;
        PbRun.Value = 0;
        _clock.Restart();
        _stepClock.Restart();
        _timer.Start();
        _mainVm.StatusMessage = "Lung Nodules: RadAI is running...";

        _cts = new CancellationTokenSource();
        var progress = new Progress<(int percent, string step)>(p =>
        {
            if (p.percent < 0)
            {
                TxtStep.Text = p.step;
                return;
            }
            if (p.percent != _reported) _stepClock.Restart();
            _reported = Math.Max(_reported, p.percent);
            PbRun.Value = Math.Max(PbRun.Value, _reported);
            if (p.step.Length > 0) TxtStep.Text = TranslateStep(p.step);
        });

        RadAiResult? result = null;
        string? failure = null;
        try
        {
            result = await Task.Run(() => RadAiService.RunAsync(options, progress, _cts.Token));
        }
        catch (OperationCanceledException)
        {
            failure = "Cancelled. Nothing was added to the study.";
        }
        catch (Exception ex)
        {
            failure = $"RadAI could not be started: {ex.Message}";
        }
        finally
        {
            _timer.Stop();
            _clock.Stop();
            TaskbarProgress.Set(null);
            _mainVm.IsAiRunning = false;
            _cts.Dispose();
            _cts = null;
        }

        BtnCancel.Visibility = Visibility.Collapsed;
        BtnClose.Visibility = Visibility.Visible;
        PanelResult.Visibility = Visibility.Visible;

        if (failure != null || result == null || !result.Success)
        {
            PanelProgress.Visibility = Visibility.Collapsed;
            PanelOptions.IsEnabled = true;
            BtnStart.Visibility = Visibility.Visible;
            BtnStart.Content = "Try again";
            TxtResultTitle.Foreground = System.Windows.Media.Brushes.IndianRed;
            TxtResultTitle.Text = failure ?? "RadAI stopped with an error.";
            TxtReport.Text = result?.ErrorText ?? string.Empty;
            TxtReport.Visibility = string.IsNullOrWhiteSpace(TxtReport.Text) ? Visibility.Collapsed : Visibility.Visible;
            _mainVm.StatusMessage = "Lung Nodules: " + (failure ?? "RadAI failed.");
            return;
        }

        PbRun.Value = 100;
        TxtStep.Text = "Done";
        TxtResultTitle.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF5, 0xAF, 0x28));
        TxtReport.Visibility = Visibility.Visible;
        TxtReport.Text = result.ReportText;
        BtnCopy.Visibility = result.ReportText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        if (result.AiSeriesFolder != null)
        {
            string aiFolder = result.AiSeriesFolder, studyUid = _study.StudyInstanceUid;
            _ = Task.Run(() =>
            {
                try { RadAiService.AttachToDatabase(studyUid, aiFolder); }
                catch { }
            });
            TxtResultTitle.Text = $"Finished in {FormatTime(_clock.Elapsed)}. The Lung Nodules AI series was added after the analysed series.";
            try
            {
                await _mainVm.AddDerivedSeriesAfterAsync(result.AiSeriesFolder, series);
            }
            catch (Exception ex)
            {
                TxtResultTitle.Text = $"Finished, but the AI series could not be loaded: {ex.Message}\nIt is in {result.AiSeriesFolder}";
            }
        }
        else
        {
            TxtResultTitle.Text = $"Finished in {FormatTime(_clock.Elapsed)}. No nodule above the threshold, so no AI series was created.";
        }
        _mainVm.StatusMessage = "Lung Nodules: RadAI finished.";
    }

    internal static string TranslateStep(string step) => step switch
    {
        "Citesc studiul" => "Reading the study",
        "Incarc volumul" => "Loading the CT volume",
        "Detectie noduli" => "Detecting nodules (longest step)",
        "Lobi pulmonari" => "Segmenting lung lobes",
        "Masuratori si densitate" => "Measuring nodules",
        "Scriu seria AI si raportul" => "Writing the AI series and report",
        "Gata" => "Done",
        _ => step
    };

    private void OnTick(object? sender, EventArgs e)
    {
        TxtElapsed.Text = FormatTime(_clock.Elapsed);
        if (SlowSteps.TryGetValue(_reported, out var slow))
        {
            double span = slow.next - _reported - 1;
            double creep = Math.Min(span, span * _stepClock.Elapsed.TotalSeconds / slow.seconds);
            PbRun.Value = Math.Max(PbRun.Value, _reported + creep);
        }
        // Visible on the taskbar button while Parsec is minimized, and in Parsec's status bar
        TaskbarProgress.Set(PbRun.Value / 100);
        _mainVm.IsAiRunning = true;
        _mainVm.AiProgressPercent = PbRun.Value;
        _mainVm.AiProgressText = $"Lung Nodules: {(int)PbRun.Value}%";
    }

    private static string FormatTime(TimeSpan t) => $"{(int)t.TotalMinutes}:{t.Seconds:00}";

    private void OnCancelRun(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        BtnCancel.IsEnabled = false;
        TxtStep.Text = "Cancelling...";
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

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        // When Parsec closes, MainWindow has already asked and stopped RadAI
        if (_cts != null && !RadAiService.IsStopped)
        {
            var answer = MessageBox.Show(this, "RadAI is still running. Stop it and close?", "Lung Nodules",
                MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
            _cts.Cancel();
        }
        base.OnClosing(e);
    }
}
