using System;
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
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTubeSync.Services;

/// <summary>
/// Handles the Download button: registers a video as a flat entry in the saved-downloads library
/// (.strm + .nfo + poster directly in the folder; the video file itself is fetched by the browser)
/// and builds the ffmpeg command that remuxes the video into a single downloadable MP4.
/// </summary>
public sealed class DownloadService
{
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<DownloadService> _logger;

    /// <summary>Initializes a new instance of the <see cref="DownloadService"/> class.</summary>
    public DownloadService(ILibraryManager libraryManager, ILogger<DownloadService> logger)
    {
        _libraryManager = libraryManager;
        _logger = logger;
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
    /// <c>-poster.jpg</c> in the downloads folder. The .strm points at the same resolve endpoint as the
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
            var resolverUrl = $"{config.JellyfinBaseUrl.TrimEnd('/')}/YouTubeSync/resolve/{metadata.VideoId}";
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
                _libraryManager.QueueLibraryScan();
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
    /// Creates the ffmpeg process that copies the resolved video and audio streams into one fragmented
    /// MP4 written to stdout (no re-encoding).
    /// </summary>
    public Process CreateDownloadProcess(ManagedPlaybackInput input)
    {
        var config = Plugin.Instance?.Configuration;
        var psi = new ProcessStartInfo
        {
            FileName = string.IsNullOrWhiteSpace(config?.FfmpegPath) ? "ffmpeg" : config.FfmpegPath,
            RedirectStandardOutput = true,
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
            "-movflags", "+frag_keyframe+empty_moov+default_base_moof",
            "-f", "mp4", "pipe:1"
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

        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(url);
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
}
