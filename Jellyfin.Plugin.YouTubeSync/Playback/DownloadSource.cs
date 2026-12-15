namespace Jellyfin.Plugin.YouTubeSync.Playback;

/// <summary>
/// Resolved inputs for preparing a downloadable MP4, with YouTube's reported size for those streams
/// when known (used to show the download's total size / progress).
/// </summary>
public sealed record DownloadSource(ManagedPlaybackInput Input, long? EstimatedBytes);
