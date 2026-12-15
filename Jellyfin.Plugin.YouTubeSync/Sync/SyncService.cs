using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.YouTubeSync.Configuration;
using Jellyfin.Plugin.YouTubeSync.Metadata;
using Jellyfin.Plugin.YouTubeSync.Services;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTubeSync.Sync;

/// <summary>
/// Creates and maintains the .strm / .nfo file tree inside the configured Jellyfin library path.
/// One sub-folder is created per source; each folder gets a Kodi-compatible .nfo file
/// (tvshow.nfo for channels / series playlists, movie.nfo for movie-mode playlists).
/// </summary>
public class SyncService
{
    private const int MaxPerSourceConcurrency = 4;

    // Per-video yt-dlp lookups hit YouTube directly; keep them low so large syncs don't get the IP rate-limited.
    private const int MaxMetadataLookupConcurrency = 2;
    private const int MinimumRetentionEntryScanCount = 25;
    private const int EstimatedUploadsPerDayForRetentionScan = 5;

    private readonly YtDlpService _ytDlpService;
    private readonly SyncPlaylistFeedExpander _playlistFeedExpander;
    private readonly ILogger<SyncService> _logger;

    /// <summary>Initializes a new instance of the <see cref="SyncService"/> class.</summary>
    public SyncService(YtDlpService ytDlpService, SyncPlaylistFeedExpander playlistFeedExpander, ILogger<SyncService> logger)
    {
        _ytDlpService = ytDlpService;
        _playlistFeedExpander = playlistFeedExpander;
        _logger = logger;
    }

    /// <summary>Syncs all configured sources, reporting progress from 0–100.</summary>
    public async Task SyncAllAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration;
        if (config is null || config.Sources.Count == 0)
        {
            _logger.LogInformation("No sources configured – skipping sync.");
            progress.Report(100);
            return;
        }

        // New (not yet populated) sources go first: a fresh channel is all-or-nothing when YouTube's
        // rate limit kicks in, while established channels already have their cached metadata and only
        // need a cheap diff. OrderBy is stable, so the rest keeps the configured order.
        var sources = config.Sources.OrderBy(s => HasExistingVideos(config, s) ? 1 : 0).ToList();
        var emptySources = sources.Count(s => !HasExistingVideos(config, s));
        if (emptySources > 0 && emptySources < sources.Count)
        {
            _logger.LogInformation("Syncing {Empty} new source(s) first, then {Rest} existing.", emptySources, sources.Count - emptySources);
        }

        for (var i = 0; i < sources.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sourceProgressBase = (double)i / sources.Count * 100;
            var sourceProgressSpan = 100d / sources.Count;
            await SyncSourceAsync(sources[i], progress, sourceProgressBase, sourceProgressSpan, cancellationToken).ConfigureAwait(false);
            progress.Report(sourceProgressBase + sourceProgressSpan);
        }
    }

    private async Task SyncSourceAsync(
        SourceDefinition source,
        IProgress<double> progress,
        double sourceProgressBase,
        double sourceProgressSpan,
        CancellationToken cancellationToken)
    {
        var config = Plugin.Instance!.Configuration;
        var sourceInfo = await _ytDlpService.GetSourceInfoAsync(source.Url, cancellationToken).ConfigureAwait(false);
        var retentionCutoffUtc = config.VideoRetentionDays > 0
            ? DateTime.UtcNow.AddDays(-config.VideoRetentionDays)
            : (DateTime?)null;
        var isChannelPlaylistFeed = source.Type == SourceType.Channel && source.Feed == ChannelFeed.Playlists;
        if (isChannelPlaylistFeed)
        {
            retentionCutoffUtc = null;
        }

        var name = string.IsNullOrWhiteSpace(source.Name)
            ? sourceInfo?.Title ?? source.Id
            : source.Name;
        var description = string.IsNullOrWhiteSpace(source.Description)
            ? sourceInfo?.Description ?? string.Empty
            : source.Description;
        var thumbnailUrl = string.IsNullOrWhiteSpace(source.ThumbnailUrl)
            ? sourceInfo?.ThumbnailUrl ?? string.Empty
            : source.ThumbnailUrl;
        var posterUrl = sourceInfo?.PosterUrl ?? thumbnailUrl;
        var backdropUrl = sourceInfo?.BackdropUrl ?? string.Empty;

        var sourceDir = Path.Combine(config.LibraryBasePath, SyncSeasonLayout.SanitizeFileName(name));

        _logger.LogInformation("Starting sync for source '{Name}'", name);

        var maxEntryScanCount = GetMaxEntryScanCount(config.VideoRetentionDays, config.MaxVideosPerSource);
        var playlistDiscoveryLimit = GetPlaylistDiscoveryLimit(config.RecentPlaylistsToKeep);
    var playlistVideoLimit = GetPlaylistVideoLimit(config.MaxVideosPerSource);

        if (isChannelPlaylistFeed)
        {
            if (playlistDiscoveryLimit > 0)
            {
                _logger.LogInformation(
                    "Applying playlist discovery limit {PlaylistDiscoveryLimit} for source '{Name}'.",
                    playlistDiscoveryLimit,
                    name);
            }

            if (playlistVideoLimit > 0)
            {
                _logger.LogInformation(
                    "Applying per-playlist entry scan limit {PlaylistVideoLimit} for source '{Name}'.",
                    playlistVideoLimit,
                    name);
            }
        }
        else if (maxEntryScanCount > 0)
        {
            _logger.LogInformation(
                "Applying upfront entry scan limit {MaxEntryScanCount} for source '{Name}' with retention {RetentionDays} day(s).",
                maxEntryScanCount,
                name,
                config.VideoRetentionDays);
        }

        var entries = await _ytDlpService
            .GetPlaylistEntriesAsync(
                source.Url,
                isChannelPlaylistFeed ? 0 : config.VideoRetentionDays,
                isChannelPlaylistFeed ? playlistDiscoveryLimit : maxEntryScanCount,
                cancellationToken)
            .ConfigureAwait(false);

        // An empty listing almost always means yt-dlp failed (rate limit, network). Syncing it would make the
        // cleanup step delete every video in the source, so leave the existing files alone.
        if (entries.Count == 0)
        {
            _logger.LogWarning(
                "YouTube returned no entries for source '{Name}' (the listing may have failed); leaving its existing files untouched.",
                name);
            return;
        }

        IReadOnlyList<PlaylistSeasonDefinition> playlistSeasonDefinitions = Array.Empty<PlaylistSeasonDefinition>();
        var expansionComplete = true;

        if (isChannelPlaylistFeed)
        {
            playlistSeasonDefinitions = _playlistFeedExpander.BuildSeasonDefinitions(entries);
            (entries, expansionComplete) = await _playlistFeedExpander.ExpandAsync(entries, playlistSeasonDefinitions, playlistVideoLimit, cancellationToken)
                .ConfigureAwait(false);
        }

        Directory.CreateDirectory(sourceDir);
        await WriteSourceMetadataAsync(
                source,
                sourceDir,
                name,
                description,
                thumbnailUrl,
                posterUrl,
                backdropUrl,
                playlistSeasonDefinitions,
                cancellationToken)
            .ConfigureAwait(false);

        _logger.LogInformation(
            "Fetched {Count} playlist entr{Suffix} for source '{Name}'",
            entries.Count,
            entries.Count == 1 ? "y" : "ies",
            name);

        var videos = new ConcurrentBag<VideoMetadata>();
        var desiredVideoDirectories = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        var desiredSeasonDirectories = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        var metadataProcessed = 0;
        var cacheHits = 0;
        var keptWithoutDetails = 0;
        var beforeRange = 0;
        var afterRange = 0;
        var publishedFromUtc = source.GetPublishedFromUtc();
        var publishedUntilUtc = source.GetPublishedUntilExclusiveUtc();
        var metadataCache = await VideoMetadataCache.LoadAsync(sourceDir, _logger, cancellationToken).ConfigureAwait(false);
        var existingVideoDirectories = IndexExistingVideoDirectories(sourceDir);
        var requestDelay = TimeSpan.FromSeconds(Math.Clamp(config.SyncRequestDelaySeconds, 0, 60));
        var subtitleLanguages = SyncSubtitleHelper.ParseLanguages(config.SubtitleLanguages);

        // A video that is still listed but whose details couldn't be fetched keeps its existing folder,
        // so a failed or rate-limited lookup never deletes it in the cleanup step.
        void KeepExistingFolders(string videoId, bool countAsMissingDetails = true)
        {
            if (!existingVideoDirectories.TryGetValue(videoId, out var dirs))
            {
                return;
            }

            if (countAsMissingDetails)
            {
                Interlocked.Increment(ref keptWithoutDetails);
            }
            foreach (var (videoDir, seasonDir) in dirs)
            {
                desiredVideoDirectories.TryAdd(videoDir, 0);
                if (seasonDir is not null)
                {
                    desiredSeasonDirectories.TryAdd(seasonDir, 0);
                }
            }
        }

        await Parallel.ForEachAsync(
                entries,
                new ParallelOptions
                {
                    CancellationToken = cancellationToken,
                    MaxDegreeOfParallelism = MaxMetadataLookupConcurrency
                },
                async (entry, innerCancellationToken) =>
                {
                    try
                    {
                        var videoId = GetString(entry, "id");
                        if (string.IsNullOrWhiteSpace(videoId))
                        {
                            return;
                        }

                        var utcNow = DateTime.UtcNow;
                        var rateLimited = _ytDlpService.IsRateLimited;

                        // While rate-limited, make no new requests: reuse any cached details, however old.
                        var metadata = rateLimited
                            ? metadataCache.TryGetAny(videoId)
                            : metadataCache.TryGetFresh(videoId, utcNow, requireSubtitleCheck: config.DownloadSubtitles);

                        // With subtitles on, an entry only counts as fresh once its captions were checked. If the
                        // cached publish date already puts the video outside the retention or date window, the
                        // filters below would drop it anyway: skip the yt-dlp lookup, and record the check so the
                        // next sync takes the cached path straight away.
                        if (metadata is null && !rateLimited)
                        {
                            var cached = metadataCache.TryGetAny(videoId);
                            if (cached?.PublishedUtc is DateTime cachedPublishedUtc
                                && IsOutsideFilters(cachedPublishedUtc, retentionCutoffUtc, publishedFromUtc, publishedUntilUtc))
                            {
                                metadataCache.MarkSubtitlesChecked(videoId, utcNow);
                                if (publishedFromUtc is DateTime cachedFromUtc && cachedPublishedUtc < cachedFromUtc)
                                {
                                    Interlocked.Increment(ref beforeRange);
                                }
                                else if (publishedUntilUtc is DateTime cachedUntilUtc && cachedPublishedUtc >= cachedUntilUtc)
                                {
                                    Interlocked.Increment(ref afterRange);
                                    KeepExistingFolders(videoId, countAsMissingDetails: false);
                                }

                                return;
                            }
                        }

                        if (metadata is not null)
                        {
                            Interlocked.Increment(ref cacheHits);
                            NormalizeVideoMetadata(metadata, entry, videoId, name);
                        }
                        else if (rateLimited)
                        {
                            KeepExistingFolders(videoId);
                            return;
                        }
                        else
                        {
                            var fetched = await _ytDlpService.GetVideoMetadataAsync(videoId, innerCancellationToken).ConfigureAwait(false);
                            metadata = fetched ?? BuildFallbackVideoMetadata(entry, videoId, name);

                            NormalizeVideoMetadata(metadata, entry, videoId, name);

                            if (metadata.PublishedUtc is null && !_ytDlpService.IsRateLimited)
                            {
                                metadata.PublishedUtc = await _ytDlpService.GetVideoPublishedDateAsync(videoId, innerCancellationToken)
                                    .ConfigureAwait(false);
                            }

                            // Only cache real yt-dlp results, never the flat-listing fallback.
                            if (fetched is not null)
                            {
                                await metadataCache.StoreAsync(metadata, utcNow, innerCancellationToken).ConfigureAwait(false);
                            }

                            if (requestDelay > TimeSpan.Zero)
                            {
                                await Task.Delay(requestDelay, innerCancellationToken).ConfigureAwait(false);
                            }
                        }

                        if (metadata.PublishedUtc is null)
                        {
                            _logger.LogDebug(
                                "No published date for video {VideoId} in source {SourceName}; keeping any existing files for it.",
                                videoId,
                                name);
                            KeepExistingFolders(videoId);
                            return;
                        }

                        if (retentionCutoffUtc is DateTime cutoffUtc
                            && metadata.PublishedUtc is DateTime publishedUtc
                            && publishedUtc < cutoffUtc)
                        {
                            // Out of retention: dropped from the library, and its captions are irrelevant —
                            // mark it checked so later syncs reuse the cached details instead of refetching.
                            metadataCache.MarkSubtitlesChecked(videoId, utcNow);
                            return;
                        }

                        // Per-source date range. Before "from": skipped, so a synced copy is cleaned up like an
                        // out-of-retention video. After "until": not added, but an existing copy is kept, which lets
                        // a source be frozen without losing what it already has.
                        if (publishedFromUtc is DateTime fromUtc && metadata.PublishedUtc < fromUtc)
                        {
                            Interlocked.Increment(ref beforeRange);
                            metadataCache.MarkSubtitlesChecked(videoId, utcNow);
                            return;
                        }

                        if (publishedUntilUtc is DateTime untilUtc && metadata.PublishedUtc >= untilUtc)
                        {
                            Interlocked.Increment(ref afterRange);
                            KeepExistingFolders(videoId, countAsMissingDetails: false);
                            metadataCache.MarkSubtitlesChecked(videoId, utcNow);
                            return;
                        }

                        videos.Add(metadata);

                        var seasonFolder = SyncSeasonLayout.GetSeasonFolderName(metadata, source);
                        var parentDir = string.IsNullOrEmpty(seasonFolder)
                            ? sourceDir
                            : Path.Combine(sourceDir, seasonFolder);
                        var videoDir = Path.Combine(parentDir, SyncSeasonLayout.BuildVideoFolderName(metadata.Title, metadata.VideoId));

                        desiredVideoDirectories.TryAdd(videoDir, 0);
                        if (!string.IsNullOrEmpty(seasonFolder))
                        {
                            desiredSeasonDirectories.TryAdd(parentDir, 0);
                        }

                        await WriteVideoShellAsync(metadata, videoDir, config.JellyfinBaseUrl, innerCancellationToken)
                            .ConfigureAwait(false);

                        // Save subtitles right away: caption URLs only arrive with a fresh yt-dlp fetch and expire after
                        // a few hours, which a large channel's lookup phase can outlast. Cached videos were checked
                        // earlier. An empty selection still counts as checked: "nothing to download" must not make
                        // the next sync refetch this video's details just to look again.
                        if (config.DownloadSubtitles && !_ytDlpService.IsRateLimited)
                        {
                            var tracks = metadata.SubtitleTracks ?? Array.Empty<SubtitleTrack>();
                            var selected = SyncSubtitleHelper.SelectTracks(tracks, subtitleLanguages, config.IncludeAutoGeneratedSubtitles);
                            var baseName = SyncSeasonLayout.SanitizeFileName(string.IsNullOrEmpty(metadata.Title) ? metadata.VideoId : metadata.Title);
                            if (selected.Count == 0
                                || await SyncSubtitleHelper.SaveAsync(_logger, videoDir, baseName, selected, innerCancellationToken).ConfigureAwait(false))
                            {
                                metadataCache.MarkSubtitlesChecked(metadata.VideoId, DateTime.UtcNow);
                            }
                        }
                    }
                    finally
                    {
                        ReportPhaseProgress(
                            progress,
                            sourceProgressBase,
                            sourceProgressSpan,
                            Interlocked.Increment(ref metadataProcessed),
                            entries.Count,
                            0.0,
                            0.5,
                            "metadata",
                            name);
                    }
                })
            .ConfigureAwait(false);

        // Keep every video still listed (including ones outside the retention window, so their dates
        // aren't refetched either) and drop videos that have left the source.
        var listedVideoIds = entries
            .Select(entry => GetString(entry, "id"))
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.Ordinal);
        await metadataCache.SaveAsync(listedVideoIds, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "Source '{Name}': reused cached details for {CacheHits} of {Total} video(s); fetched the rest from YouTube.",
            name,
            cacheHits,
            entries.Count);

        if (beforeRange > 0 || afterRange > 0)
        {
            _logger.LogInformation(
                "Source '{Name}': skipped {Before} video(s) published before {From} and {After} published after {Until} (existing ones after that date were kept).",
                name,
                beforeRange,
                string.IsNullOrWhiteSpace(source.PublishedFrom) ? "(no start date)" : source.PublishedFrom,
                afterRange,
                string.IsNullOrWhiteSpace(source.PublishedUntil) ? "(no end date)" : source.PublishedUntil);
        }

        if (keptWithoutDetails > 0)
        {
            _logger.LogWarning(
                "Source '{Name}': couldn't get details for {Kept} listed video(s){Reason}; their existing files were kept and will be updated on a later sync.",
                name,
                keptWithoutDetails,
                _ytDlpService.IsRateLimited ? " because YouTube is rate-limiting this server" : string.Empty);
        }

        var retainedVideos = videos
            .OrderByDescending(v => v.PublishedUtc ?? DateTime.MinValue)
            .ThenBy(v => v.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();

        _logger.LogInformation(
            "Syncing {Count} video(s) for source '{Name}'",
            retainedVideos.Count,
            name);

        await WriteSeasonMetadataAsync(source, sourceDir, name, retainedVideos, cancellationToken).ConfigureAwait(false);

        var seasonEpisodeCounters = SyncSeasonLayout.BuildSeasonEpisodeCounters(retainedVideos, source);
        var filesWritten = 0;

        await Parallel.ForEachAsync(
                retainedVideos,
                new ParallelOptions
                {
                    CancellationToken = cancellationToken,
                    MaxDegreeOfParallelism = MaxPerSourceConcurrency
                },
                async (video, innerCancellationToken) =>
                {
                    try
                    {
                        var seasonFolder = SyncSeasonLayout.GetSeasonFolderName(video, source);
                        var parentDir = string.IsNullOrEmpty(seasonFolder)
                            ? sourceDir
                            : Path.Combine(sourceDir, seasonFolder);
                        var videoDir = Path.Combine(parentDir, SyncSeasonLayout.BuildVideoFolderName(video.Title, video.VideoId));
                        var seasonNumber = SyncSeasonLayout.GetSeasonNumber(video, source);
                        var episodeNumber = SyncSeasonLayout.GetEpisodeNumber(video, seasonEpisodeCounters, source);

                        // A video that moved to another folder (new title or season layout) brings its subtitles
                        // and artwork along; cached videos wouldn't otherwise get their subtitles again.
                        CarryOverFilesFromOldFolders(video, videoDir, existingVideoDirectories);

                        // A cached video with no folder yet (new to this source, or back after a date filter removed it)
                        // has no subtitle files and no caption links this run, so have the next sync fetch them.
                        if (config.DownloadSubtitles && video.SubtitleTracks is null && !existingVideoDirectories.ContainsKey(video.VideoId))
                        {
                            metadataCache.ClearSubtitlesChecked(video.VideoId);
                        }

                        await WriteVideoFilesAsync(
                                video,
                                source.Mode,
                                seasonNumber,
                                episodeNumber,
                                videoDir,
                                config.JellyfinBaseUrl,
                                name,
                                innerCancellationToken)
                            .ConfigureAwait(false);
                    }
                    finally
                    {
                        ReportPhaseProgress(
                            progress,
                            sourceProgressBase,
                            sourceProgressSpan,
                            Interlocked.Increment(ref filesWritten),
                            retainedVideos.Count,
                            0.5,
                            1.0,
                            "files",
                            name);
                    }
                })
            .ConfigureAwait(false);

        // Persist the subtitle-checked marks recorded while writing files.
        await metadataCache.SaveAsync(null, cancellationToken).ConfigureAwait(false);

        if (!expansionComplete)
        {
            // Some playlists weren't listed, so their videos look "removed"; deleting now would lose them.
            _logger.LogWarning("Source '{Name}': skipped removing old videos because some playlists couldn't be listed.", name);
            _logger.LogInformation("Completed sync for source '{Name}'", name);
            return;
        }

        CleanupObsoleteContent(
            sourceDir,
            source.Mode,
            new HashSet<string>(desiredSeasonDirectories.Keys, StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(desiredVideoDirectories.Keys, StringComparer.OrdinalIgnoreCase));

        _logger.LogInformation("Completed sync for source '{Name}'", name);
    }

    private async Task<bool> WriteVideoShellAsync(
        VideoMetadata video,
        string videoDir,
        string jellyfinBaseUrl,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(video.VideoId))
        {
            return false;
        }

        var title = string.IsNullOrWhiteSpace(video.Title) ? video.VideoId : video.Title;
        var safeName = SyncSeasonLayout.SanitizeFileName(title);
        Directory.CreateDirectory(videoDir);

        var strmPath = Path.Combine(videoDir, $"{safeName}.strm");
        var resolverUrl = $"{jellyfinBaseUrl.TrimEnd('/')}/YouTubeSync/resolve/{video.VideoId}";
        return await WriteTextFileIfChangedAsync(strmPath, resolverUrl, cancellationToken).ConfigureAwait(false);
    }

    private async Task WriteVideoFilesAsync(
        VideoMetadata video,
        SourceMode sourceMode,
        int? seasonNumber,
        int? episodeNumber,
        string videoDir,
        string jellyfinBaseUrl,
        string sourceName,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(video.VideoId))
        {
            return;
        }

        var title = video.Title;
        if (string.IsNullOrEmpty(title))
        {
            title = video.VideoId;
        }

        var safeName = SyncSeasonLayout.SanitizeFileName(title);
        Directory.CreateDirectory(videoDir);

        var strmPath = Path.Combine(videoDir, $"{safeName}.strm");
        var nfoPath = Path.Combine(videoDir, $"{safeName}.nfo");
        var thumbFileName = string.IsNullOrWhiteSpace(video.ThumbnailUrl)
            ? string.Empty
            : SyncArtworkHelper.GetArtworkFileName(video.ThumbnailUrl, "poster");

        var strmWritten = await WriteVideoShellAsync(video, videoDir, jellyfinBaseUrl, cancellationToken).ConfigureAwait(false);
        _logger.LogDebug(strmWritten ? "Updated {StrmPath}" : "Kept existing {StrmPath}", strmPath);

        // Jellyfin only picks up an episode's image when it is named after the video file ("<name>-thumb");
        // folder/poster images in the episode's folder are ignored for episodes.
        var thumbBaseName = sourceMode == SourceMode.Movies ? "poster" : $"{safeName}-thumb";
        var artworkNames = sourceMode == SourceMode.Movies
            ? new[] { "folder", "poster" }
            : new[] { "folder", "poster", thumbBaseName };
        await SyncArtworkHelper.DownloadArtworkAsync(_logger, video.ThumbnailUrl, videoDir, artworkNames, cancellationToken)
            .ConfigureAwait(false);

        // The video's own thumbnail doubles as its backdrop (see SyncNfoBuilder.BuildFanartTag).
        var fanartPath = SyncArtworkHelper.FindArtworkVariant(videoDir, thumbBaseName) ?? string.Empty;
        var nfo = sourceMode == SourceMode.Movies
            ? SyncNfoBuilder.BuildMovieVideoNfo(video, sourceName, thumbFileName, fanartPath)
            : SyncNfoBuilder.BuildEpisodeNfo(video, sourceName, seasonNumber, episodeNumber, string.Empty, fanartPath);
        await WriteTextFileIfChangedAsync(nfoPath, nfo, cancellationToken).ConfigureAwait(false);
    }

    private async Task WriteSourceMetadataAsync(
        SourceDefinition source,
        string dir,
        string name,
        string description,
        string thumbnailUrl,
        string posterUrl,
        string backdropUrl,
        IReadOnlyList<PlaylistSeasonDefinition> playlistSeasonDefinitions,
        CancellationToken cancellationToken)
    {
        bool isSeries = source.Type == SourceType.Channel || source.Mode == SourceMode.Series;
        var nfoFileName = isSeries ? "tvshow.nfo" : "movie.nfo";
        var nfoPath = Path.Combine(dir, nfoFileName);
        var folderFileName = string.IsNullOrWhiteSpace(thumbnailUrl)
            ? string.Empty
            : SyncArtworkHelper.GetArtworkFileName(thumbnailUrl, "folder");
        var posterOrThumbnailUrl = string.IsNullOrWhiteSpace(posterUrl) ? thumbnailUrl : posterUrl;
        var posterFileName = string.IsNullOrWhiteSpace(posterOrThumbnailUrl)
            ? string.Empty
            : SyncArtworkHelper.GetArtworkFileName(posterOrThumbnailUrl, "poster");
        var bannerFileName = string.IsNullOrWhiteSpace(posterOrThumbnailUrl)
            ? string.Empty
            : SyncArtworkHelper.GetArtworkFileName(posterOrThumbnailUrl, "banner");

        var content = isSeries
            ? SyncNfoBuilder.BuildTvShowNfo(source, name, description, folderFileName, posterFileName, bannerFileName, playlistSeasonDefinitions)
            : SyncNfoBuilder.BuildCollectionNfo(source, name, description, folderFileName, posterFileName);

        await WriteTextFileIfChangedAsync(nfoPath, content, cancellationToken).ConfigureAwait(false);

        var artworkDownloads = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        SyncArtworkHelper.AddArtworkTarget(artworkDownloads, thumbnailUrl, "folder");

        SyncArtworkHelper.AddArtworkTarget(artworkDownloads, posterOrThumbnailUrl, "poster");
        SyncArtworkHelper.AddArtworkTarget(artworkDownloads, posterOrThumbnailUrl, "banner");

        // "backdrop" next to tvshow.nfo is the show's background in Jellyfin (and the fallback for its episodes).
        SyncArtworkHelper.AddArtworkTarget(artworkDownloads, backdropUrl, "backdrop");

        foreach (var artworkDownload in artworkDownloads)
        {
            await SyncArtworkHelper.DownloadArtworkAsync(_logger, artworkDownload.Key, dir, artworkDownload.Value, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task WriteSeasonMetadataAsync(
        SourceDefinition source,
        string sourceDir,
        string sourceName,
        IReadOnlyList<VideoMetadata> retainedVideos,
        CancellationToken cancellationToken)
    {
        if (source.Mode == SourceMode.Movies || retainedVideos.Count == 0)
        {
            return;
        }

        var seasonGroups = retainedVideos
            .GroupBy(video => SyncSeasonLayout.GetSeasonFolderName(video, source), StringComparer.OrdinalIgnoreCase)
            .Where(group => !string.IsNullOrWhiteSpace(group.Key));

        foreach (var seasonGroup in seasonGroups)
        {
            var seasonVideos = seasonGroup.ToList();
            var seasonDir = Path.Combine(sourceDir, seasonGroup.Key);
            var seasonNumber = SyncSeasonLayout.GetSeasonNumber(seasonVideos[0], source);
            var seasonTitle = SelectSeasonTitle(source, seasonVideos, seasonGroup.Key);
            var (folderUrl, posterUrl) = SelectSeasonArtwork(source, seasonVideos);

            Directory.CreateDirectory(seasonDir);

            var seasonArtworkDownloads = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            SyncArtworkHelper.AddArtworkTarget(seasonArtworkDownloads, folderUrl, "folder");
            SyncArtworkHelper.AddArtworkTarget(seasonArtworkDownloads, posterUrl, "poster");

            foreach (var artworkDownload in seasonArtworkDownloads)
            {
                await SyncArtworkHelper.DownloadArtworkAsync(_logger, artworkDownload.Key, seasonDir, artworkDownload.Value, cancellationToken)
                    .ConfigureAwait(false);
            }

            var seasonNfoPath = Path.Combine(seasonDir, "season.nfo");
            var posterFileName = string.IsNullOrWhiteSpace(posterUrl)
                ? string.Empty
                : SyncArtworkHelper.GetArtworkFileName(posterUrl, "poster");
            var folderFileName = string.IsNullOrWhiteSpace(folderUrl)
                ? string.Empty
                : SyncArtworkHelper.GetArtworkFileName(folderUrl, "folder");
            var seasonNfo = SyncNfoBuilder.BuildSeasonNfo(sourceName, seasonTitle, seasonNumber, posterFileName, folderFileName);
            await WriteTextFileIfChangedAsync(seasonNfoPath, seasonNfo, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<bool> WriteTextFileIfChangedAsync(string filePath, string content, CancellationToken cancellationToken)
    {
        if (File.Exists(filePath))
        {
            var existingContent = await File.ReadAllTextAsync(filePath, cancellationToken).ConfigureAwait(false);
            if (string.Equals(existingContent, content, StringComparison.Ordinal))
            {
                return false;
            }
        }

        await File.WriteAllTextAsync(filePath, content, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static string GetString(JsonNode? node, string key)
    {
        try { return node?[key]?.GetValue<string>() ?? string.Empty; }
        catch { return string.Empty; }
    }

    private static int? GetNullableInt(JsonNode? node, string key)
    {
        try { return node?[key]?.GetValue<int>(); }
        catch { return null; }
    }

    private static VideoMetadata BuildFallbackVideoMetadata(JsonNode entry, string videoId, string sourceName)
    {
        return new VideoMetadata
        {
            VideoId = videoId,
            SyncId = GetString(entry, "__sync_id"),
            Title = GetString(entry, "title"),
            Description = GetString(entry, "description"),
            ThumbnailUrl = GetFallbackVideoThumbnailUrl(entry),
            ChannelName = sourceName,
            PlaylistId = GetString(entry, "__playlist_id"),
            PlaylistTitle = GetString(entry, "__playlist_title"),
            PlaylistThumbnailUrl = GetString(entry, "__playlist_thumbnail_url"),
            PlaylistPosterUrl = GetString(entry, "__playlist_poster_url"),
            PlaylistSeasonNumber = GetNullableInt(entry, "__playlist_season_number"),
            PlaylistEpisodeNumber = GetNullableInt(entry, "__playlist_episode_number"),
            PublishedUtc = YtDlpService.ParsePublishedDate(entry)
        };
    }

    private static string GetFallbackVideoThumbnailUrl(JsonNode? entry)
    {
        var bestUrl = YtDlpService.GetBestVideoThumbnailUrl(entry);
        if (!string.IsNullOrWhiteSpace(bestUrl))
        {
            return bestUrl;
        }

        return GetString(entry, "thumbnail");
    }

    private static void NormalizeVideoMetadata(VideoMetadata metadata, JsonNode entry, string videoId, string sourceName)
    {
        if (string.IsNullOrWhiteSpace(metadata.SyncId))
        {
            metadata.SyncId = GetString(entry, "__sync_id");
        }

        if (string.IsNullOrWhiteSpace(metadata.SyncId))
        {
            metadata.SyncId = videoId;
        }

        if (string.IsNullOrWhiteSpace(metadata.VideoId))
        {
            metadata.VideoId = videoId;
        }

        if (string.IsNullOrWhiteSpace(metadata.Title))
        {
            metadata.Title = GetString(entry, "title");
        }

        if (string.IsNullOrWhiteSpace(metadata.Description))
        {
            metadata.Description = GetString(entry, "description");
        }

        if (string.IsNullOrWhiteSpace(metadata.ChannelName))
        {
            metadata.ChannelName = sourceName;
        }

        if (string.IsNullOrWhiteSpace(metadata.PlaylistId))
        {
            metadata.PlaylistId = GetString(entry, "__playlist_id");
        }

        if (string.IsNullOrWhiteSpace(metadata.PlaylistTitle))
        {
            metadata.PlaylistTitle = GetString(entry, "__playlist_title");
        }

        if (string.IsNullOrWhiteSpace(metadata.PlaylistThumbnailUrl))
        {
            metadata.PlaylistThumbnailUrl = GetString(entry, "__playlist_thumbnail_url");
        }

        if (string.IsNullOrWhiteSpace(metadata.PlaylistPosterUrl))
        {
            metadata.PlaylistPosterUrl = GetString(entry, "__playlist_poster_url");
        }

        if (metadata.PlaylistSeasonNumber is null)
        {
            metadata.PlaylistSeasonNumber = GetNullableInt(entry, "__playlist_season_number");
        }

        if (metadata.PlaylistEpisodeNumber is null)
        {
            metadata.PlaylistEpisodeNumber = GetNullableInt(entry, "__playlist_episode_number");
        }

        if (metadata.PublishedUtc is null)
        {
            metadata.PublishedUtc = YtDlpService.ParsePublishedDate(entry);
        }
    }

    private static (string FolderUrl, string PosterUrl) SelectSeasonArtwork(
        SourceDefinition source,
        IReadOnlyList<VideoMetadata> seasonVideos)
    {
        var fallbackThumbnailUrl = SelectSeasonFallbackThumbnailUrl(source, seasonVideos);

        if (source.Type == SourceType.Channel && source.Feed == ChannelFeed.Playlists)
        {
            var playlistThumbnailUrl = seasonVideos
                .Select(video => video.PlaylistThumbnailUrl)
                .FirstOrDefault(url => !string.IsNullOrWhiteSpace(url)) ?? string.Empty;
            var playlistPosterUrl = seasonVideos
                .Select(video => video.PlaylistPosterUrl)
                .FirstOrDefault(url => !string.IsNullOrWhiteSpace(url)) ?? string.Empty;

            var folderUrl = !string.IsNullOrWhiteSpace(playlistThumbnailUrl)
                ? playlistThumbnailUrl
                : !string.IsNullOrWhiteSpace(playlistPosterUrl)
                    ? playlistPosterUrl
                    : fallbackThumbnailUrl;
            var posterUrl = !string.IsNullOrWhiteSpace(playlistPosterUrl)
                ? playlistPosterUrl
                : !string.IsNullOrWhiteSpace(playlistThumbnailUrl)
                    ? playlistThumbnailUrl
                    : fallbackThumbnailUrl;

            return (folderUrl, posterUrl);
        }

        return (fallbackThumbnailUrl, fallbackThumbnailUrl);
    }

    private static string SelectSeasonFallbackThumbnailUrl(
        SourceDefinition source,
        IReadOnlyList<VideoMetadata> seasonVideos)
    {
        IEnumerable<VideoMetadata> candidates = seasonVideos
            .Where(video => !string.IsNullOrWhiteSpace(video.ThumbnailUrl));

        VideoMetadata? selectedVideo;
        if (source.Type == SourceType.Channel && source.Feed == ChannelFeed.Playlists)
        {
            selectedVideo = candidates
                .OrderByDescending(video => video.PlaylistEpisodeNumber ?? int.MinValue)
                .ThenByDescending(video => video.PublishedUtc ?? DateTime.MinValue)
                .ThenBy(video => video.Title, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
        }
        else
        {
            selectedVideo = candidates
                .OrderByDescending(video => video.PublishedUtc ?? DateTime.MinValue)
                .ThenBy(video => video.Title, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
        }

        return selectedVideo?.ThumbnailUrl ?? string.Empty;
    }

    private static string SelectSeasonTitle(
        SourceDefinition source,
        IReadOnlyList<VideoMetadata> seasonVideos,
        string seasonFolderName)
    {
        if (source.Type == SourceType.Channel && source.Feed == ChannelFeed.Playlists)
        {
            return seasonVideos
                .Select(video => video.PlaylistTitle)
                .FirstOrDefault(title => !string.IsNullOrWhiteSpace(title))
                ?? seasonFolderName;
        }

        return seasonVideos[0].PublishedUtc is DateTime publishedUtc
            ? publishedUtc.Year.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : seasonFolderName;
    }

    /// <summary>
    /// Copies subtitles and artwork into a video's folder from its previous folders when the folder is new or
    /// missing them. Only files that don't exist yet are copied; <c>.strm</c>/<c>.nfo</c> are always rewritten.
    /// </summary>
    private void CarryOverFilesFromOldFolders(
        VideoMetadata video,
        string videoDir,
        Dictionary<string, List<(string VideoDir, string? SeasonDir)>> existingVideoDirectories)
    {
        var videoId = video.VideoId;
        if (!existingVideoDirectories.TryGetValue(videoId, out var previous))
        {
            return;
        }

        // Subtitles are named after the video file, so rename them if the title (and file name) changed.
        var newBase = SyncSeasonLayout.SanitizeFileName(string.IsNullOrEmpty(video.Title) ? videoId : video.Title);

        foreach (var (oldDir, _) in previous)
        {
            if (string.Equals(Path.GetFullPath(oldDir), Path.GetFullPath(videoDir), StringComparison.OrdinalIgnoreCase)
                || !Directory.Exists(oldDir))
            {
                continue;
            }

            try
            {
                Directory.CreateDirectory(videoDir);
                var oldStrm = Directory.EnumerateFiles(oldDir, "*.strm").FirstOrDefault();
                var oldBase = oldStrm is null ? newBase : Path.GetFileNameWithoutExtension(oldStrm);
                foreach (var file in Directory.EnumerateFiles(oldDir))
                {
                    var fileName = Path.GetFileName(file);
                    var isSubtitle = fileName.EndsWith(".srt", StringComparison.OrdinalIgnoreCase)
                        || fileName.EndsWith(".vtt", StringComparison.OrdinalIgnoreCase);
                    var isArtwork = fileName.StartsWith("poster.", StringComparison.OrdinalIgnoreCase)
                        || fileName.StartsWith("folder.", StringComparison.OrdinalIgnoreCase);
                    var targetName = isSubtitle && fileName.StartsWith(oldBase + ".", StringComparison.Ordinal)
                        ? newBase + fileName[oldBase.Length..]
                        : fileName;
                    var target = Path.Combine(videoDir, targetName);
                    if ((isSubtitle || isArtwork) && !File.Exists(target))
                    {
                        File.Copy(file, target);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Couldn't copy files for video {VideoId} from {OldDir}", videoId, oldDir);
            }
        }
    }

    /// <summary>
    /// Maps YouTube video IDs to their existing folders (named <c>Title [videoId]</c>) in a source, at the top
    /// level (movies) or inside a season folder. Paths are kept exactly as enumerated so they compare equal
    /// to the ones <see cref="CleanupObsoleteContent"/> enumerates.
    /// </summary>
    private static Dictionary<string, List<(string VideoDir, string? SeasonDir)>> IndexExistingVideoDirectories(string sourceDir)
    {
        var index = new Dictionary<string, List<(string, string?)>>(StringComparer.Ordinal);
        if (!Directory.Exists(sourceDir))
        {
            return index;
        }

        void Add(string dir, string? seasonDir)
        {
            var name = Path.GetFileName(dir);
            var open = name.LastIndexOf('[');
            if (open < 0 || !name.EndsWith(']'))
            {
                return;
            }

            var id = name[(open + 1)..^1];
            if (id.Length == 0)
            {
                return;
            }

            if (!index.TryGetValue(id, out var list))
            {
                index[id] = list = new List<(string, string?)>();
            }

            list.Add((dir, seasonDir));
        }

        foreach (var dir in Directory.EnumerateDirectories(sourceDir))
        {
            if (Path.GetFileName(dir).StartsWith("Season ", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var child in Directory.EnumerateDirectories(dir))
                {
                    Add(child, dir);
                }
            }
            else
            {
                Add(dir, null);
            }
        }

        return index;
    }

    private void CleanupObsoleteContent(
        string sourceDir,
        SourceMode sourceMode,
        HashSet<string> desiredSeasonDirectories,
        HashSet<string> desiredVideoDirectories)
    {
        DeleteLegacyRootVideoFiles(sourceDir);

        if (sourceMode == SourceMode.Movies)
        {
            foreach (var directory in Directory.EnumerateDirectories(sourceDir))
            {
                if (!desiredVideoDirectories.Contains(directory))
                {
                    TryDeleteDirectory(directory);
                }
            }

            return;
        }

        foreach (var seasonDirectory in Directory.EnumerateDirectories(sourceDir))
        {
            if (!Path.GetFileName(seasonDirectory).StartsWith("Season ", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!desiredSeasonDirectories.Contains(seasonDirectory))
            {
                TryDeleteDirectory(seasonDirectory);
                continue;
            }

            foreach (var videoDirectory in Directory.EnumerateDirectories(seasonDirectory))
            {
                if (!desiredVideoDirectories.Contains(videoDirectory))
                {
                    TryDeleteDirectory(videoDirectory);
                }
            }
        }

        DeleteLegacySeasonPosterAliases(sourceDir);
    }

    private static void DeleteLegacySeasonPosterAliases(string sourceDir)
    {
        foreach (var filePath in Directory.EnumerateFiles(sourceDir, "season*-poster.*"))
        {
            File.Delete(filePath);
        }
    }

    private static void DeleteLegacyRootVideoFiles(string sourceDir)
    {
        foreach (var filePath in Directory.EnumerateFiles(sourceDir))
        {
            var fileName = Path.GetFileName(filePath);
            if (fileName.Equals("tvshow.nfo", StringComparison.OrdinalIgnoreCase)
                || fileName.Equals("movie.nfo", StringComparison.OrdinalIgnoreCase)
                || fileName.StartsWith("folder.", StringComparison.OrdinalIgnoreCase)
                || fileName.StartsWith("poster.", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (fileName.EndsWith(".strm", StringComparison.OrdinalIgnoreCase)
                || fileName.EndsWith(".nfo", StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(filePath);
            }
        }
    }

    private void TryDeleteDirectory(string directoryPath)
    {
        try
        {
            if (Directory.Exists(directoryPath))
            {
                Directory.Delete(directoryPath, recursive: true);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to delete obsolete synced directory {DirectoryPath}", directoryPath);
        }
    }

    private void ReportPhaseProgress(
        IProgress<double> progress,
        double sourceProgressBase,
        double sourceProgressSpan,
        int completed,
        int total,
        double phaseStartFraction,
        double phaseEndFraction,
        string phaseName,
        string sourceName)
    {
        if (total <= 0)
        {
            progress.Report(sourceProgressBase + sourceProgressSpan * phaseEndFraction);
            return;
        }

        var phaseFraction = phaseStartFraction + ((phaseEndFraction - phaseStartFraction) * completed / total);
        var progressValue = sourceProgressBase + sourceProgressSpan * phaseFraction;
        progress.Report(progressValue);

        if (completed == 1 || completed == total || completed % 25 == 0)
        {
            _logger.LogInformation(
                "Source '{Name}' {Phase} progress: {Completed}/{Total}",
                sourceName,
                phaseName,
                completed,
                total);
        }
    }

    /// <summary>
    /// True when a video's publish date puts it outside the retention cutoff or the source's
    /// published-from / published-until window — i.e. the sync filters would drop it.
    /// </summary>
    private static bool IsOutsideFilters(
        DateTime publishedUtc,
        DateTime? retentionCutoffUtc,
        DateTime? publishedFromUtc,
        DateTime? publishedUntilUtc)
    {
        return (retentionCutoffUtc is DateTime cutoff && publishedUtc < cutoff)
            || (publishedFromUtc is DateTime from && publishedUtc < from)
            || (publishedUntilUtc is DateTime until && publishedUtc >= until);
    }

    /// <summary>
    /// Returns whether this source's library folder already holds at least one synced video, i.e. it has
    /// been synced successfully before. A missing or empty folder marks a new source.
    /// </summary>
    private static bool HasExistingVideos(PluginConfiguration config, SourceDefinition source)
    {
        if (string.IsNullOrWhiteSpace(config.LibraryBasePath) || string.IsNullOrWhiteSpace(source.Name))
        {
            return true;
        }

        var sourceDir = Path.Combine(config.LibraryBasePath, SyncSeasonLayout.SanitizeFileName(source.Name));
        if (!Directory.Exists(sourceDir))
        {
            return false;
        }

        try
        {
            return Directory.EnumerateFiles(sourceDir, "*.strm", SearchOption.AllDirectories).Any();
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static int GetMaxEntryScanCount(int videoRetentionDays, int maxVideosPerSource)
    {
        if (videoRetentionDays <= 0)
        {
            return 0;
        }

        var retentionBasedLimit = Math.Max(
            MinimumRetentionEntryScanCount,
            videoRetentionDays * EstimatedUploadsPerDayForRetentionScan);

        if (maxVideosPerSource > 0)
        {
            return Math.Min(retentionBasedLimit, maxVideosPerSource);
        }

        return retentionBasedLimit;
    }

    private static int GetPlaylistDiscoveryLimit(int recentPlaylistsToKeep)
    {
        return recentPlaylistsToKeep > 0 ? recentPlaylistsToKeep : 0;
    }

    private static int GetPlaylistVideoLimit(int maxVideosPerSource)
    {
        return maxVideosPerSource > 0 ? maxVideosPerSource : 0;
    }
}
