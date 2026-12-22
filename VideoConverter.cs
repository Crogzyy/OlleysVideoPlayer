using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OlleysVideoPlayer;

public sealed record ConversionProgress(double? Percentage, TimeSpan? Remaining);

public static class VideoConverter
{
    private static readonly string CacheDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "OlleysVideoPlayer", "VideoCache");

    // Inspect the file before handing it to Windows, avoiding codec prompts for
    // recognized incompatible formats such as HEVC and AV1.
    public static async Task<string> PrepareAsync(
        string inputPath,
        IProgress<string> progress,
        CancellationToken cancellationToken,
        IProgress<ConversionProgress>? conversionProgress = null,
        bool forceConvert = false)
    {
        inputPath = Path.GetFullPath(inputPath);
        if (!File.Exists(inputPath))
            throw new FileNotFoundException("The selected video does not exist.", inputPath);

        progress.Report("Checking video compatibility...");
        string result = await RunProcessAsync("ffprobe.exe",
            new[] { "-v", "error", "-show_streams", "-show_format", "-of", "json", inputPath },
            cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        using var document = JsonDocument.Parse(result);
        var root = document.RootElement;
        if (!root.TryGetProperty("streams", out var streamsElement)
            || streamsElement.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("No media streams were found.");

        var streams = streamsElement.EnumerateArray().ToArray();
        var videoStreams = streams.Where(s =>
            ReadString(s, "codec_type") == "video" && !IsAttachedPicture(s)).ToArray();
        var audioStreams = streams.Where(s => ReadString(s, "codec_type") == "audio").ToArray();

        if (videoStreams.Length == 0)
            throw new InvalidOperationException("No playable video stream was found.");

        JsonElement video = videoStreams[0];
        string codec = ReadString(video, "codec_name") ?? "unknown";
        string pixelFormat = ReadString(video, "pix_fmt") ?? "unknown";
        int videoIndex = video.GetProperty("index").GetInt32();

        bool compatibleVideo = videoStreams.Length == 1 && codec == "h264" && pixelFormat == "yuv420p";
        bool compatibleAudio = audioStreams.All(s => ReadString(s, "codec_name") == "aac");
        bool compatibleContainer = Path.GetExtension(inputPath).Equals(".mp4", StringComparison.OrdinalIgnoreCase);

        if (!forceConvert && compatibleVideo && compatibleAudio && compatibleContainer)
        {
            progress.Report("Video is compatible.");
            return inputPath;
        }

        double durationSeconds = root.TryGetProperty("format", out var format) ? ReadDuration(format) : 0;
        if (durationSeconds <= 0) durationSeconds = ReadDuration(video);

        return await ConvertAsync(inputPath, codec, videoIndex, durationSeconds,
            progress, cancellationToken, conversionProgress).ConfigureAwait(false);
    }

    private static async Task<string> ConvertAsync(
        string inputPath,
        string videoCodec,
        int videoIndex,
        double durationSeconds,
        IProgress<string> progress,
        CancellationToken cancellationToken,
        IProgress<ConversionProgress>? conversionProgress)
    {
        Directory.CreateDirectory(CacheDirectory);
        string cacheKey = CreateCacheKey(inputPath);
        string outputPath = Path.Combine(CacheDirectory, $"{cacheKey}.mp4");

        if (File.Exists(outputPath) && new FileInfo(outputPath).Length > 0)
        {
            progress.Report("Using cached converted video...");
            conversionProgress?.Report(new ConversionProgress(100, TimeSpan.Zero));
            return outputPath;
        }

        string temporaryPath = Path.Combine(CacheDirectory, $"{cacheKey}-{Guid.NewGuid():N}.mp4");
        progress.Report($"Converting {videoCodec.ToUpperInvariant()} to H.264...");
        conversionProgress?.Report(new ConversionProgress(null, null));
        var stopwatch = Stopwatch.StartNew();

        try
        {
            await RunProcessAsync("ffmpeg.exe",
                new[]
                {
                    "-hide_banner", "-loglevel", "error", "-nostdin", "-nostats",
                    "-progress", "pipe:1", "-stats_period", "0.5", "-y",
                    "-i", inputPath,
                    "-map", $"0:{videoIndex}", "-map", "0:a:0?",
                    "-c:v", "libx264", "-preset", "veryfast", "-crf", "21",
                    "-pix_fmt", "yuv420p",
                    "-vf", "pad=ceil(iw/2)*2:ceil(ih/2)*2",
                    "-c:a", "aac", "-b:a", "192k", "-ac", "2",
                    "-sn", "-dn", "-movflags", "+faststart",
                    temporaryPath
                },
                cancellationToken,
                line =>
                {
                    const string prefix = "out_time_us=";
                    if (durationSeconds <= 0 || !line.StartsWith(prefix, StringComparison.Ordinal))
                        return;
                    if (!long.TryParse(line[prefix.Length..], NumberStyles.Integer,
                            CultureInfo.InvariantCulture, out long microseconds))
                        return;

                    double fraction = Math.Clamp(microseconds / 1_000_000d / durationSeconds, 0, 1);
                    double percentage = Math.Min(99.9, fraction * 100);
                    TimeSpan? remaining = null;
                    if (fraction > 0.01 && stopwatch.Elapsed.TotalSeconds > 1)
                    {
                        double elapsed = stopwatch.Elapsed.TotalSeconds;
                        double seconds = Math.Max(0, elapsed / fraction - elapsed);
                        if (double.IsFinite(seconds) && seconds < TimeSpan.FromDays(30).TotalSeconds)
                            remaining = TimeSpan.FromSeconds(seconds);
                    }
                    conversionProgress?.Report(new ConversionProgress(percentage, remaining));
                }).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(temporaryPath) || new FileInfo(temporaryPath).Length == 0)
                throw new InvalidOperationException("FFmpeg did not produce a valid output file.");

            // Completed copies alone use the final cache name. A second running
            // player may have filled this same cache entry during conversion.
            try
            {
                File.Move(temporaryPath, outputPath, overwrite: false);
            }
            catch (IOException) when (File.Exists(outputPath) && new FileInfo(outputPath).Length > 0)
            {
                // Same source fingerprint: reuse the completed copy.
            }

            conversionProgress?.Report(new ConversionProgress(100, TimeSpan.Zero));
            progress.Report("Conversion complete.");
            return outputPath;
        }
        finally
        {
            TryDeleteFile(temporaryPath);
        }
    }

    // Look in an explicitly configured folder, beside the application, in PATH
    // (including the current user/machine PATH), and common WinGet locations.
    // This avoids stale-PATH issues when the editor was open during installation.
    private static string FindExecutable(string executable)
    {
        var directories = new List<string?> { Environment.GetEnvironmentVariable("OLLEYS_FFMPEG_BIN"),
            AppContext.BaseDirectory,
            Path.Combine(AppContext.BaseDirectory, "ffmpeg", "bin"),
            Path.Combine(AppContext.BaseDirectory, "tools", "ffmpeg", "bin") };

        foreach (var target in new[] { EnvironmentVariableTarget.Process,
                                      EnvironmentVariableTarget.User,
                                      EnvironmentVariableTarget.Machine })
        {
            string? path = Environment.GetEnvironmentVariable("Path", target);
            if (!string.IsNullOrWhiteSpace(path)) directories.AddRange(path.Split(Path.PathSeparator));
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string winget = Path.Combine(localAppData, "Microsoft", "WinGet");
        directories.Add(Path.Combine(winget, "Links"));

        string packages = Path.Combine(winget, "Packages");
        try
        {
            if (Directory.Exists(packages))
            {
                foreach (string package in Directory.EnumerateDirectories(packages, "Gyan.FFmpeg*"))
                {
                    directories.Add(package);
                    directories.Add(Path.Combine(package, "bin"));
                    foreach (string sub in Directory.EnumerateDirectories(package))
                        directories.Add(Path.Combine(sub, "bin"));
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        foreach (string? rawDirectory in directories)
        {
            if (string.IsNullOrWhiteSpace(rawDirectory)) continue;
            try
            {
                string directory = Environment.ExpandEnvironmentVariables(rawDirectory.Trim().Trim('"'));
                if (!Path.IsPathFullyQualified(directory)) continue;
                string candidate = Path.Combine(directory, executable);
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException) { }
            catch (IOException) { }
        }

        throw new InvalidOperationException(
            $"Could not locate {executable}. Install FFmpeg with 'winget install --id Gyan.FFmpeg -e', " +
            "restart the player, or set OLLEYS_FFMPEG_BIN to its bin directory.");
    }

    internal static async Task<string> RunProcessAsync(
        string executable,
        IEnumerable<string> arguments,
        CancellationToken cancellationToken,
        Action<string>? onOutput = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string executablePath = FindExecutable(executable);
        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        foreach (string argument in arguments) startInfo.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start()) throw new InvalidOperationException($"Unable to start {executable}.");
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException($"Could not start {executable}: {ex.Message}", ex);
        }

        using var registration = cancellationToken.Register(() => TryKillProcess(process));
        Task<string> outputTask = ReadProcessOutputAsync(process.StandardOutput, onOutput);
        Task<string> errorTask = process.StandardError.ReadToEndAsync();

        await process.WaitForExitAsync().ConfigureAwait(false);
        string output = await outputTask.ConfigureAwait(false);
        string error = await errorTask.ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{executable} failed:\n{error.Trim()}");
        return output;
    }

    private static async Task<string> ReadProcessOutputAsync(StreamReader reader, Action<string>? onOutput)
    {
        if (onOutput == null) return await reader.ReadToEndAsync().ConfigureAwait(false);
        while (await reader.ReadLineAsync().ConfigureAwait(false) is string line)
            onOutput(line);
        return string.Empty;
    }

    private static string CreateCacheKey(string inputPath)
    {
        var file = new FileInfo(inputPath);
        string identifier = $"V1|{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identifier)));
    }

    private static string? ReadString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static double ReadDuration(JsonElement element) =>
        double.TryParse(ReadString(element, "duration"), NumberStyles.Float,
            CultureInfo.InvariantCulture, out double seconds) && double.IsFinite(seconds) && seconds > 0
            ? seconds : 0;

    private static bool IsAttachedPicture(JsonElement stream) =>
        stream.TryGetProperty("disposition", out var disposition) &&
        disposition.TryGetProperty("attached_pic", out var attachedPicture) &&
        attachedPicture.ValueKind == JsonValueKind.Number &&
        attachedPicture.GetInt32() == 1;

    private static void TryKillProcess(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (Win32Exception) { }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
