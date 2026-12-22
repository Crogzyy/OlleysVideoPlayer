using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;

namespace OlleysVideoPlayer;

public partial class EditorWindow : Window
{
    private readonly ObservableCollection<EditorClip> _clips =
        new();

    private readonly DispatcherTimer _timer = new()
    {
        Interval = TimeSpan.FromMilliseconds(150)
    };

    private readonly CancellationTokenSource _lifetime =
        new();

    private readonly string? _initialVideo;

    private CancellationTokenSource? _previewRequest;
    private CancellationTokenSource? _exportRequest;

    private string? _previewPath;
    private string? _lastExport;

    private bool _initialized;
    private bool _adding;
    private bool _closing;

    private bool _previewReady;
    private bool _previewOpening;
    private bool _previewPlaying;
    private bool _updatingSeek;

    private EditorClip? SelectedClip =>
        ClipList.SelectedItem as EditorClip;

    private bool Busy =>
        _adding || _exportRequest != null;

    public EditorWindow(string? initialVideo = null)
    {
        _initialVideo = initialVideo;

        InitializeComponent();

        ClipList.ItemsSource = _clips;

        _initialized = true;

        UpdateSequence();

        _timer.Tick += PreviewTimer_Tick;

        _timer.Start();
    }

    // Window loading

    private async void Window_Loaded(
        object sender,
        RoutedEventArgs e)
    {
        if (_initialVideo != null &&
            File.Exists(_initialVideo))
        {
            await AddFilesAsync(new[]
            {
                _initialVideo
            });
        }
    }

    // Add videos

    private async void AddVideos_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (Busy || _closing)
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "Add videos to the edit",

            Multiselect = true,

            CheckFileExists = true,

            Filter =
                "Video files|" +
                "*.mp4;*.m4v;*.avi;*.wmv;*.mov;" +
                "*.mkv;*.webm;*.mpeg;*.mpg;*.ts;*.flv|" +
                "All files|*.*"
        };

        if (dialog.ShowDialog(this) == true)
        {
            await AddFilesAsync(dialog.FileNames);
        }
    }

    private async Task AddFilesAsync(
        IEnumerable<string> paths)
    {
        if (Busy || _closing)
        {
            return;
        }

        _adding = true;

        UpdateSequence();

        EditorClip? first = null;

        var errors = new List<string>();

        try
        {
            foreach (string path in paths)
            {
                _lifetime.Token.ThrowIfCancellationRequested();

                if (_clips.Count >= VideoEditor.MaximumClips)
                {
                    errors.Add(
                        $"Maximum {VideoEditor.MaximumClips} clips reached.");

                    break;
                }

                ExportStatus.Text =
                    $"Inspecting {Path.GetFileName(path)}...";

                try
                {
                    SourceVideo source =
                        await VideoEditor.InspectAsync(
                            path,
                            _lifetime.Token);

                    if (_closing)
                    {
                        return;
                    }

                    var segment = new EditSegment(
                        source,
                        0,
                        source.Duration,
                        1,
                        false,
                        1,
                        0,
                        0);

                    var clip = new EditorClip(segment);

                    _clips.Add(clip);

                    first ??= clip;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    errors.Add(
                        $"{Path.GetFileName(path)}: " +
                        exception.Message);
                }
            }
        }
        catch (OperationCanceledException)
            when (_closing)
        {
        }
        finally
        {
            _adding = false;

            if (!_closing)
            {
                UpdateSequence();

                if (first != null)
                {
                    ClipList.SelectedItem = first;
                }

                ExportStatus.Text =
                    errors.Count == 0
                        ? "Ready"
                        : "Some videos could not be added.";

                if (errors.Count > 0)
                {
                    MessageBox.Show(
                        this,
                        string.Join("\n\n", errors.Take(5)),
                        "Add videos",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
            }
        }
    }

    // Selected clip

    private async void ClipList_SelectionChanged(
        object sender,
        SelectionChangedEventArgs e)
    {
        if (!_initialized || _closing)
        {
            return;
        }

        UpdateSequence();

        if (SelectedClip is not EditorClip clip)
        {
            CancelPreview();

            PreviewTitle.Text =
                "Source preview";

            PreviewOverlay.Text =
                "Select a clip to preview";

            PreviewOverlay.Visibility =
                Visibility.Visible;

            return;
        }

        PopulateInspector(clip.Segment);

        await LoadPreviewAsync(clip.Segment);
    }

    private void PopulateInspector(EditSegment segment)
    {
        InText.Text = InputNumber(segment.In);

        OutText.Text = InputNumber(segment.Out);

        GainSlider.Value = segment.Gain * 100;

        GainLabel.Text = $"{GainSlider.Value:0}%";

        MuteCheck.IsChecked = segment.Muted;

        SpeedText.Text = InputNumber(segment.Speed);

        FadeInText.Text = InputNumber(segment.FadeIn);

        FadeOutText.Text = InputNumber(segment.FadeOut);
    }

    // Apply clip settings

    private bool TryApplyClip(bool showConfirmation = false)
    {
        if (SelectedClip is not EditorClip clip)
        {
            return true;
        }

        try
        {
            if (!TryParseTime(InText.Text, out double start) ||
                !TryParseTime(OutText.Text, out double end) ||
                !TryParseNumber(SpeedText.Text, out double speed) ||
                !TryParseNumber(FadeInText.Text, out double fadeIn) ||
                !TryParseNumber(FadeOutText.Text, out double fadeOut))
            {
                throw new ArgumentException(
                    "Enter valid clip settings.");
            }

            if (Math.Abs(
                    end - clip.Segment.Source.Duration) < 0.00001)
            {
                end = clip.Segment.Source.Duration;
            }

            EditSegment updated = clip.Segment with
            {
                In = start,
                Out = end,
                Gain = GainSlider.Value / 100,
                Muted = MuteCheck.IsChecked == true,
                Speed = speed,
                FadeIn = fadeIn,
                FadeOut = fadeOut
            };

            VideoEditor.Validate(updated);

            clip.Update(updated);

            if (_previewReady)
            {
                UpdatePreviewAudio();

                PreviewPlayer.SpeedRatio = updated.Speed;
            }

            UpdateSequence();

            if (showConfirmation)
            {
                ExportStatus.Text =
                    "Clip settings applied.";
            }

            return true;
        }
        catch (Exception exception)
        {
            MessageBox.Show(
                this,
                exception.Message,
                "Invalid clip settings",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);

            return false;
        }
    }

    private void ApplyClip_Click(
        object sender,
        RoutedEventArgs e)
    {
        TryApplyClip(showConfirmation: true);
    }

    // Clip reordering

    private void MoveUp_Click(
        object sender,
        RoutedEventArgs e)
    {
        MoveSelected(-1);
    }

    private void MoveDown_Click(
        object sender,
        RoutedEventArgs e)
    {
        MoveSelected(1);
    }

    private void MoveSelected(int offset)
    {
        if (Busy ||
            SelectedClip is not EditorClip clip ||
            !TryApplyClip())
        {
            return;
        }

        int index = _clips.IndexOf(clip);

        int newIndex = index + offset;

        if (newIndex < 0 ||
            newIndex >= _clips.Count)
        {
            return;
        }

        _clips.Move(index, newIndex);

        ClipList.SelectedItem = clip;

        UpdateSequence();
    }

    // Duplicate and remove clips

    private void Duplicate_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (Busy ||
            SelectedClip is not EditorClip clip ||
            !TryApplyClip())
        {
            return;
        }

        if (_clips.Count >= VideoEditor.MaximumClips)
        {
            ExportStatus.Text =
                $"Maximum {VideoEditor.MaximumClips} clips reached.";

            return;
        }

        var duplicate =
            new EditorClip(clip.Segment);

        _clips.Insert(
            _clips.IndexOf(clip) + 1,
            duplicate);

        ClipList.SelectedItem = duplicate;

        UpdateSequence();
    }

    private void Remove_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (Busy ||
            SelectedClip is not EditorClip clip)
        {
            return;
        }

        int index = _clips.IndexOf(clip);

        _clips.Remove(clip);

        if (_clips.Count > 0)
        {
            ClipList.SelectedIndex = Math.Min(
                index,
                _clips.Count - 1);
        }

        UpdateSequence();
    }

    // Trim points

    private void SetIn_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (Busy || !_previewReady)
        {
            return;
        }

        InText.Text =
            InputNumber(PreviewSeek.Value);

        ExportStatus.Text =
            "In point set. Apply clip settings to save it.";
    }

    private void SetOut_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (Busy || !_previewReady)
        {
            return;
        }

        OutText.Text =
            InputNumber(PreviewSeek.Value);

        ExportStatus.Text =
            "Out point set. Apply clip settings to save it.";
    }

    // Split video

    private void Split_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (Busy ||
            !_previewReady ||
            SelectedClip is not EditorClip clip ||
            !TryApplyClip())
        {
            return;
        }

        if (_clips.Count >= VideoEditor.MaximumClips)
        {
            ExportStatus.Text =
                $"Maximum {VideoEditor.MaximumClips} clips reached.";

            return;
        }

        double point = PreviewSeek.Value;

        EditSegment original = clip.Segment;

        if (point - original.In <
                VideoEditor.MinimumClipDuration ||
            original.Out - point <
                VideoEditor.MinimumClipDuration)
        {
            ExportStatus.Text =
                "Seek to a point inside the selected clip.";

            return;
        }

        PausePreview();

        double leftDuration =
            (point - original.In) / original.Speed;

        double rightDuration =
            (original.Out - point) / original.Speed;

        clip.Update(original with
        {
            Out = point,

            FadeIn = Math.Min(
                original.FadeIn,
                leftDuration),

            FadeOut = 0
        });

        var right = new EditorClip(original with
        {
            In = point,

            FadeIn = 0,

            FadeOut = Math.Min(
                original.FadeOut,
                rightDuration)
        });

        _clips.Insert(
            _clips.IndexOf(clip) + 1,
            right);

        ClipList.SelectedItem = right;

        UpdateSequence();

        ExportStatus.Text =
            "Clip split into two pieces.";
    }

    // Update interface

    private void UpdateSequence()
    {
        double totalDuration =
            _clips.Sum(clip =>
                clip.Segment.OutputDuration);

        SequenceSummary.Text =
            $"{_clips.Count} " +
            $"{(_clips.Count == 1 ? "clip" : "clips")} | " +
            VideoEditor.FormatTime(totalDuration);

        bool canEdit =
            !_closing && !Busy;

        AddControls.IsEnabled = canEdit;

        ClipList.IsEnabled = canEdit;

        ClipControls.IsEnabled =
            canEdit && SelectedClip != null;

        InspectorPanel.IsEnabled =
            canEdit && SelectedClip != null;

        ExportOptions.IsEnabled = canEdit;

        ExportButton.IsEnabled =
            canEdit && _clips.Count > 0;

        CancelExportButton.IsEnabled =
            _exportRequest != null && !_closing;

        PreviewPlayButton.IsEnabled =
            canEdit && _previewReady;

        PreviewSeek.IsEnabled =
            canEdit && _previewReady;
    }

    // Cancel video preview

    private void CancelPreview()
    {
        var pending = _previewRequest;

        _previewRequest = null;

        pending?.Cancel();

        _previewReady = false;

        _previewOpening = false;

        _previewPlaying = false;

        _previewPath = null;

        PreviewPlayer.Close();

        PreviewPlayer.Source = null;

        _updatingSeek = true;

        PreviewSeek.Value = 0;

        PreviewSeek.Maximum = 1;

        _updatingSeek = false;

        PreviewPlayButton.Content = "Play clip";

        PreviewTime.Text =
            "00:00.000 / 00:00.000";

        if (!_closing)
        {
            UpdateSequence();
        }
    }

    // Load video preview

    private async Task LoadPreviewAsync(
        EditSegment segment)
    {
        if (_closing)
        {
            return;
        }

        PreviewTitle.Text = segment.Source.Name;

        PreviewTitle.ToolTip =
            segment.Source.FilePath;

        if (_previewReady &&
            string.Equals(
                _previewPath,
                segment.Source.FilePath,
                StringComparison.OrdinalIgnoreCase))
        {
            PausePreview();

            PreviewPlayer.SpeedRatio =
                segment.Speed;

            UpdatePreviewAudio();

            SeekPreview(segment.In);

            return;
        }

        CancelPreview();

        PreviewOverlay.Text =
            "Preparing source preview...";

        PreviewOverlay.Visibility =
            Visibility.Visible;

        var request =
            new CancellationTokenSource();

        _previewRequest = request;

        try
        {
            var messages = new Progress<string>(message =>
            {
                if (!_closing &&
                    ReferenceEquals(_previewRequest, request))
                {
                    PreviewOverlay.Text = message;
                }
            });

            string path =
                await VideoConverter.PrepareAsync(
                    segment.Source.FilePath,
                    messages,
                    request.Token);

            if (_closing ||
                request.IsCancellationRequested ||
                !ReferenceEquals(_previewRequest, request))
            {
                return;
            }

            _previewRequest = null;

            _previewPath =
                segment.Source.FilePath;

            _previewOpening = true;

            PreviewPlayer.Source =
                new Uri(path, UriKind.Absolute);

            PreviewPlayer.Volume = 0;

            PreviewPlayer.Play();
        }
        catch (OperationCanceledException)
            when (request.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (!_closing &&
                (ReferenceEquals(_previewRequest, request) ||
                 (_previewRequest == null &&
                  _previewOpening &&
                  !request.IsCancellationRequested)))
            {
                _previewOpening = false;

                PreviewOverlay.Text =
                    "Preview unavailable. Export is still available.";

                PreviewOverlay.ToolTip =
                    exception.Message;
            }
        }
        finally
        {
            if (ReferenceEquals(_previewRequest, request))
            {
                _previewRequest = null;
            }

            request.Dispose();

            if (!_closing)
            {
                UpdateSequence();
            }
        }
    }

    // Preview media events

    private void Preview_MediaOpened(
        object sender,
        RoutedEventArgs e)
    {
        if (_closing ||
            !_previewOpening ||
            SelectedClip is not EditorClip clip)
        {
            return;
        }

        _previewOpening = false;

        if (PreviewPlayer.NaturalVideoWidth == 0 ||
            PreviewPlayer.NaturalVideoHeight == 0)
        {
            PreviewPlayer.Close();

            PreviewPlayer.Source = null;

            PreviewOverlay.Text =
                "Preview cannot decode this video.";

            PreviewOverlay.Visibility =
                Visibility.Visible;

            return;
        }

        _previewReady = true;

        _previewPlaying = false;

        PreviewPlayer.Pause();

        PreviewOverlay.Visibility =
            Visibility.Collapsed;

        PreviewOverlay.ToolTip = null;

        _updatingSeek = true;

        PreviewSeek.Maximum =
            clip.Segment.Source.Duration;

        _updatingSeek = false;

        PreviewPlayer.SpeedRatio =
            clip.Segment.Speed;

        UpdatePreviewAudio();

        SeekPreview(clip.Segment.In);

        UpdateSequence();
    }

    private void Preview_MediaEnded(
        object sender,
        RoutedEventArgs e)
    {
        if (_closing || !_previewReady)
        {
            return;
        }

        PausePreview();

        if (SelectedClip is EditorClip clip)
        {
            SetPreviewPosition(clip.Segment.Out);
        }
    }

    private void Preview_MediaFailed(
        object sender,
        ExceptionRoutedEventArgs e)
    {
        if (_closing ||
            (!_previewOpening && !_previewReady))
        {
            return;
        }

        _previewReady = false;

        _previewPlaying = false;

        _previewOpening = false;

        PreviewPlayer.Close();

        PreviewPlayer.Source = null;

        PreviewOverlay.Text =
            "Preview unavailable. Export is still available.";

        PreviewOverlay.ToolTip =
            e.ErrorException?.Message;

        PreviewOverlay.Visibility =
            Visibility.Visible;

        PreviewPlayButton.Content = "Play clip";

        UpdateSequence();
    }

    // Preview playback

    private void PreviewPlay_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (Busy ||
            !_previewReady ||
            SelectedClip is not EditorClip clip ||
            !TryApplyClip())
        {
            return;
        }

        if (_previewPlaying)
        {
            PausePreview();

            return;
        }

        double position = PreviewSeek.Value;

        if (position < clip.Segment.In ||
            position >= clip.Segment.Out)
        {
            SeekPreview(clip.Segment.In);
        }

        PreviewPlayer.Play();

        _previewPlaying = true;

        PreviewPlayButton.Content = "Pause";
    }

    private void PausePreview()
    {
        if (_previewReady)
        {
            PreviewPlayer.Pause();
        }

        _previewPlaying = false;

        PreviewPlayButton.Content = "Play clip";
    }

    private void PreviewTimer_Tick(
        object? sender,
        EventArgs e)
    {
        if (!_previewReady ||
            PreviewSeek.IsMouseCaptureWithin ||
            SelectedClip is not EditorClip clip)
        {
            return;
        }

        double position =
            PreviewPlayer.Position.TotalSeconds;

        if (_previewPlaying &&
            position >= clip.Segment.Out)
        {
            PausePreview();

            SeekPreview(clip.Segment.Out);

            return;
        }

        SetPreviewPosition(position);
    }

    private void PreviewSeek_ValueChanged(
        object sender,
        RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_initialized ||
            _updatingSeek ||
            !_previewReady)
        {
            return;
        }

        SeekPreview(e.NewValue);
    }

    private void StepBack_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (!Busy && _previewReady)
        {
            SeekPreview(PreviewSeek.Value - 1);
        }
    }

    private void StepForward_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (!Busy && _previewReady)
        {
            SeekPreview(PreviewSeek.Value + 1);
        }
    }

    private void SeekPreview(double seconds)
    {
        if (!_previewReady)
        {
            return;
        }

        seconds = Math.Clamp(
            seconds,
            0,
            PreviewSeek.Maximum);

        PreviewPlayer.Position =
            TimeSpan.FromSeconds(seconds);

        SetPreviewPosition(seconds);
    }

    private void SetPreviewPosition(double seconds)
    {
        seconds = Math.Clamp(
            seconds,
            0,
            PreviewSeek.Maximum);

        _updatingSeek = true;

        PreviewSeek.Value = seconds;

        _updatingSeek = false;

        PreviewTime.Text =
            $"{VideoEditor.FormatTime(seconds)} / " +
            $"{VideoEditor.FormatTime(PreviewSeek.Maximum)}";
    }

    // Audio controls

    private void GainSlider_ValueChanged(
        object sender,
        RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_initialized)
        {
            return;
        }

        GainLabel.Text =
            $"{GainSlider.Value:0}%";

        UpdatePreviewAudio();
    }

    private void MuteCheck_Click(
        object sender,
        RoutedEventArgs e)
    {
        UpdatePreviewAudio();
    }

    private void UpdatePreviewAudio()
    {
        if (!_previewReady)
        {
            return;
        }

        PreviewPlayer.Volume = Math.Clamp(
            GainSlider.Value / 100,
            0,
            1);

        PreviewPlayer.IsMuted =
            MuteCheck.IsChecked == true;
    }

    // Export video

    private async void Export_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (Busy ||
            _closing ||
            _clips.Count == 0 ||
            !TryApplyClip())
        {
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "Export edited video",

            Filter = "MP4 video|*.mp4",

            FileName = "edited-video.mp4",

            DefaultExt = ".mp4",

            AddExtension = true,

            OverwritePrompt = true
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        EditSegment[] snapshot =
            _clips.Select(clip => clip.Segment)
                  .ToArray();

        string destination = dialog.FileName;

        var request =
            new CancellationTokenSource();

        _exportRequest = request;

        PausePreview();

        UpdateSequence();

        ExportBar.IsIndeterminate = true;

        ExportBar.Value = 0;

        ExportStatus.Text = "Preparing export...";

        try
        {
            string[] size =
                ((ComboBoxItem)ResolutionBox.SelectedItem)
                .Tag.ToString()!
                .Split('x');

            var settings = new ExportSettings(

                int.Parse(
                    size[0],
                    CultureInfo.InvariantCulture),

                int.Parse(
                    size[1],
                    CultureInfo.InvariantCulture),

                int.Parse(
                    ((ComboBoxItem)FpsBox.SelectedItem)
                        .Tag.ToString()!,
                    CultureInfo.InvariantCulture),

                int.Parse(
                    ((ComboBoxItem)QualityBox.SelectedItem)
                        .Tag.ToString()!,
                    CultureInfo.InvariantCulture));

            var updates =
                new Progress<ExportProgress>(update =>
                {
                    if (_closing ||
                        !ReferenceEquals(_exportRequest, request) ||
                        request.IsCancellationRequested)
                    {
                        return;
                    }

                    ExportBar.IsIndeterminate =
                        !update.Percentage.HasValue;

                    if (update.Percentage is double percentage)
                    {
                        ExportBar.Value = percentage;

                        string eta =
                            update.Remaining is TimeSpan remaining
                                ? $" | {VideoEditor.FormatTime(remaining.TotalSeconds)} remaining"
                                : "";

                        ExportStatus.Text =
                            $"{update.Message} {percentage:0.0}%{eta}";
                    }
                    else
                    {
                        ExportStatus.Text =
                            update.Message;
                    }
                });

            await VideoEditor.ExportAsync(
                snapshot,
                settings,
                destination,
                updates,
                request.Token);

            if (!_closing)
            {
                ExportBar.IsIndeterminate = false;

                ExportBar.Value = 100;

                ExportStatus.Text =
                    $"Export complete: {destination}";

                ExportStatus.ToolTip = destination;

                _lastExport = destination;

                OpenExportFolderButton.IsEnabled = true;

                MessageBox.Show(
                    this,
                    $"Exported successfully:\n{destination}",
                    "Video editor",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
        }
        catch (OperationCanceledException)
            when (request.IsCancellationRequested)
        {
            if (!_closing)
            {
                ExportBar.IsIndeterminate = false;

                ExportBar.Value = 0;

                ExportStatus.Text =
                    "Export cancelled.";
            }
        }
        catch (Exception exception)
        {
            if (!_closing)
            {
                ExportBar.IsIndeterminate = false;

                ExportBar.Value = 0;

                ExportStatus.Text = "Export failed.";

                ExportStatus.ToolTip =
                    exception.Message;

                MessageBox.Show(
                    this,
                    exception.Message,
                    "Export failed",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }
        finally
        {
            if (ReferenceEquals(_exportRequest, request))
            {
                _exportRequest = null;
            }

            request.Dispose();

            if (!_closing)
            {
                UpdateSequence();
            }
        }
    }

    // Cancel export

    private void CancelExport_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (_exportRequest != null)
        {
            ExportStatus.Text =
                "Cancelling export...";

            _exportRequest.Cancel();

            CancelExportButton.IsEnabled = false;
        }
    }

    // Open exported file directory

    private void OpenExportFolder_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (_lastExport != null &&
            Path.GetDirectoryName(_lastExport) is string folder)
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = folder,

                    UseShellExecute = true
                });
            }
            catch (Exception exception)
            {
                MessageBox.Show(
                    this,
                    exception.Message,
                    "Unable to open export folder");
            }
        }
    }

    // Window cleanup

    private void CloseEditor_Click(
        object sender,
        RoutedEventArgs e)
    {
        Close();
    }

    private void Window_Closed(
        object? sender,
        EventArgs e)
    {
        _closing = true;

        _lifetime.Cancel();

        _exportRequest?.Cancel();

        CancelPreview();

        _timer.Stop();
    }

    // Utility methods

    private static string InputNumber(double value)
    {
        return value.ToString(
            "0.######",
            CultureInfo.InvariantCulture);
    }

    private static bool TryParseNumber(
        string text,
        out double value)
    {
        return
            (double.TryParse(
                text.Trim(),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out value) ||

             double.TryParse(
                text.Trim(),
                NumberStyles.Float,
                CultureInfo.CurrentCulture,
                out value)) &&

            double.IsFinite(value);
    }

    private static bool TryParseTime(
        string text,
        out double seconds)
    {
        if (TryParseNumber(text, out seconds))
        {
            return true;
        }

        if (text.Contains(':') &&
            TimeSpan.TryParse(
                text,
                CultureInfo.InvariantCulture,
                out TimeSpan time))
        {
            seconds = time.TotalSeconds;

            return true;
        }

        seconds = 0;

        return false;
    }
}