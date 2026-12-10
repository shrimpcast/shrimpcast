using shrimpcast.Entities.DB;

namespace shrimpcast.Data.Repositories.Interfaces
{
    public interface ICachedRemoteMediaInfoRepository
    {
        Task<(CachedRemoteMediaInfo? mediaInfo, string? errorMessage)> GetByTMDBUrl(string TMDBUrl);
    }
}
