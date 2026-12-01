namespace Jellyfin.Plugin.Requests.Services;

/// <summary>
/// Provider ids that identify a single track. Tracks also carry their album's ids (so "In library"
/// and "album requested" work), but only these tell two tracks of the same album apart.
/// </summary>
internal static class MusicIds
{
    public const string DeezerAlbum = "DeezerAlbum";
    public const string DeezerTrack = "DeezerTrack";
    public const string MusicBrainzRecording = "MusicBrainzRecording";
    public const string MusicBrainzReleaseGroup = "MusicBrainzReleaseGroup";

    private static readonly string[] TrackIds = { DeezerTrack, MusicBrainzRecording };

    public static bool IsTrackId(string provider)
        => TrackIds.Contains(provider, StringComparer.OrdinalIgnoreCase);

    /// <summary>True when both id maps share a track id with the same value.</summary>
    public static bool SameTrack(IReadOnlyDictionary<string, string> left, IReadOnlyDictionary<string, string> right)
        => TrackIds.Any(key => left.TryGetValue(key, out var a)
            && right.TryGetValue(key, out var b)
            && string.Equals(a, b, StringComparison.OrdinalIgnoreCase));
}
