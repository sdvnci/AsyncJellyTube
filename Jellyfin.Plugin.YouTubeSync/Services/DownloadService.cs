using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.YouTubeSync.Configuration;
using Jellyfin.Plugin.YouTubeSync.Metadata;
using Jellyfin.Plugin.YouTubeSync.Playback;
using Jellyfin.Plugin.YouTubeSync.Sync;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTubeSync.Services;

/// <summary>The state of a prepared download (the single-file MP4 the browser fetches).</summary>
public sealed class DownloadJob
{
    /// <summary>Gets the YouTube video ID.</summary>
    public string VideoId { get; init; } = string.Empty;

    /// <summary>Gets or sets the video title (used for the download's filename).</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets the state: queued, preparing, ready or failed.</summary>
    public string State { get; set; } = "queued";

    /// <summary>Gets or sets the path of the finished MP4.</summary>
    public string FinalPath { get; set; } = string.Empty;

    /// <summary>Gets or sets the path of the MP4 being written.</summary>
    public string TempPath { get; set; } = string.Empty;

    /// <summary>Gets or sets the size YouTube reports for the streams being copied, when known.</summary>
    public long? EstimatedBytes { get; set; }

    /// <summary>Gets or sets the failure reason.</summary>
    public string Error { get; set; } = string.Empty;

    /// <summary>Gets or sets the time the job started.</summary>
    public DateTime StartedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Handles downloads for YouTube videos. Whenever a video is requested for download the plugin:
/// 1. registers it as a flat entry in the saved-downloads library (.strm + .nfo + poster directly in the folder),
/// 2. prepares a single-file MP4 in Jellyfin's cache (ffmpeg -c copy, no re-encode) so the browser can be given an
///    exact Content-Length (and Range support) instead of an open-ended chunked stream, and
/// 3. serves that file as an attachment.
/// </summary>
public sealed class DownloadService : IDisposable
{
    private static readonly TimeSpan CacheMaxAge = TimeSpan.FromDays(7);

    private readonly ILibraryManager _libraryManager;
    private readonly ILibraryMonitor _libraryMonitor;
    private readonly YtDlpService _ytDlpService;
    private readonly ILogger<DownloadService> _logger;
    private readonly string _cacheDirectory;
    private readonly ConcurrentDictionary<string, DownloadJob> _jobs = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _prepareGate = new(2, 2);

    /// <summary>Initializes a new instance of the <see cref="DownloadService"/> class.</summary>
    public DownloadService(
        ILibraryManager libraryManager,
        ILibraryMonitor libraryMonitor,
        YtDlpService ytDlpService,
        IApplicationPaths applicationPaths,
        ILogger<DownloadService> logger)
    {
        _libraryManager = libraryManager;
        _libraryMonitor = libraryMonitor;
        _ytDlpService = ytDlpService;
        _logger = logger;
        _cacheDirectory = Path.Combine(applicationPaths.CachePath, "youtubesync-downloads");
    }

    /// <summary>Returns the directory holding saved downloads, or an empty string when it cannot be derived.</summary>
    public static string GetDownloadsDirectory(PluginConfiguration config)
    {
        if (!string.IsNullOrWhiteSpace(config.DownloadsLibraryPath))
        {
            return config.DownloadsLibraryPath;
        }

        var baseDir = (config.LibraryBasePath ?? string.Empty).TrimEnd('/', '\\');
        var parent = Path.GetDirectoryName(baseDir);
        return string.IsNullOrEmpty(parent) ? string.Empty : Path.Combine(parent, "youtube_saved");
    }

    /// <summary>
    /// Writes (or updates) the flat library entry for a video: <c>Title [id].strm</c>, <c>.nfo</c> and
    /// <c>-poster.*</c> in the downloads folder. The .strm points at the same resolve endpoint as the
    /// YouTube library, so playback on the downloads page uses the normal pipeline.
    /// </summary>
    public async Task<bool> RegisterSavedVideoAsync(VideoMetadata metadata, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration;
        if (config is null || string.IsNullOrWhiteSpace(metadata.VideoId))
        {
            return false;
        }

        var directory = GetDownloadsDirectory(config);
        if (string.IsNullOrWhiteSpace(directory))
        {
            return false;
        }

        try
        {
            Directory.CreateDirectory(directory);
            var baseName = SyncSeasonLayout.BuildVideoFolderName(metadata.Title, metadata.VideoId);
            if (string.IsNullOrWhiteSpace(metadata.SyncId))
            {
                metadata.SyncId = metadata.VideoId;
            }

            var changed = false;

            var strmPath = Path.Combine(directory, baseName + ".strm");
            var resolverUrl = $"{config.JellyfinBaseUrl.TrimEnd('/')}/YouTubeSync/play/{metadata.VideoId}";
            changed |= await WriteTextIfChangedAsync(strmPath, resolverUrl, cancellationToken).ConfigureAwait(false);

            var posterBase = baseName + "-poster";
            var thumbFileName = string.IsNullOrWhiteSpace(metadata.ThumbnailUrl)
                ? string.Empty
                : SyncArtworkHelper.GetArtworkFileName(metadata.ThumbnailUrl, posterBase);
            if (!string.IsNullOrWhiteSpace(metadata.ThumbnailUrl))
            {
                await SyncArtworkHelper.DownloadArtworkAsync(
                    _logger, metadata.ThumbnailUrl, directory, new[] { posterBase }, cancellationToken).ConfigureAwait(false);
            }

            var posterPath = SyncArtworkHelper.FindArtworkVariant(directory, posterBase) ?? string.Empty;
            var nfoPath = Path.Combine(directory, baseName + ".nfo");
            var nfo = SyncNfoBuilder.BuildMovieVideoNfo(metadata, string.Empty, thumbFileName, posterPath);
            changed |= await WriteTextIfChangedAsync(nfoPath, nfo, cancellationToken).ConfigureAwait(false);

            if (changed)
            {
                // Only tell the library monitor about this entry; a full library scan re-probes every
                // other library on the server and spikes the CPU for minutes.
                _libraryMonitor.ReportFileSystemChanged(strmPath);
                _libraryMonitor.ReportFileSystemChanged(nfoPath);
                if (!string.IsNullOrWhiteSpace(posterPath))
                {
                    _libraryMonitor.ReportFileSystemChanged(posterPath);
                }

                _logger.LogInformation("Registered download {VideoId} in the downloads library as {BaseName}", metadata.VideoId, baseName);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Failed to register {VideoId} in the downloads library", metadata.VideoId);
            return false;
        }
    }

    /// <summary>
    /// Returns the current state of a download, starting the MP4 preparation when it isn't cached yet.
    /// </summary>
    public DownloadJob GetOrStart(string videoId, string title)
    {
        var job = _jobs.GetOrAdd(videoId, CreateJob);
        if (!string.IsNullOrWhiteSpace(title))
        {
            job.Title = title;
        }

        lock (job)
        {
            if (File.Exists(job.FinalPath))
            {
                job.State = "ready";
                job.Error = string.Empty;
                return job;
            }

            if (job.State == "ready" || job.State == "failed")
            {
                job.State = "queued";
            }

            if (job.State == "queued")
            {
                job.State = "preparing";
                job.Error = string.Empty;
                job.EstimatedBytes = null;
                job.StartedUtc = DateTime.UtcNow;
                _ = Task.Run(() => PrepareAsync(job));
            }

            return job;
        }
    }

    /// <summary>Returns a snapshot of a download job, or a ready one when the cached file exists.</summary>
    public DownloadJob? GetSnapshot(string videoId)
    {
        if (_jobs.TryGetValue(videoId, out var job))
        {
            return job;
        }

        var candidate = Path.Combine(_cacheDirectory, videoId + ".mp4");
        if (File.Exists(candidate))
        {
            return new DownloadJob
            {
                VideoId = videoId,
                Title = TryGetSavedTitle(videoId) ?? string.Empty,
                State = "ready",
                FinalPath = candidate,
                TempPath = candidate + ".part",
                StartedUtc = DateTime.UtcNow
            };
        }

        return null;
    }

    /// <summary>Recovers a cached download's title from its sidecar file or its downloads-library entry.</summary>
    private string? TryGetSavedTitle(string videoId)
    {
        try
        {
            var sidecar = Path.Combine(_cacheDirectory, videoId + ".title");
            if (File.Exists(sidecar))
            {
                var saved = File.ReadAllText(sidecar).Trim();
                if (!string.IsNullOrWhiteSpace(saved))
                {
                    return saved;
                }
            }

            var config = Plugin.Instance?.Configuration;
            if (config is not null)
            {
                var directory = GetDownloadsDirectory(config);
                if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
                {
                    var match = Directory.EnumerateFiles(directory, "*.strm")
                        .FirstOrDefault(f => Path.GetFileName(f).EndsWith($"[{videoId}].strm", StringComparison.OrdinalIgnoreCase));
                    if (match is not null)
                    {
                        var name = Path.GetFileNameWithoutExtension(match);
                        var bracket = name.LastIndexOf(" [", StringComparison.Ordinal);
                        if (bracket > 0)
                        {
                            return name[..bracket].Trim();
                        }
                    }
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return null;
    }

    /// <summary>Returns whether a flat library entry for the video already exists in the downloads folder.</summary>
    public bool IsRegistered(string videoId)
    {
        var config = Plugin.Instance?.Configuration;
        if (config is null)
        {
            return false;
        }

        var directory = GetDownloadsDirectory(config);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return false;
        }

        try
        {
            return Directory.EnumerateFiles(directory, "*.strm")
                .Any(f => f.Contains($"[{videoId}]", StringComparison.OrdinalIgnoreCase));
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>Returns the path of the prepared MP4 when it exists.</summary>
    public string? GetReadyFile(string videoId)
    {
        var job = GetSnapshot(videoId);
        return job is not null && File.Exists(job.FinalPath) ? job.FinalPath : null;
    }

    /// <summary>Returns the number of bytes written so far for a job, when a partial/finished file exists.</summary>
    public long GetProgressBytes(DownloadJob job)
    {
        try
        {
            if (File.Exists(job.FinalPath))
            {
                return new FileInfo(job.FinalPath).Length;
            }

            if (File.Exists(job.TempPath))
            {
                return new FileInfo(job.TempPath).Length;
            }
        }
        catch (IOException)
        {
        }

        return 0;
    }

    private DownloadJob CreateJob(string videoId)
    {
        var finalPath = Path.Combine(_cacheDirectory, videoId + ".mp4");
        return new DownloadJob
        {
            VideoId = videoId,
            FinalPath = finalPath,
            TempPath = finalPath + ".part"
        };
    }

    private async Task PrepareAsync(DownloadJob job)
    {
        await _prepareGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var source = await _ytDlpService.GetDownloadSourceAsync(job.VideoId, CancellationToken.None).ConfigureAwait(false);
            if (source is null)
            {
                job.State = "failed";
                job.Error = "No downloadable format available for this video.";
                _logger.LogWarning("Download preparation failed for {VideoId}: no input URLs.", job.VideoId);
                CleanupFailedDownload(job);
                return;
            }

            job.EstimatedBytes = source.EstimatedBytes;
            Directory.CreateDirectory(_cacheDirectory);
            TryDelete(job.TempPath);
            TryDelete(job.FinalPath);

            var process = CreatePrepareProcess(source.Input, job.TempPath);
            var stderr = new StringBuilder();
            process.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data) && stderr.Length < 4000)
                {
                    stderr.AppendLine(e.Data);
                }
            };

            try
            {
                process.Start();
                process.BeginErrorReadLine();
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                job.State = "failed";
                job.Error = ex.Message;
                _logger.LogWarning(ex, "Failed to run ffmpeg for download {VideoId}", job.VideoId);
                process.Dispose();
                CleanupFailedDownload(job);
                return;
            }

            var tempInfo = new FileInfo(job.TempPath);
            if (process.ExitCode != 0 || !tempInfo.Exists || tempInfo.Length == 0)
            {
                job.State = "failed";
                job.Error = $"ffmpeg exited with code {process.ExitCode}.";
                _logger.LogWarning(
                    "Download preparation for {VideoId} failed (ffmpeg code {Code}): {Error}",
                    job.VideoId,
                    process.ExitCode,
                    stderr.ToString().Trim());
                CleanupFailedDownload(job);
                process.Dispose();
                return;
            }

            File.Move(job.TempPath, job.FinalPath, overwrite: true);
            if (!string.IsNullOrWhiteSpace(job.Title))
            {
                try
                {
                    await File.WriteAllTextAsync(Path.Combine(_cacheDirectory, job.VideoId + ".title"), job.Title).ConfigureAwait(false);
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }

            job.State = "ready";
            _logger.LogInformation("Prepared download for {VideoId}: {Bytes} bytes", job.VideoId, tempInfo.Length);
            process.Dispose();
            CleanupOldFiles();
        }
        catch (Exception ex)
        {
            job.State = "failed";
            job.Error = ex.Message;
            _logger.LogWarning(ex, "Download preparation for {VideoId} failed", job.VideoId);
            CleanupFailedDownload(job);
        }
        finally
        {
            _prepareGate.Release();
        }
    }

    /// <summary>Removes partial cache files and the downloads-library entry for a failed download.</summary>
    private void CleanupFailedDownload(DownloadJob job)
    {
        TryDelete(job.TempPath);
        TryDelete(job.FinalPath);
        TryDelete(Path.Combine(_cacheDirectory, job.VideoId + ".title"));

        try
        {
            var config = Plugin.Instance?.Configuration;
            var directory = config is null ? string.Empty : GetDownloadsDirectory(config);
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            {
                return;
            }

            var removedAny = false;
            foreach (var strm in Directory.EnumerateFiles(directory, "*.strm")
                         .Where(f => Path.GetFileName(f).EndsWith($"[{job.VideoId}].strm", StringComparison.OrdinalIgnoreCase))
                         .ToList())
            {
                var baseName = Path.GetFileNameWithoutExtension(strm);
                TryDelete(strm);
                TryDelete(Path.Combine(directory, baseName + ".nfo"));
                foreach (var poster in Directory.EnumerateFiles(directory, baseName + "-poster.*").ToList())
                {
                    TryDelete(poster);
                }

                _libraryMonitor.ReportFileSystemChanged(strm);
                removedAny = true;
            }

            if (removedAny)
            {
                _logger.LogInformation("Removed failed download {VideoId} from the downloads library", job.VideoId);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private Process CreatePrepareProcess(ManagedPlaybackInput input, string outputPath)
    {
        var config = Plugin.Instance?.Configuration;
        var psi = new ProcessStartInfo
        {
            FileName = string.IsNullOrWhiteSpace(config?.FfmpegPath) ? "ffmpeg" : config.FfmpegPath,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var arg in new[] { "-y", "-nostdin", "-hide_banner", "-loglevel", "error", "-analyzeduration", "200M", "-probesize", "1G" })
        {
            psi.ArgumentList.Add(arg);
        }

        AddInputArguments(psi, input.VideoUrl, input.VideoHeaders);
        if (input.HasSeparateAudio)
        {
            AddInputArguments(psi, input.AudioUrl!, input.AudioHeaders);
            psi.ArgumentList.Add("-map");
            psi.ArgumentList.Add("0:v:0");
            psi.ArgumentList.Add("-map");
            psi.ArgumentList.Add("1:a:0");
        }
        else
        {
            psi.ArgumentList.Add("-map");
            psi.ArgumentList.Add("0:v:0");
            psi.ArgumentList.Add("-map");
            psi.ArgumentList.Add("0:a:0?");
        }

        foreach (var arg in new[]
        {
            "-sn", "-dn", "-c", "copy", "-max_muxing_queue_size", "4096",
            "-f", "mp4", outputPath
        })
        {
            psi.ArgumentList.Add(arg);
        }

        return new Process { StartInfo = psi, EnableRaisingEvents = true };
    }

    private static void AddInputArguments(ProcessStartInfo psi, string url, System.Collections.Generic.IReadOnlyDictionary<string, string>? headers)
    {
        if (headers is not null && headers.Count > 0)
        {
            if (headers.TryGetValue("User-Agent", out var userAgent))
            {
                psi.ArgumentList.Add("-user_agent");
                psi.ArgumentList.Add(userAgent);
            }

            var extra = string.Concat(headers
                .Where(static h => !h.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase))
                .Select(static h => $"{h.Key}: {h.Value}\r\n"));
            if (extra.Length > 0)
            {
                psi.ArgumentList.Add("-headers");
                psi.ArgumentList.Add(extra);
            }
        }

        if (url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            // A dead YouTube socket used to hang preparation forever; reconnect on network errors and
            // give up on a stalled read instead of waiting indefinitely.
            psi.ArgumentList.Add("-reconnect");
            psi.ArgumentList.Add("1");
            psi.ArgumentList.Add("-reconnect_streamed");
            psi.ArgumentList.Add("1");
            psi.ArgumentList.Add("-reconnect_delay_max");
            psi.ArgumentList.Add("5");
            psi.ArgumentList.Add("-rw_timeout");
            psi.ArgumentList.Add("30000000");
        }

        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(url);
    }

    private void CleanupOldFiles()
    {
        try
        {
            if (!Directory.Exists(_cacheDirectory))
            {
                return;
            }

            var cutoff = DateTime.UtcNow - CacheMaxAge;
            foreach (var file in Directory.EnumerateFiles(_cacheDirectory))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                    {
                        File.Delete(file);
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
        catch (IOException)
        {
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static async Task<bool> WriteTextIfChangedAsync(string filePath, string content, CancellationToken cancellationToken)
    {
        if (File.Exists(filePath))
        {
            var existing = await File.ReadAllTextAsync(filePath, cancellationToken).ConfigureAwait(false);
            if (string.Equals(existing, content, StringComparison.Ordinal))
            {
                return false;
            }
        }

        await File.WriteAllTextAsync(filePath, content, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _prepareGate.Dispose();
    }
}
