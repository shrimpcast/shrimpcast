using shrimpcast.Entities.DB;

namespace shrimpcast.Data.Repositories.Interfaces
{
    public interface ICachedRemoteMediaInfoRepository
    {
        Task<(string? remoteMediaUrl, string? errorMessage)> GetByTMDBUrl(string TMDBUrl);
        Task<CachedRemoteMediaInfo> GetCachedByTitle(string Title);
        Task<int> ResetRecords();
    }
}
