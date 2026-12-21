using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using shrimpcast.Data.Context;
using shrimpcast.Data.Repositories.Interfaces;
using shrimpcast.Entities;
using shrimpcast.Entities.DB;
using shrimpcast.Helpers;
using System.Web;
using TorBox.Sdk;
using TorBox.Sdk.Api;

namespace shrimpcast.Data.Repositories
{
    public partial class CachedRemoteMediaInfoRepository(APPContext context, ConfigurationSingleton configurationSingleton) : ICachedRemoteMediaInfoRepository
    {
        private readonly APPContext _context = context;
        private readonly ConfigurationSingleton _configurationSingleton = configurationSingleton;

        private async Task<CachedRemoteMediaInfo> Add(CachedRemoteMediaInfo mediaInfo)
        {
            await _context.CachedRemoteMediaInfo.AddAsync(mediaInfo);
            return await _context.SaveChangesAsync() > 0 ? mediaInfo : throw new Exception("Could not create CachedRemoteMediaInfo");
        }

        public async Task<int> ResetRecords() =>
            await _context.CachedRemoteMediaInfo.ExecuteDeleteAsync();

        public async Task<CachedRemoteMediaInfo> GetCachedByTitle(string Title) =>
            await _context.CachedRemoteMediaInfo.AsNoTracking().FirstAsync(m => m.MediaUrl != null && m.MediaUrl.EndsWith($"filename={Title}"));

        private async Task<CachedRemoteMediaInfo?> GetByMetadata(CachedRemoteMediaInfo mediaInfo) =>
            await _context.CachedRemoteMediaInfo.FirstOrDefaultAsync(
                  m => m.TMDBId == mediaInfo.TMDBId
                    && m.SeasonNo == mediaInfo.SeasonNo
                    && m.EpisodeNo == mediaInfo.EpisodeNo);

        private async Task<CachedRemoteMediaInfo> UpdateMediaUrl(CachedRemoteMediaInfo mediaInfo, string mediaUrl)
        {
            var trackedObject = await GetByMetadata(mediaInfo) ?? throw new Exception($"Could not find metadata for {mediaUrl}");
            trackedObject.MediaUrl = mediaUrl;
            return await _context.SaveChangesAsync() > 0 ? mediaInfo : throw new Exception("Could not update CachedRemoteMediaInfo mediaUrl");
        }

        public async Task<(string? remoteMediaUrl, string? errorMessage)> GetByTMDBUrl(string TMDBUrl)
        {
            var (mediaInfo, errorMessage) = TMDBLink.Parse(TMDBUrl);
            if (errorMessage != null || mediaInfo == null) return (null, errorMessage);

            if (await GetByMetadata(mediaInfo) is var cachedMedia && cachedMedia != null)
            {
                return (cachedMedia.MediaUrl, null);
            }

            var remoteMedia = await FindRemoteMediaUrl(mediaInfo);
            if (remoteMedia.errorMessage != null) return (null, remoteMedia.errorMessage);

            return (remoteMedia.remoteMediaUrl, null);
        }

        private async Task<(string? remoteMediaUrl, string? errorMessage)> FindRemoteMediaUrl(CachedRemoteMediaInfo mediaInfo)
        {
            ((TorrentClawResultTorrent[] CandidateHashes, string Title)? remoteMedia, string? errorMessage) = await FindSuitableTorrent(mediaInfo);
            if (errorMessage != null || remoteMedia == null) return (null, errorMessage);

            var config = _configurationSingleton.Configuration;
            using var client = new TorBoxClient(config.TorboxApiKey);
            (string hash, long? id)? candidateTorrent = null;

            foreach (var candidate in remoteMedia.Value.CandidateHashes)
            {
                var createTorrentResponse = (await client.Api<ITorrentsApi>().CreateTorrentAsync(
                    magnet: $"magnet:?xt=urn:btih:{candidate.InfoHash}",
                    addOnlyIfCached: true)).Ok();

                if (createTorrentResponse is not { Success: true }
                    || createTorrentResponse.Data == null
                    || (createTorrentResponse.Data.TorrentId is var torrentId && torrentId == null))
                {
                    continue;
                }
                else
                {
                    candidateTorrent = (candidate.InfoHash, torrentId);
                    break;
                }
            }

            if (candidateTorrent == null)
            {
                return (null, $"[Remote]: TorBox CreateTorrentAsync request for {mediaInfo.TMDBUrl} failed.");
            }

            var getFileInfoResponse = (await client.Api<ITorrentsApi>().GetTorrentInfoAsync(
                hash: candidateTorrent.Value.hash,
                useCacheLookup: true)).Ok();

            if (getFileInfoResponse is not { Success: true }
                || getFileInfoResponse.Data == null
                || getFileInfoResponse.Data.Files == null
                || getFileInfoResponse.Data.Files.Count == 0)
            {
                return (null, $"[Remote]: TorBox GetTorrentInfoAsync request for {candidateTorrent.Value.hash} failed.");
            }

            long minFileSize = (mediaInfo.IsShowEpisode ? config.MinSizeForAutomaticEpisodeMB : config.MinSizeForAutomaticMovieMB) * 1000 * 1000;
            var suitableFile = getFileInfoResponse.Data.Files.FirstOrDefault(file => file.Name != null &&
                                  (file.Name.EndsWith(".mkv")
                                || file.Name.EndsWith(".mp4")
                                || file.Name.EndsWith(".avi"))
                                && file.Size > minFileSize);

            if (suitableFile == null)
            {
                return (null, $"[Remote]: could not find suitable [MP4, MKV, AVI] file for {candidateTorrent.Value.hash}");
            }

            var requestDownloadLink =
                $"https://api.torbox.app/v1/api/torrents/requestdl?token={config.TorboxApiKey}&torrent_id={candidateTorrent.Value.id}&file_id={suitableFile.Id}&redirect=true&filename={remoteMedia.Value.Title}";

            await UpdateMediaUrl(mediaInfo, requestDownloadLink);

            return (requestDownloadLink, null);
        }

        private async Task<((TorrentClawResultTorrent[] CandidateHashes, string Title)? remoteMedia, string? errorMessage)> FindSuitableTorrent(CachedRemoteMediaInfo mediaInfo)
        {
            var config = _configurationSingleton.Configuration;
            var targetLang = config.AutomaticModeMediaLanguage.ToLower();
            var torrentClawUrl = $"https://torrentclaw.com/api/v1/search?api_key={config.TorrentClawApiKey}&tmdbid={mediaInfo.TMDBId}&size_max_gb=10&verified=true&lang={targetLang}&quality_max=1080p&limit=1&type={(mediaInfo.IsShowEpisode ? "show" : "movie")}";
            if (mediaInfo.SeasonNo != null) torrentClawUrl += $"&season={mediaInfo.SeasonNo}&episode={mediaInfo.EpisodeNo}";

            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            client.DefaultRequestHeaders.Add("User-Agent", $"shrimpcast/{Constants.BACKEND_VERSION}");

            var request = new HttpRequestMessage(HttpMethod.Get, torrentClawUrl);
            var response = await client.SendAsync(request);
            response.EnsureSuccessStatusCode();
            var responseContent = await response.Content.ReadAsStringAsync();
            var mediaObject = JsonConvert.DeserializeObject<TorrentClawResponse>(responseContent);

            await Add(mediaInfo);

            if (mediaObject == null || mediaObject.Results.Length == 0)
            {
                return (null, $"[Remote]: {torrentClawUrl} returned no results");
            }

            var targetResult = mediaObject.Results[0];
            if (targetResult.Torrents.Length == 0)
            {
                return (null, $"[Remote]: {torrentClawUrl} returned no torrents");
            }

            var suitableTorrents = targetResult.Torrents.Where(torrent => !string.IsNullOrEmpty(torrent.InfoHash)
                                                                          && torrent.Languages.Length == 1
                                                                          && torrent.Languages[0] == targetLang
                                                                          && torrent.AudioTracks.Length == 1
                                                                          && torrent.AudioTracks[0].Lang == targetLang).ToArray();
            if (suitableTorrents.Length == 0)
            {
                return (null, $"[Remote]: could not find any suitable torrents for {torrentClawUrl}");
            }

            var title = HttpUtility.UrlEncode($"{targetResult.Title}{(mediaInfo.SeasonNo != null ? $" [S{mediaInfo.SeasonNo}E{mediaInfo.EpisodeNo}]" : "")} ({targetResult.Year})");
            return ((suitableTorrents, title), null);
        }
    }

    public class TorrentClawResponse
    {
        public required TorrentClawResult[] Results { get; set; }
    }

    public class TorrentClawResult
    {
        public required string Title { get; set; }

        public required int Year { get; set; }

        public required TorrentClawResultTorrent[] Torrents { get; set; }
    }

    public class TorrentClawResultTorrent
    {
        public required string InfoHash { get; set; }

        public required string[] Languages { get; set; }

        public required TorrentClawResultTorrentAudioTrack[] AudioTracks { get; set; }
    }

    public class TorrentClawResultTorrentAudioTrack
    {
        public required string Lang { get; set; }
    }
}
