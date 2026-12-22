using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Shell;

namespace OlleysVideoPlayer;

public partial class MainWindow
{
    private WindowChrome? _savedChrome;
    private WindowState _previousWindowState;
    private WindowStyle _previousWindowStyle;
    private ResizeMode _previousResizeMode;
    private DateTime _lastControlActivity = DateTime.UtcNow;

    private void InitializeV3Interface()
    {
        var chrome = new WindowChrome
        {
            CaptionHeight = 44,
            ResizeBorderThickness = new Thickness(6),
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false
        };
        WindowChrome.SetWindowChrome(this, chrome);
        WindowChrome.SetIsHitTestVisibleInChrome(HeaderActions, true);
        foreach (UIElement child in HeaderActions.Children)
            WindowChrome.SetIsHitTestVisibleInChrome(child, true);

        StateChanged += (_, _) => UpdateMaximizeButton();
        PreviewMouseMove += (_, _) => RevealFullscreenControls();
        UpdateMaximizeButton();
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void CloseWindow_Click(object sender, RoutedEventArgs e) => Close();

    private void UpdateMaximizeButton()
    {
        bool maximized = WindowState == WindowState.Maximized;
        MaximizeButton.Content = maximized ? "\u2750" : "\u25A1";
        MaximizeButton.ToolTip = maximized ? "Restore" : "Maximize";
        AutomationProperties.SetName(MaximizeButton, maximized ? "Restore" : "Maximize");
    }

    private void FullScreen_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

    private void VideoArea_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && _mediaReady)
        {
            ToggleFullscreen();
            e.Handled = true;
        }
    }

    private void ToggleFullscreen()
    {
        if (!_fullscreen)
        {
            _previousWindowState = WindowState;
            _previousWindowStyle = WindowStyle;
            _previousResizeMode = ResizeMode;
            _savedChrome = WindowChrome.GetWindowChrome(this);

            WindowState = WindowState.Normal;
            WindowChrome.SetWindowChrome(this, null);
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;

            Header.Visibility = QueuePanel.Visibility = Visibility.Collapsed;
            SpacerColumn.Width = new GridLength(0);
            QueueColumn.Width = new GridLength(0);
            Root.Margin = new Thickness(0);
            WindowState = WindowState.Maximized;

            FullScreenButton.Content = "Exit fullscreen";
            _fullscreen = true;
            RevealFullscreenControls();
        }
        else
        {
            _fullscreen = false;
            WindowState = WindowState.Normal;
            WindowStyle = _previousWindowStyle;
            ResizeMode = _previousResizeMode;
            WindowChrome.SetWindowChrome(this, _savedChrome);

            Header.Visibility = QueuePanel.Visibility = PlaybackPanel.Visibility = Visibility.Visible;
            SpacerColumn.Width = new GridLength(8);
            QueueColumn.Width = new GridLength(250);
            Root.Margin = new Thickness(10);
            WindowState = _previousWindowState;
            FullScreenButton.Content = "Fullscreen";
        }
    }

    private void RevealFullscreenControls()
    {
        if (!_fullscreen || _closing) return;
        _lastControlActivity = DateTime.UtcNow;
        PlaybackPanel.Visibility = Visibility.Visible;
    }

    private void UpdateFullscreenControls()
    {
        if (!_fullscreen || _closing) return;
        if (!_playing || _scrubbing || PlaybackPanel.IsMouseOver)
        {
            RevealFullscreenControls();
            return;
        }
        if ((DateTime.UtcNow - _lastControlActivity).TotalSeconds >= 3)
            PlaybackPanel.Visibility = Visibility.Collapsed;
    }
}
