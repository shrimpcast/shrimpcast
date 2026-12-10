namespace shrimpcast.Entities.DB
{
    public class CachedRemoteMediaInfo
    {
        public int CachedRemoteMediaInfoId { get; set; }

        public int TMDBId { get; set; }

        public bool IsShowType { get; set; }

        public int? SeasonNo { get; set; }

        public int? EpisodeNo { get; set; }

        public string? MediaUrl { get; set; }
    }
}

