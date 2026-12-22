using System.Windows;

namespace OlleysVideoPlayer;

public partial class MainWindow
{
    private void OpenEditor_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (_loading)
        {
            CancelVideoPreparation();

            _loading = false;
            _mediaReady = false;
            _playing = false;
            _finished = false;
            _scrubbing = false;

            Player.Close();

            Player.Source = null;

            ResetTimeline();

            UpdatePlaybackButton();

            EmptyState.Visibility =
                Visibility.Visible;

            EmptyMessage.Text =
                "Press play to resume";

            StatusText.Text = 
                "Preparation paused for editing.";
        }

        if (_playing)
        {
            Player.Pause();

            _playing = false;

            StatusText.Text = "Paused";

            UpdatePlaybackButton();
        }

        var editor = new EditorWindow(
            _currentVideo?.FilePath)
        {
            Owner = this
        };

        editor.ShowDialog();
    }
}