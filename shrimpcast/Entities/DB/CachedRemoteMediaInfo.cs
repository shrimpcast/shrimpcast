using Microsoft.EntityFrameworkCore;

namespace shrimpcast.Entities.DB
{
    [Index(nameof(MediaUrl), IsUnique = true)]
    public class CachedRemoteMediaInfo
    {
        public int CachedRemoteMediaInfoId { get; set; }

        public int TMDBId { get; set; }

        public bool IsShowEpisode { get; set; }

        public int? SeasonNo { get; set; }

        public int? EpisodeNo { get; set; }

        public required string TMDBUrl { get; set; }

        public string? MediaUrl { get; set; }
    }
}

