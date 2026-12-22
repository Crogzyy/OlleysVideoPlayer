using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using System.Threading;

namespace OlleysVideoPlayer;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<VideoItem> _playlist = new();

    private CancellationTokenSource? _preparationCancellation;

    private readonly DispatcherTimer _timer = new()
    {
        Interval = TimeSpan.FromMilliseconds(200)
    };

    private readonly double[] _playbackSpeeds =
    {
        0.25,
        0.5,
        0.75,
        1.0,
        1.25,
        1.5,
        1.75,
        2.0
    };

    private VideoItem? _currentVideo;

    private int _speedIndex = 3;

    private bool _initialized;
    private bool _mediaReady;
    private bool _loading;
    private bool _playing;
    private bool _finished;
    private bool _scrubbing;
    private bool _updatingTimeline;
    private bool _fullscreen;

    private bool _closing = false;

    private WindowState _savedFullscreenWindowState;
    private WindowStyle _savedFullscreenWindowStyle;
    private ResizeMode _savedFullscreenResizeMode;

    public MainWindow()
    {
        InitializeComponent();

        InitializeV3Interface();

        PlaylistList.ItemsSource = _playlist;

        Player.Volume = VolumeSlider.Value;

        _timer.Tick += Timer_Tick;

        _initialized = true;

        UpdateQueue();

        _timer.Start();
    }

    // ----------------------------
    // File loading
    // ----------------------------

    private void OpenVideos_Click(
        object sender,
        RoutedEventArgs e)
    {
        OpenVideos();
    }

    private void OpenVideos()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Open video files",

            Filter =
                "Video files|" +
                "*.mp4;*.m4v;*.avi;*.wmv;*.mov;" +
                "*.mkv;*.webm;*.mpeg;*.mpg|" +
                "All files|*.*",

            Multiselect = true,

            CheckFileExists = true
        };

        if (dialog.ShowDialog(this) == true)
        {
            AddVideos(dialog.FileNames);
        }
    }

    private void AddVideos(IEnumerable<string> paths)
    {
        VideoItem? firstAdded = null;

        foreach (string path in paths)
        {
            if (!File.Exists(path))
            {
                continue;
            }

            bool alreadyExists = _playlist.Any(video =>
                string.Equals(
                    video.FilePath,
                    path,
                    StringComparison.OrdinalIgnoreCase));

            if (alreadyExists)
            {
                continue;
            }

            var video = new VideoItem(path);

            _playlist.Add(video);

            firstAdded ??= video;
        }

        UpdateQueue();

        if (_currentVideo == null && _playlist.Count > 0)
        {
            LoadVideo(firstAdded ?? _playlist[0]);
        }
    }

        private async void LoadVideo(VideoItem video)
    {
        CancelVideoPreparation();

        _mediaReady = false;
        _playing = false;
        _finished = false;
        _scrubbing = false;
        _loading = true;

        Player.Close();
        Player.Source = null;

        _currentVideo = video;

        PlaylistList.SelectedItem = video;
        PlaylistList.ScrollIntoView(video);

        VideoTitle.Text = video.Name;

        StatusText.Text = "Checking compatibility...";
        StatusText.ToolTip = null;

        EmptyMessage.Text = "Preparing video...";
        EmptyState.Visibility = Visibility.Visible;

        ResetTimeline();

        UpdatePlaybackButton();
        UpdateQueue();

        var request = new CancellationTokenSource();

        _preparationCancellation = request;

        string playablePath;

        try
        {
            var progress = new Progress<string>(message =>
            {
                if (!ReferenceEquals(
                        _preparationCancellation,
                        request))
                {
                    return;
                }

                if (request.IsCancellationRequested)
                {
                    return;
                }

                StatusText.Text = message;

                EmptyMessage.Text = message;
            });

            playablePath = await VideoConverter.PrepareAsync(
                video.FilePath,
                progress,
                request.Token);

            if (!ReferenceEquals(
                    _preparationCancellation,
                    request) ||
                request.IsCancellationRequested)
            {
                return;
            }
        }
        catch (OperationCanceledException)
            when (request.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            if (ReferenceEquals(
                    _preparationCancellation,
                    request))
            {
                ReportMediaError(exception.Message);

                EmptyMessage.Text =
                    "Could not prepare this video";

                StatusText.Text = exception.Message;

                StatusText.ToolTip = exception.ToString();
            }

            return;
        }
        finally
        {
            if (ReferenceEquals(
                    _preparationCancellation,
                    request))
            {
                _preparationCancellation = null;
            }

            request.Dispose();
        }

        try
        {
            EmptyMessage.Text = "Opening video...";

            StatusText.Text = "Opening video...";

            Player.Source = new Uri(
                playablePath,
                UriKind.Absolute);

            Player.Play();
        }
        catch (Exception exception)
        {
            ReportMediaError(exception.Message);
        }
    }

    // ----------------------------
    // Media events
    // ----------------------------

    private void Player_MediaOpened(
        object sender,
        RoutedEventArgs e)
    {
        if (_currentVideo == null)
        {
            return;
        }

        _mediaReady = true;
        _loading = false;
        _playing = true;
        _finished = false;

        Player.SpeedRatio = _playbackSpeeds[_speedIndex];

        Player.Volume = VolumeSlider.Value;

        EmptyState.Visibility = Visibility.Collapsed;

        if (Player.NaturalDuration.HasTimeSpan)
        {
            TimeSpan duration =
                Player.NaturalDuration.TimeSpan;

            if (duration.TotalSeconds > 0)
            {
                _updatingTimeline = true;

                SeekBar.Maximum = duration.TotalSeconds;
                SeekBar.Value = 0;

                _updatingTimeline = false;

                SeekBar.IsEnabled = true;

                DurationText.Text = FormatTime(duration);
            }
        }

        StatusText.Text = "Playing";

        UpdatePlaybackButton();
    }

    private void Player_MediaEnded(
        object sender,
        RoutedEventArgs e)
    {
        if (!_mediaReady)
        {
            return;
        }

        int index = CurrentIndex();

        if (index >= 0 && index + 1 < _playlist.Count)
        {
            LoadVideo(_playlist[index + 1]);

            return;
        }

        _playing = false;
        _finished = true;

        if (SeekBar.IsEnabled)
        {
            SetTimelinePosition(SeekBar.Maximum);
        }

        StatusText.Text = "Playback finished";

        UpdatePlaybackButton();
    }

    private void Player_MediaFailed(
        object sender,
        ExceptionRoutedEventArgs e)
    {
        ReportMediaError(
            e.ErrorException?.Message ??
            "Unknown playback error.");
    }

    private void ReportMediaError(string message)
    {
        _mediaReady = false;
        _loading = false;
        _playing = false;
        _finished = false;
        _scrubbing = false;

        EmptyState.Visibility = Visibility.Visible;

        EmptyMessage.Text = "Could not play this video";

        StatusText.Text =
            "Playback failed. Check the video format or codec.";

        StatusText.ToolTip = message;

        ResetTimeline();

        UpdatePlaybackButton();
    }

    // ----------------------------
    // Playback controls
    // ----------------------------

    private void PlayPause_Click(
        object sender,
        RoutedEventArgs e)
    {
        TogglePlayback();
    }

    private void TogglePlayback()
    {
        if (_currentVideo == null)
        {
            OpenVideos();

            return;
        }

        if (_loading)
        {
            return;
        }

        if (!_mediaReady)
        {
            LoadVideo(_currentVideo);

            return;
        }

        if (_playing)
        {
            Player.Pause();

            _playing = false;

            StatusText.Text = "Paused";
        }
        else
        {
            if (_finished)
            {
                SeekTo(0);

                _finished = false;
            }

            Player.Play();

            _playing = true;

            StatusText.Text = "Playing";
        }

        UpdatePlaybackButton();
    }

    private void UpdatePlaybackButton()
    {
        PlayPauseButton.Content =
            _playing ? "Pause" : "Play";
    }

    private void Stop_Click(
    object sender,
    RoutedEventArgs e)
{
    if (_preparationCancellation != null)
    {
        CancelVideoPreparation();

        _loading = false;
        _playing = false;
        _mediaReady = false;

        EmptyMessage.Text = "Conversion cancelled";

        EmptyState.Visibility = Visibility.Visible;

        StatusText.Text = "Press Play to try again.";

        UpdatePlaybackButton();

        return;
    }

    if (!_mediaReady)
    {
        return;
    }

    Player.Pause();

    _playing = false;
    _finished = false;

    SeekTo(0);

    StatusText.Text = "Stopped";

    UpdatePlaybackButton();
}

    private void Previous_Click(
        object sender,
        RoutedEventArgs e)
    {
        int index = CurrentIndex();

        if (index > 0)
        {
            LoadVideo(_playlist[index - 1]);
        }
        else
        {
            SeekTo(0);
        }
    }

    private void Next_Click(
        object sender,
        RoutedEventArgs e)
    {
        int index = CurrentIndex();

        if (index >= 0 && index + 1 < _playlist.Count)
        {
            LoadVideo(_playlist[index + 1]);
        }
    }

    // ----------------------------
    // Playback timeline
    // ----------------------------

    private void Timer_Tick(
        object? sender,
        EventArgs e)
    {
        if (!_mediaReady ||
            _scrubbing ||
            _finished ||
            !SeekBar.IsEnabled)
        {
            return;
        }

        SetTimelinePosition(Player.Position.TotalSeconds);
    }

    private void SetTimelinePosition(double seconds)
    {
        seconds = Math.Clamp(
            seconds,
            SeekBar.Minimum,
            SeekBar.Maximum);

        _updatingTimeline = true;

        SeekBar.Value = seconds;

        _updatingTimeline = false;

        PositionText.Text =
            FormatTime(TimeSpan.FromSeconds(seconds));
    }

    private void SeekTo(double seconds)
    {
        if (!_mediaReady || !SeekBar.IsEnabled)
        {
            return;
        }

        seconds = Math.Clamp(
            seconds,
            SeekBar.Minimum,
            SeekBar.Maximum);

        Player.Position =
            TimeSpan.FromSeconds(seconds);

        _finished = false;

        SetTimelinePosition(seconds);
    }

    private void SeekBar_ValueChanged(
        object sender,
        RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_initialized ||
            !_mediaReady ||
            _updatingTimeline)
        {
            return;
        }

        PositionText.Text =
            FormatTime(TimeSpan.FromSeconds(e.NewValue));

        if (!_scrubbing)
        {
            SeekTo(e.NewValue);
        }
    }

    private void SeekBar_DragStarted(
        object sender,
        DragStartedEventArgs e)
    {
        _scrubbing = true;
    }

    private void SeekBar_DragCompleted(
        object sender,
        DragCompletedEventArgs e)
    {
        _scrubbing = false;

        SeekTo(SeekBar.Value);
    }

    private void ResetTimeline()
    {
        _updatingTimeline = true;

        SeekBar.IsEnabled = false;
        SeekBar.Maximum = 1;
        SeekBar.Value = 0;

        PositionText.Text = "00:00";
        DurationText.Text = "00:00";

        _updatingTimeline = false;
    }

    private static string FormatTime(TimeSpan time)
    {
        if (time.TotalHours >= 1)
        {
            return $"{(int)time.TotalHours:00}:" +
                   $"{time.Minutes:00}:" +
                   $"{time.Seconds:00}";
        }

        return $"{time.Minutes:00}:{time.Seconds:00}";
    }

    // ----------------------------
    // Volume controls
    // ----------------------------

    private void VolumeSlider_ValueChanged(
        object sender,
        RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_initialized)
        {
            return;
        }

        Player.Volume = e.NewValue;

        if (Player.IsMuted && e.NewValue > 0)
        {
            Player.IsMuted = false;

            MuteButton.Content = "Mute";
        }
    }

    private void Mute_Click(
        object sender,
        RoutedEventArgs e)
    {
        ToggleMute();
    }

    private void ToggleMute()
    {
        Player.IsMuted = !Player.IsMuted;

        MuteButton.Content =
            Player.IsMuted ? "Unmute" : "Mute";
    }

    // ----------------------------
    // Playback speed
    // ----------------------------

    private void Speed_Click(
        object sender,
        RoutedEventArgs e)
    {
        _speedIndex =
            (_speedIndex + 1) % _playbackSpeeds.Length;

        double speed = _playbackSpeeds[_speedIndex];

        if (_mediaReady)
        {
            Player.SpeedRatio = speed;
        }

        SpeedButton.Content = $"{speed:0.##}x";
    }

    // ----------------------------
    // Playlist
    // ----------------------------

    private int CurrentIndex()
    {
        if (_currentVideo == null)
        {
            return -1;
        }

        return _playlist.IndexOf(_currentVideo);
    }

    private void UpdateQueue()
    {
        int count = _playlist.Count;

        QueueCount.Text =
            count == 1 ? "1 video" : $"{count} videos";

        int index = CurrentIndex();

        PreviousButton.IsEnabled = index >= 0;

        NextButton.IsEnabled =
            index >= 0 && index + 1 < count;

        ClearQueueButton.IsEnabled = count > 0;
    }

    private void PlaylistList_MouseDoubleClick(
        object sender,
        MouseButtonEventArgs e)
    {
        if (PlaylistList.SelectedItem is VideoItem video)
        {
            LoadVideo(video);
        }
    }

    private void ClearPlaylist_Click(
        object sender,
        RoutedEventArgs e)
    {

        CancelVideoPreparation();
        
        _mediaReady = false;
        _loading = false;
        _playing = false;
        _finished = false;
        _scrubbing = false;

        Player.Close();
        Player.Source = null;

        _playlist.Clear();

        _currentVideo = null;

        VideoTitle.Text = "No video selected";

        StatusText.Text = "Ready";
        StatusText.ToolTip = null;

        EmptyMessage.Text = "Drop a video here";
        EmptyState.Visibility = Visibility.Visible;

        ResetTimeline();

        UpdatePlaybackButton();
        UpdateQueue();
    }

    // ----------------------------
    // Drag and drop
    // ----------------------------

    private void Window_DragOver(
        object sender,
        DragEventArgs e)
    {
        e.Effects =
            e.Data.GetDataPresent(DataFormats.FileDrop)
                ? DragDropEffects.Copy
                : DragDropEffects.None;

        e.Handled = true;
    }

    private void Window_Drop(
        object sender,
        DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop)
            is string[] paths)
        {
            AddVideos(paths);
        }

        e.Handled = true;
    }

    // ----------------------------
    // Fullscreen
    // ----------------------------

    private void ToggleFullscreenFromMainWindow()
    {
        if (!_fullscreen)
        {
            _savedFullscreenWindowState = WindowState;
            _savedFullscreenWindowStyle = WindowStyle;
            _savedFullscreenResizeMode = ResizeMode;

            WindowState = WindowState.Normal;

            WindowStyle = WindowStyle.None;

            ResizeMode = ResizeMode.NoResize;

            WindowState = WindowState.Maximized;

            Header.Visibility = Visibility.Collapsed;
            QueuePanel.Visibility = Visibility.Collapsed;

            SpacerColumn.Width = new GridLength(0);
            QueueColumn.Width = new GridLength(0);

            Root.Margin = new Thickness(0);

            FullScreenButton.Content = "Exit fullscreen";

            _fullscreen = true;
        }
        else
        {
            WindowState = WindowState.Normal;

            WindowStyle = _savedFullscreenWindowStyle;
            ResizeMode = _savedFullscreenResizeMode;

            Header.Visibility = Visibility.Visible;
            QueuePanel.Visibility = Visibility.Visible;

            SpacerColumn.Width = new GridLength(16);
            QueueColumn.Width = new GridLength(250);

            Root.Margin = new Thickness(20);

            WindowState = _savedFullscreenWindowState;

            FullScreenButton.Content = "Fullscreen";

            _fullscreen = false;
        }
    }

    // ----------------------------
    // Keyboard shortcuts
    // ----------------------------

    private void Window_PreviewKeyDown(
        object sender,
        KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control &&
            e.Key == Key.O)
        {
            OpenVideos();

            e.Handled = true;

            return;
        }

        if (Keyboard.Modifiers != ModifierKeys.None)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Space:

                TogglePlayback();

                e.Handled = true;

                break;

            case Key.Left:

                if (SeekBar.IsKeyboardFocusWithin ||
                    VolumeSlider.IsKeyboardFocusWithin ||
                    PlaylistList.IsKeyboardFocusWithin)
                {
                    break;
                }

                SeekTo(Player.Position.TotalSeconds - 5);

                e.Handled = true;

                break;

            case Key.Right:

                if (SeekBar.IsKeyboardFocusWithin ||
                    VolumeSlider.IsKeyboardFocusWithin ||
                    PlaylistList.IsKeyboardFocusWithin)
                {
                    break;
                }

                SeekTo(Player.Position.TotalSeconds + 5);

                e.Handled = true;

                break;

            case Key.M:

                ToggleMute();

                e.Handled = true;

                break;

            case Key.F11:

                ToggleFullscreenFromMainWindow();

                e.Handled = true;

                break;

            case Key.Escape:

                if (_fullscreen)
                {
                    ToggleFullscreenFromMainWindow();

                    e.Handled = true;
                }

                break;
        }
    }

    // ----------------------------
    // Application cleanup
    // ----------------------------

    private void Window_Closed(
        object? sender,
        EventArgs e)
    {
        _closing = true;

        CancelVideoPreparation();

        _timer.Stop();

        Player.Close();
    }

    private void CancelVideoPreparation()
{
    CancellationTokenSource? pending =
        _preparationCancellation;

    _preparationCancellation = null;

    pending?.Cancel();
    }
}

// ----------------------------
// Video item model
// ----------------------------

public sealed class VideoItem
{
    public string FilePath { get; }

    public string Name =>
        Path.GetFileName(FilePath);

    public VideoItem(string filePath)
    {
        FilePath = filePath;
    }
}