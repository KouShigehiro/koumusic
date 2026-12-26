using System.Diagnostics;
using System.Globalization;
using System.IO;
using KouMusic.Models;
using TagFile = TagLib.File;

namespace KouMusic.Services;

public sealed class AudioConversionService
{
    public static string FfmpegPath { get; } = Path.Combine(AppContext.BaseDirectory, "Tools", "ffmpeg.exe");

    public Task<AudioConversionResult> ConvertAsync(
        string inputPath,
        string destinationDirectory,
        TagEditorSettings settings,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return ConvertAsync(inputPath, destinationDirectory, null, settings.NcmOutputFormat, progress, cancellationToken);
    }

    public Task<AudioConversionResult> ConvertAsync(
        string inputPath,
        string destinationDirectory,
        string outputFormat,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default) =>
        ConvertAsync(inputPath, destinationDirectory, null, outputFormat, progress, cancellationToken);

    public async Task<AudioConversionResult> ConvertAsync(
        string inputPath,
        string destinationDirectory,
        string? preferredBaseName,
        string outputFormat,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(inputPath)) throw new ArgumentException("输入音频路径不能为空。", nameof(inputPath));
        inputPath = Path.GetFullPath(inputPath);
        if (!File.Exists(inputPath)) throw new FileNotFoundException("找不到待转换音频。", inputPath);
        var format = (outputFormat ?? "Original").Trim();
        if (format.Equals("Original", StringComparison.OrdinalIgnoreCase) || format.Length == 0)
        {
            progress?.Report(100);
            return new AudioConversionResult(inputPath, Path.GetExtension(inputPath).TrimStart('.'), false);
        }

        string extension;
        string codec;
        if (format.Equals("Flac", StringComparison.OrdinalIgnoreCase))
        {
            extension = "flac";
            codec = "flac";
        }
        else if (format.Equals("Wav", StringComparison.OrdinalIgnoreCase))
        {
            extension = "wav";
            codec = GetWavCodec(inputPath);
        }
        else
            throw new NotSupportedException($"不支持的输出格式：{outputFormat}");

        if (!File.Exists(FfmpegPath)) throw new FileNotFoundException("找不到 FFmpeg，请将 ffmpeg.exe 放入程序目录的 Tools 文件夹。", FfmpegPath);
        if (string.IsNullOrWhiteSpace(destinationDirectory)) throw new ArgumentException("输出目录不能为空。", nameof(destinationDirectory));
        destinationDirectory = Path.GetFullPath(destinationDirectory);
        Directory.CreateDirectory(destinationDirectory);
        var baseName = FileNameSanitizer.Clean(preferredBaseName ?? Path.GetFileNameWithoutExtension(inputPath));
        if (string.IsNullOrWhiteSpace(baseName)) baseName = "未命名歌曲";
        var temporaryPath = Path.Combine(destinationDirectory, $".{Guid.NewGuid():N}.{extension}");

        try
        {
            await RunFfmpegAsync(inputPath, temporaryPath, codec, extension, progress, cancellationToken).ConfigureAwait(false);
            if (!File.Exists(temporaryPath) || new FileInfo(temporaryPath).Length == 0)
                throw new InvalidDataException("FFmpeg 未生成有效音频文件。");
            var outputPath = GetAvailablePath(destinationDirectory, baseName, extension);
            File.Move(temporaryPath, outputPath);
            progress?.Report(100);
            return new AudioConversionResult(outputPath, extension, true);
        }
        finally
        {
            TryDelete(temporaryPath);
        }
    }

    private static async Task RunFfmpegAsync(
        string inputPath,
        string outputPath,
        string codec,
        string extension,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = FfmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("-hide_banner");
        startInfo.ArgumentList.Add("-nostdin");
        startInfo.ArgumentList.Add("-nostats");
        startInfo.ArgumentList.Add("-n");
        startInfo.ArgumentList.Add("-i");
        startInfo.ArgumentList.Add(inputPath);
        startInfo.ArgumentList.Add("-map");
        startInfo.ArgumentList.Add("0:a:0");
        startInfo.ArgumentList.Add("-map_metadata");
        startInfo.ArgumentList.Add("0");
        startInfo.ArgumentList.Add("-vn");
        startInfo.ArgumentList.Add("-sn");
        startInfo.ArgumentList.Add("-dn");
        startInfo.ArgumentList.Add("-c:a");
        startInfo.ArgumentList.Add(codec);
        if (extension == "flac")
        {
            startInfo.ArgumentList.Add("-compression_level");
            startInfo.ArgumentList.Add("8");
        }
        startInfo.ArgumentList.Add("-progress");
        startInfo.ArgumentList.Add("pipe:1");
        startInfo.ArgumentList.Add(outputPath);

        var durationSeconds = GetDurationSeconds(inputPath);
        using var process = new Process { StartInfo = startInfo };
        if (!process.Start()) throw new InvalidOperationException("无法启动 FFmpeg。");
        await using var cancellationRegistration = cancellationToken.Register(() => TryKill(process));
        var errorTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            while (await process.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
                ReportFfmpegProgress(line, durationSeconds, progress);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            TryKill(process);
            try { await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            throw;
        }

        var errors = await errorTask.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (process.ExitCode != 0)
        {
            var detail = errors.Trim();
            if (detail.Length > 4000) detail = detail[^4000..];
            throw new InvalidOperationException($"FFmpeg 转换失败（退出码 {process.ExitCode}）。{(string.IsNullOrWhiteSpace(detail) ? "" : "\n" + detail)}");
        }
    }

    private static void ReportFfmpegProgress(string line, double durationSeconds, IProgress<double>? progress)
    {
        if (progress is null) return;
        var separator = line.IndexOf('=');
        if (separator <= 0) return;
        var key = line[..separator];
        var value = line[(separator + 1)..];
        double? elapsedSeconds = null;
        if (key is "out_time_ms" or "out_time_us" &&
            long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var microseconds))
            elapsedSeconds = Math.Max(0, microseconds) / 1_000_000d;
        else if (key == "out_time" && TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out var elapsed))
            elapsedSeconds = Math.Max(0, elapsed.TotalSeconds);

        if (elapsedSeconds.HasValue && durationSeconds > 0)
            progress.Report(Math.Clamp(elapsedSeconds.Value * 100d / durationSeconds, 0, 99));
        else if (key == "progress" && value == "end")
            progress.Report(99);
    }

    private static double GetDurationSeconds(string path)
    {
        try
        {
            using var file = TagFile.Create(path);
            return file.Properties.Duration.TotalSeconds;
        }
        catch
        {
            return 0;
        }
    }

    private static string GetWavCodec(string path)
    {
        try
        {
            using var file = TagFile.Create(path);
            var bits = file.Properties.BitsPerSample;
            if (bits > 0 && bits <= 16) return "pcm_s16le";
            if (bits > 24) return "pcm_s32le";
        }
        catch { }
        return "pcm_s24le";
    }

    private static string GetAvailablePath(string directory, string baseName, string extension)
    {
        var path = Path.Combine(directory, $"{baseName}.{extension}");
        var index = 2;
        while (File.Exists(path)) path = Path.Combine(directory, $"{baseName} ({index++}).{extension}");
        return path;
    }

    private static void TryKill(Process process)
    {
        try { if (!process.HasExited) process.Kill(true); } catch { }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
