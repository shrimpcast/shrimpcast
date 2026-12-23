using Microsoft.EntityFrameworkCore;

namespace shrimpcast.Entities.DB
{
    [Index(nameof(Name), IsUnique = true)]
    public class MediaServerStream
    {
        public int MediaServerStreamId { get; set; }

        public required bool IsEnabled { get; set; }

        public required string Name { get; set; }

        public required string IngressUri { get; set; }

        public required bool ExitOnFail { get; set; }

        public string? CustomHeaders { get; set; }

        public string? CustomAudioHeaders { get; set; }

        public required int VideoStreamIndex { get; set; }

        public required string VideoEncodingPreset { get; set; }

        public int VideoTranscodingBitrate { get; set; }

        public int VideoTranscodingFramerate { get; set; }

        public string? VideoTranscodingPreset { get; set; }

        public bool VideoStreamProbeForceHLS { get; set; }

        public int? AudioStreamIndex { get; set; }

        public string? AudioEncodingPreset { get; set; }

        public int AudioAACBitrate { get; set; }

        public int AudioTranscodingVolume { get; set; }

        public bool AudioTranscodingLoudnessNormalization { get; set; }

        public string? AudioCustomSource { get; set; }

        public bool AudioCustomSourceProbeForceHLS { get; set; }

        public string? Watermark { get; set; }

        public string? Subtitles { get; set; }

        public TimeSpan? StartAt { get; set; }

        public required bool IsPlaylist { get; set; }

        public string? PlaylistPreset { get; set; }

        public string? PlayOnEnd { get; set; }

        public bool Randomize { get; set; }

        public bool DownloadBeforePlay { get; set; }

        public bool ShowStats { get; set; }

        public bool RequiresGoldStatus { get; set; }

        public int? SubtitleStreamIndex { get; set; }

        public MediaServerStream Clone() => (MediaServerStream)MemberwiseClone();
    }
}
