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

        public async Task<(CachedRemoteMediaInfo? mediaInfo, string? errorMessage)> GetByTMDBUrl(string TMDBUrl)
        {
            var (mediaInfo, errorMessage) = TMDBLink.Parse(TMDBUrl);
            if (errorMessage != null || mediaInfo == null) return (null, errorMessage);

            if (await _context.CachedRemoteMediaInfo.FirstOrDefaultAsync(
                  m => m.TMDBId == mediaInfo.TMDBId
                    && m.SeasonNo == mediaInfo.SeasonNo
                    && m.EpisodeNo == mediaInfo.EpisodeNo) is var cachedMedia && cachedMedia != null)
            {
                return (cachedMedia, null);
            }
            
            var remoteMedia = await FindRemoteMediaUrl(mediaInfo);
            if (remoteMedia.errorMessage != null) return (null, remoteMedia.errorMessage);

            mediaInfo.MediaUrl = remoteMedia.remoteMediaUrl;
            return (await Add(mediaInfo), null);
        }

        private async Task<(string? remoteMediaUrl, string? errorMessage)> FindRemoteMediaUrl(CachedRemoteMediaInfo mediaInfo)
        {
            ((string Hash, string Title)? remoteMedia, string? errorMessage) suitableTorrent = await FindSuitableTorrent(mediaInfo);
            if (suitableTorrent.errorMessage != null || suitableTorrent.remoteMedia == null) return (null, suitableTorrent.errorMessage);

            var torrentHash = suitableTorrent.remoteMedia.Value.Hash;
            var config = _configurationSingleton.Configuration;
            using var client = new TorBoxClient(config.TorboxApiKey);
            var createTorrentResponse = (await client.Api<ITorrentsApi>().CreateTorrentAsync(
                magnet: $"magnet:?xt=urn:btih:{torrentHash}",
                addOnlyIfCached: true)).Ok();

            if (createTorrentResponse is not { Success: true }
                || createTorrentResponse.Data == null
                || (createTorrentResponse.Data.TorrentId is var torrentId && torrentId == null))
            {
                return (null, $"[Remote]: TorBox CreateTorrentAsync request for {torrentHash} failed.");
            }

            var getFileInfoResponse = (await client.Api<ITorrentsApi>().GetTorrentInfoAsync(
                hash: torrentHash,
                useCacheLookup: true)).Ok();

            if (getFileInfoResponse is not { Success: true }
                || getFileInfoResponse.Data == null
                || getFileInfoResponse.Data.Files == null
                || getFileInfoResponse.Data.Files.Count == 0)
            { 
                return (null, $"[Remote]: TorBox GetTorrentInfoAsync request for {torrentHash} failed.");
            }

            var suitableFile = getFileInfoResponse.Data.Files.FirstOrDefault(file =>
            file.Name != null && (file.Name.EndsWith(".mkv")
                                || file.Name.EndsWith(".mp4")
                                || file.Name.EndsWith(".avi"))) ?? throw new InvalidOperationException("Could not find suitable file");

            var requestDownloadLink =
                $"https://api.torbox.app/v1/api/torrents/requestdl?token={config.TorboxApiKey}&torrent_id={torrentId}&file_id={suitableFile.Id}&redirect=true&filename={suitableTorrent.remoteMedia.Value.Title}";
            return (requestDownloadLink, null);
        }

        private async Task<((string Hash, string Title)? remoteMedia, string? errorMessage)> FindSuitableTorrent(CachedRemoteMediaInfo mediaInfo)
        {
            var config = _configurationSingleton.Configuration;
            var targetLang = config.AutomaticModeMediaLanguage.ToLower();
            var torrentClawUrl = $"https://torrentclaw.com/api/v1/search?api_key={config.TorrentClawApiKey}&tmdbid={mediaInfo.TMDBId}&size_max_gb=10&verified=true&lang={targetLang}&quality_max=1080p&limit=1";
            if (mediaInfo.SeasonNo != null) torrentClawUrl += $"&season={mediaInfo.SeasonNo}&episode={mediaInfo.EpisodeNo}";

            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            client.DefaultRequestHeaders.Add("User-Agent", $"shrimpcast/{Constants.BACKEND_VERSION}");

            var request = new HttpRequestMessage(HttpMethod.Get, torrentClawUrl);
            var response = await client.SendAsync(request);
            response.EnsureSuccessStatusCode();
            var responseContent = await response.Content.ReadAsStringAsync();
            var mediaObject = JsonConvert.DeserializeObject<TorrentClawResponse>(responseContent);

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

            var title = HttpUtility.UrlEncode($"{targetResult.Title} ({targetResult.Year})");
            return ((suitableTorrents[0].InfoHash, title), null);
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
