using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using shrimpcast.Data.Repositories.Interfaces;
using shrimpcast.Entities;
using shrimpcast.Entities.DTO;
using shrimpcast.Helpers;
using shrimpcast.Hubs;
using shrimpcast.Hubs.Dictionaries;

namespace shrimpcast.Controllers
{
    [ApiController, Route("api/[controller]")]
    public class MediaServerController(IFFMPEGRepository ffmpegRepository, IMediaServerStreamRepository mediaServerStreamRepository, IRTMPEndpointRepository rtmpEndpointRepository, ISessionRepository sessionRepository, Processes<SiteHub> processes, MediaServerLogs<SiteHub> mediaServerLogs, LBMetrics<SiteHub> lbMetrics, IHubContext<SiteHub> hubContext, ConfigurationSingleton configurationSingleton) : ControllerBase
    {
        private readonly IFFMPEGRepository _ffmpegRepository = ffmpegRepository;
        private readonly IMediaServerStreamRepository _mediaServerStreamRepository = mediaServerStreamRepository;
        private readonly IRTMPEndpointRepository _rtmpEndpointRepository = rtmpEndpointRepository;
        private readonly ISessionRepository _sessionRepository = sessionRepository;
        private readonly Processes<SiteHub> _processes = processes;
        private readonly MediaServerLogs<SiteHub> _mediaServerLogs = mediaServerLogs;
        private readonly LBMetrics<SiteHub> _lbMetrics = lbMetrics;
        private readonly IHubContext<SiteHub> _hubContext = hubContext;
        private readonly ConfigurationSingleton _configurationSingleton = configurationSingleton;

        [HttpGet, Route("GetSystemStats")]
        public async Task<object> GetSystemStats(string sessionToken, bool selfInstanceOnly)
        {
            await _sessionRepository.VerifyAdmin(sessionToken);
            var selfInstanceName = Constants.SELF_INSTANCE_LB_NAME;
            return new
            {
                selfInstanceName,
                instances = _lbMetrics.All.Values.Where(instance => selfInstanceOnly ? instance.InstanceName == selfInstanceName
                                                                                     : instance.InstanceName != selfInstanceName)
                                                 .OrderByDescending(instance => instance.InstanceName)
                                                 .Select(instance => new
                                                 {
                                                     stats = instance,
                                                     isHealthy = (DateTime.UtcNow - instance.ReportTime).TotalSeconds < 9,
                                                 }),
            };
        }

        [HttpGet, Route("GetStreamStats")]
        public async Task<object> GetStreamStats(string sessionToken)
        {
            await _sessionRepository.VerifyAdmin(sessionToken);
            var streamNames = (await _mediaServerStreamRepository.GetAll())
                .Select(s => s.Name)
                .ToHashSet();

            return _processes.All.Select(p => new
            {
                name = p.Key,
                rawJsonSettings = new
                {
                    stream = p.Value.Stream,
                    launchCommand = p.Value.LaunchCommand,
                },
                streamUrl = p.Value.Stream.RequiresGoldStatus
                        ? p.Value.StreamPath.Replace("/streams/", $"/streams/{sessionToken}/")
                        : p.Value.StreamPath,
                isRestricted = p.Value.Stream.RequiresGoldStatus,
                processStatus = new
                {
                    runningStatus = !p.Value.Stream.IsEnabled ? "Stopping"
                                : ProcessLauncher.HasProcessExited(p.Value.Process) ? "Starting"
                                : p.Value.Stream_IsDownloading
                                  ?? (System.IO.File.Exists(p.Value.FullStreamPath) ? "Connected" : "Connecting"),
                    runningTime = TimeSpan.FromSeconds((int)(DateTime.UtcNow - p.Value.StartTime).TotalSeconds),
                    bitrate = p.Value.Bitrate,
                    cpuUsage = p.Value.ProcessorUsageComputed,
                    viewers = p.Value.Viewers.Count,
                    endPlaylist = p.Value.Playlist_IsPlaylistOnEndEvent ? p.Value.Stream.PlayOnEnd : null,
                    playing = p.Value.Stream.IsPlaylist
                        ? (streamNames.Contains(p.Value.Playlist_CurrentlyPlaying!)
                            ? p.Value.Playlist_CurrentlyPlaying
                            : p.Value.Stream_IngressUri)
                        : null
                }
            });
        }

        [HttpGet, Route("GetStreamLogs")]
        public async Task<IEnumerable<string>> GetStreamLogs(string sessionToken, string? Name)
        {
            await _sessionRepository.VerifyAdmin(sessionToken);
            if (Name == null)
            {
                var activeFfmpegProcessCount = $"Active FFMPEG processes: {_ffmpegRepository.GetActiveFFMPEGProcesses().Length}";
                var activeDownloadCount = $"Active downloads: {_ffmpegRepository.GetActiveDownloads().Length}";
                var systemTime = $"Uptime: {DateTime.UtcNow - _configurationSingleton.StartTime:dd\\:hh\\:mm\\:ss}";
                var mediaLogs = _mediaServerLogs.Logs.Select(l => $"{l.AddedAt}Z: {l.Content}");
                return mediaLogs.Prepend(systemTime).Prepend(activeFfmpegProcessCount).Prepend(activeDownloadCount);
            }
            _processes.All.TryGetValue(Name, out var streamInfo);
            if (streamInfo == null) return [];
            return streamInfo.Logs.Select(l => $"{l.AddedAt}Z: {l.Content}");
        }

        [HttpPost, Route("Probe")]
        public async Task<object?> Probe([FromForm] ProbeDTO probeDTO)
        {
            await _sessionRepository.VerifyAdmin(probeDTO.SessionToken);
            return await _ffmpegRepository.ProbeStreamProcess(probeDTO.CustomHeaders, probeDTO.URL, probeDTO.ForceHLS);
        }

        [HttpGet, Route("Streams/{Name}/{File}")]
        [HttpGet, Route("Streams/{SessionToken}/{Name}/{File}")]
        [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true, Duration = 0)]
        public async Task<IActionResult> Streams(string Name, string File, string? SessionToken = null)
        {
            var isPlaylist = File.EndsWith("m3u8");
            var isPlaylistInfo = File.EndsWith("info");
            if (!isPlaylist && !isPlaylistInfo && !Constants.IsDevelopment()) return UnprocessableEntity();

            _processes.All.TryGetValue(Name, out var streamInfo);

            var hasAccess = true;
            if (streamInfo != null && streamInfo.Stream.RequiresGoldStatus)
            {
                var account = await _sessionRepository.GetExistingByTokenAsync(SessionToken ?? string.Empty);
                if (account == null || (!account.IsAdmin && !account.IsMod && !account.IsGolden))
                {
                    hasAccess = false;
                }

                if (!hasAccess && !isPlaylistInfo) return Unauthorized();
            }

            if (isPlaylistInfo) return ReturnPlaylistInfo(streamInfo, hasAccess);
            else if (streamInfo == null) return NotFound();

            streamInfo.Viewers.AddOrUpdate(HttpContext.Connection.RemoteIpAddress!, DateTime.UtcNow, (k, oldValue) => DateTime.UtcNow);
            var directory = _ffmpegRepository.GetStreamDirectory(Name);
            var contentType = isPlaylist ? "application/vnd.apple.mpegurl" : "video/mp2t";
            var path = Path.Combine(directory, File.ToLower());
            if (!System.IO.File.Exists(path)) return NotFound();
            return PhysicalFile(path, contentType);
        }

        private IActionResult ReturnPlaylistInfo(StreamInfo? streamInfo, bool hasAccess)
        {
            var isDownloading = streamInfo?.Stream_IsDownloading;
            var isStarting = !System.IO.File.Exists(streamInfo?.FullStreamPath);
            var title = _mediaServerStreamRepository.GetFilenameFromUrlQueryParams(
                streamInfo?.Stream_IngressUri, isDownloading);

            return Ok(new
            {
                title,
                status = !hasAccess ? Constants.StreamStatus.StreamForbidden
                       : streamInfo == null ? Constants.StreamStatus.StreamOffline
                       : isDownloading != null ? Constants.StreamStatus.StreamDownloading
                       : isStarting ? Constants.StreamStatus.StreamStarting : Constants.StreamStatus.StreamPlaying
            });
        }


        [HttpPost, Route("AuthenticatePublish")]
        public async Task<IActionResult> AuthenticatePublish()
        {
            var data = await HttpContext.Request.ReadFormAsync();
            string? streamName = data["name"];
            string? auth = data["auth"];
            string? call = data["call"];

            if (streamName == null || auth == null || call == null) return UnprocessableEntity();

            var endpoint = await _rtmpEndpointRepository.GetByName(streamName);
            if (endpoint!.PublishKey != auth) return Unauthorized();

            var isConnected = call == "publish";
            var status = isConnected ? "CONNECTED" : "DISCONNECTED";
            endpoint.PublishStatus = status;

            await _rtmpEndpointRepository.Edit(endpoint);
            await _hubContext.Clients.All.SendAsync("PublishStatusChange", new
            {
                endpoint.Name,
                status,
            });

            return Ok();
        }

        [HttpPost, Route("SendInstanceMetrics")]
        public IActionResult SendInstanceMetrics(LBMetric metric)
        {
            var config = _configurationSingleton.Configuration;
            var authToken = HttpContext.Request.Headers["Auth-Token"].ToString();
            if (config.LbAuthToken != authToken) return Unauthorized();

            metric.RemoteAddress = HttpContext.Connection.RemoteIpAddress?.ToString();
            _lbMetrics.All.AddOrUpdate($"{metric.RemoteAddress}-{metric.InstanceName}", metric, (k, oldValue) => metric);
            return Ok();
        }

        [HttpGet, Route("RemoveInstanceMetrics")]
        public async Task<bool> RemoveInstanceMetrics(string sessionToken, string key)
        {
            await _sessionRepository.VerifyAdmin(sessionToken);
            return _lbMetrics.All.TryRemove(key, out _);
        }

        [HttpPost, Route("EditStream")]
        public async Task<bool> EditStream([FromBody] MediaServerStreamDTO mediaServerStreamDTO)
        {
            await _sessionRepository.VerifyAdmin(mediaServerStreamDTO.SessionToken);
            var edited = await _mediaServerStreamRepository.Edit(mediaServerStreamDTO.MediaServerStream);
            _ffmpegRepository.StopStreamProcess(mediaServerStreamDTO.MediaServerStream.Name, "edited", true);
            return edited;
        }
    }
}
