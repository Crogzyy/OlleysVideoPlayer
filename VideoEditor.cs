using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace OlleysVideoPlayer;

public sealed record SourceVideo(
    string FilePath,
    double Duration,
    int VideoIndex,
    int? AudioIndex,
    int Width,
    int Height)
{
    public string Name =>
        Path.GetFileName(FilePath);
}

public sealed record EditSegment(
    SourceVideo Source,
    double In,
    double Out,
    double Gain,
    bool Muted,
    double Speed,
    double FadeIn,
    double FadeOut)
{
    public double OutputDuration =>
        (Out - In) / Speed;
}

public sealed class EditorClip : INotifyPropertyChanged
{
    public EditSegment Segment { get; private set; }

    public string Name => Segment.Source.Name;

    public string Summary =>
        $"{VideoEditor.FormatTime(Segment.In)} - " +
        $"{VideoEditor.FormatTime(Segment.Out)} | " +
        $"{(Segment.Muted ? "Mute" : $"{Segment.Gain * 100:0}%")} | " +
        $"{Segment.Speed:0.##}x";

    public string DurationText =>
        VideoEditor.FormatTime(Segment.OutputDuration);

    public EditorClip(EditSegment segment)
    {
        Segment = segment;
    }

    public void Update(EditSegment segment)
    {
        Segment = segment;

        PropertyChanged?.Invoke(this,
            new PropertyChangedEventArgs(nameof(Segment)));

        PropertyChanged?.Invoke(this,
            new PropertyChangedEventArgs(nameof(Summary)));

        PropertyChanged?.Invoke(this,
            new PropertyChangedEventArgs(nameof(DurationText)));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed record ExportSettings(
    int Width,
    int Height,
    int Fps,
    int Quality);

public sealed record ExportProgress(
    double? Percentage,
    TimeSpan? Remaining,
    string Message);

public static class VideoEditor
{
    public const int MaximumClips = 24;

    public const double MinimumClipDuration = 0.05;

    // Inspect video metadata

    public static async Task<SourceVideo> InspectAsync(
        string path,
        CancellationToken cancellationToken)
    {
        path = Path.GetFullPath(path);

        if (!File.Exists(path))
        {
            throw new FileNotFoundException(
                "The video was not found.",
                path);
        }

        string result =
            await VideoConverter.RunProcessAsync(
                "ffprobe.exe",
                new[]
                {
                    "-v", "error",
                    "-show_streams",
                    "-show_format",
                    "-of", "json",
                    path
                },
                cancellationToken);

        using var document = JsonDocument.Parse(result);

        JsonElement root = document.RootElement;

        var streams = root.GetProperty("streams")
            .EnumerateArray()
            .ToArray();

        JsonElement video = streams.FirstOrDefault(s =>
            ReadString(s, "codec_type") == "video" &&
            !IsAttachedPicture(s));

        if (video.ValueKind == JsonValueKind.Undefined)
        {
            throw new InvalidOperationException(
                "No video stream was found.");
        }

        JsonElement audio = streams.FirstOrDefault(s =>
            ReadString(s, "codec_type") == "audio");

        double duration = ReadDuration(video);

        if (duration <= 0 &&
            root.TryGetProperty("format", out var format))
        {
            duration = ReadDuration(format);
        }

        if (duration < MinimumClipDuration)
        {
            throw new InvalidOperationException(
                "Unable to determine video duration.");
        }

        return new SourceVideo(
            path,
            duration,
            video.GetProperty("index").GetInt32(),
            audio.ValueKind == JsonValueKind.Undefined
                ? null
                : audio.GetProperty("index").GetInt32(),
            video.GetProperty("width").GetInt32(),
            video.GetProperty("height").GetInt32());
    }

    // Validate clip properties

    public static void Validate(EditSegment segment)
    {
        if (!File.Exists(segment.Source.FilePath))
        {
            throw new FileNotFoundException(
                "A source video is missing.",
                segment.Source.FilePath);
        }

        if (!double.IsFinite(segment.In) ||
            !double.IsFinite(segment.Out) ||
            segment.In < 0 ||
            segment.Out > segment.Source.Duration + 0.0001 ||
            segment.Out - segment.In < MinimumClipDuration)
        {
            throw new ArgumentException(
                "Invalid clip start or end point.");
        }

        if (!double.IsFinite(segment.Gain) ||
            segment.Gain < 0 ||
            segment.Gain > 2)
        {
            throw new ArgumentException(
                "Volume must be between 0% and 200%.");
        }

        if (!double.IsFinite(segment.Speed) ||
            segment.Speed < 0.5 ||
            segment.Speed > 2)
        {
            throw new ArgumentException(
                "Speed must be between 0.5x and 2x.");
        }

        if (!double.IsFinite(segment.FadeIn) ||
            !double.IsFinite(segment.FadeOut) ||
            segment.FadeIn < 0 ||
            segment.FadeOut < 0 ||
            segment.FadeIn + segment.FadeOut >
                segment.OutputDuration + 0.0001)
        {
            throw new ArgumentException(
                "Audio fades must fit inside the clip.");
        }
    }

    // Export edited video

    public static async Task ExportAsync(
        IReadOnlyList<EditSegment> segments,
        ExportSettings settings,
        string outputPath,
        IProgress<ExportProgress> progress,
        CancellationToken cancellationToken)
    {
        if (segments.Count is < 1 or > MaximumClips)
        {
            throw new ArgumentException(
                $"Add 1 to {MaximumClips} clips.");
        }

        if (settings.Width < 2 ||
            settings.Height < 2 ||
            settings.Width % 2 != 0 ||
            settings.Height % 2 != 0 ||
            settings.Fps is not (24 or 30 or 60) ||
            settings.Quality is < 16 or > 28)
        {
            throw new ArgumentException(
                "Invalid export settings.");
        }

        outputPath = Path.GetFullPath(outputPath);

        if (!Path.GetExtension(outputPath).Equals(
                ".mp4",
                StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                "The output file must be an MP4.");
        }

        foreach (var segment in segments)
        {
            Validate(segment);

            if (segment.OutputDuration < 1d / settings.Fps)
            {
                throw new ArgumentException(
                    "A clip is shorter than one output frame.");
            }

            if (string.Equals(
                    Path.GetFullPath(segment.Source.FilePath),
                    outputPath,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException(
                    "You cannot overwrite an original source video.");
            }
        }

        string? directory =
            Path.GetDirectoryName(outputPath);

        if (directory == null ||
            !Directory.Exists(directory))
        {
            throw new DirectoryNotFoundException(
                "The export folder does not exist.");
        }

        string temporaryPath = Path.Combine(
            directory,
            $".olley-export-{Guid.NewGuid():N}.mp4");

        double totalDuration =
            segments.Sum(s => s.OutputDuration);

        var stopwatch = Stopwatch.StartNew();

        var arguments = new List<string>
        {
            "-hide_banner",
            "-loglevel", "error",
            "-nostdin",
            "-nostats",
            "-progress", "pipe:1",
            "-stats_period", "0.5",
            "-y"
        };

        var filters = new List<string>();

        for (int i = 0; i < segments.Count; i++)
        {
            EditSegment segment = segments[i];

            double sourceDuration =
                segment.Out - segment.In;

            double outputDuration =
                segment.OutputDuration;

            arguments.AddRange(new[]
            {
                "-threads", "2",
                "-ss", Number(segment.In),
                "-t", Number(sourceDuration),
                "-i", segment.Source.FilePath
            });

            string width = Number(settings.Width);
            string height = Number(settings.Height);

            string videoFilter =
                $"[{i}:{segment.Source.VideoIndex}]" +
                $"trim=duration={Number(sourceDuration)}," +
                $"setpts=(PTS-STARTPTS)/{Number(segment.Speed)}," +
                $"scale=w='max(2,trunc(min({width},{height}*dar)/2)*2)'" +
                $":h='max(2,trunc(min({height},{width}/dar)/2)*2)'," +
                "setsar=1," +
                $"pad={width}:{height}:(ow-iw)/2:(oh-ih)/2:color=black," +
                $"fps={settings.Fps},format=yuv420p," +
                $"tpad=stop_mode=clone:stop_duration={Number(outputDuration)}," +
                $"trim=duration={Number(outputDuration)}," +
                $"setpts=PTS-STARTPTS[v{i}]";

            filters.Add(videoFilter);

            string audioFilter;

            if (segment.Muted ||
                segment.Source.AudioIndex == null ||
                segment.Gain == 0)
            {
                audioFilter =
                    "anullsrc=r=48000:cl=stereo," +
                    $"atrim=duration={Number(outputDuration)}," +
                    "asetpts=PTS-STARTPTS," +
                    $"aformat=sample_fmts=fltp:channel_layouts=stereo[a{i}]";
            }
            else
            {
                audioFilter =
                    $"[{i}:{segment.Source.AudioIndex.Value}]" +
                    $"atrim=duration={Number(sourceDuration)}," +
                    "asetpts=PTS-STARTPTS," +
                    "aresample=48000:async=1:first_pts=0," +
                    "aformat=sample_fmts=fltp:channel_layouts=stereo," +
                    $"atempo={Number(segment.Speed)}," +
                    $"volume={Number(segment.Gain)}," +
                    $"apad=whole_dur={Number(outputDuration)}," +
                    $"atrim=duration={Number(outputDuration)}";

                if (segment.FadeIn > 0)
                {
                    audioFilter +=
                        $",afade=t=in:st=0:d={Number(segment.FadeIn)}";
                }

                if (segment.FadeOut > 0)
                {
                    double fadeStart = Math.Max(
                        0,
                        outputDuration - segment.FadeOut);

                    audioFilter +=
                        $",afade=t=out:st={Number(fadeStart)}" +
                        $":d={Number(segment.FadeOut)}";
                }

                audioFilter +=
                    $",asetpts=PTS-STARTPTS[a{i}]";
            }

            filters.Add(audioFilter);
        }

        string joined = string.Concat(
            Enumerable.Range(0, segments.Count)
                .Select(i => $"[v{i}][a{i}]"));

        filters.Add(
            $"{joined}concat=n={segments.Count}:v=1:a=1[vout][aout]");

        arguments.AddRange(new[]
        {
            "-filter_complex_threads", "2",
            "-filter_complex",
            string.Join(";", filters),

            "-map", "[vout]",
            "-map", "[aout]",

            "-c:v", "libx264",
            "-preset", "veryfast",
            "-crf", Number(settings.Quality),
            "-pix_fmt", "yuv420p",

            "-c:a", "aac",
            "-b:a", "192k",
            "-ar", "48000",
            "-ac", "2",

            "-movflags", "+faststart",

            temporaryPath
        });

        if (arguments.Sum(a => a.Length + 3) > 28000)
        {
            throw new InvalidOperationException(
                "The timeline is too large for one export.");
        }

        progress.Report(
            new ExportProgress(
                null,
                null,
                "Preparing export..."));

        try
        {
            await VideoConverter.RunProcessAsync(
                "ffmpeg.exe",
                arguments,
                cancellationToken,
                line =>
                {
                    const string prefix = "out_time_us=";

                    if (!line.StartsWith(
                            prefix,
                            StringComparison.Ordinal))
                    {
                        return;
                    }

                    if (!long.TryParse(
                            line[prefix.Length..],
                            NumberStyles.Integer,
                            CultureInfo.InvariantCulture,
                            out long microseconds))
                    {
                        return;
                    }

                    double fraction = Math.Clamp(
                        microseconds / 1_000_000d / totalDuration,
                        0,
                        1);

                    double percentage =
                        Math.Min(99.9, fraction * 100);

                    TimeSpan? remaining = null;

                    if (fraction > 0.01 &&
                        stopwatch.Elapsed.TotalSeconds > 1)
                    {
                        double elapsed =
                            stopwatch.Elapsed.TotalSeconds;

                        double seconds =
                            Math.Max(0, elapsed / fraction - elapsed);

                        if (double.IsFinite(seconds) &&
                            seconds < TimeSpan.FromDays(30).TotalSeconds)
                        {
                            remaining =
                                TimeSpan.FromSeconds(seconds);
                        }
                    }

                    progress.Report(
                        new ExportProgress(
                            percentage,
                            remaining,
                            "Rendering edited video..."));
                });

            cancellationToken.ThrowIfCancellationRequested();

            if (!File.Exists(temporaryPath) ||
                new FileInfo(temporaryPath).Length == 0)
            {
                throw new InvalidOperationException(
                    "FFmpeg did not create an output file.");
            }

            File.Move(
                temporaryPath,
                outputPath,
                overwrite: true);

            progress.Report(
                new ExportProgress(
                    100,
                    TimeSpan.Zero,
                    "Export complete."));
        }
        finally
        {
            try
            {
                if (File.Exists(temporaryPath))
                {
                    File.Delete(temporaryPath);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    // Utilities

    private static string Number(double number)
    {
        return number.ToString(
            "0.######",
            CultureInfo.InvariantCulture);
    }

    public static string FormatTime(double seconds)
    {
        if (!double.IsFinite(seconds))
        {
            return "00:00.000";
        }

        TimeSpan time =
            TimeSpan.FromSeconds(Math.Max(0, seconds));

        return time.TotalHours >= 1
            ? $"{(int)time.TotalHours}:{time.Minutes:00}:" +
              $"{time.Seconds:00}.{time.Milliseconds:000}"
            : $"{time.Minutes:00}:{time.Seconds:00}." +
              $"{time.Milliseconds:000}";
    }

    private static string? ReadString(
        JsonElement element,
        string property)
    {
        return element.TryGetProperty(property, out var value) &&
            value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
    }

    private static double ReadDuration(JsonElement element)
    {
        return double.TryParse(
                   ReadString(element, "duration"),
                   NumberStyles.Float,
                   CultureInfo.InvariantCulture,
                   out double duration) &&
               double.IsFinite(duration) &&
               duration > 0
            ? duration
            : 0;
    }

    private static bool IsAttachedPicture(JsonElement stream)
    {
        return stream.TryGetProperty(
                   "disposition",
                   out var disposition) &&

               disposition.TryGetProperty(
                   "attached_pic",
                   out var attachedPicture) &&

               attachedPicture.ValueKind ==
                   JsonValueKind.Number &&

               attachedPicture.GetInt32() == 1;
    }
}