using Hangfire;
using Microsoft.EntityFrameworkCore;
using shrimpcast.Data.Repositories.Interfaces;
using shrimpcast.Entities;
using shrimpcast.Entities.DB;
using shrimpcast.Helpers;
using shrimpcast.Hubs;
using shrimpcast.Hubs.Dictionaries;
using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Web;

namespace shrimpcast.Data.Repositories
{
    public class FFMPEGRepository(IMediaServerStreamRepository mediaServerStreamRepository, ICachedRemoteMediaInfoRepository cachedRemoteMediaInfoRepository, Processes<SiteHub> processes, MediaServerLogs<SiteHub> mediaServerLogs, Connections<SiteHub> activeConnections, ConfigurationSingleton configurationSingleton, IPollRepository pollRepository) : IFFMPEGRepository
    {
        private readonly IMediaServerStreamRepository _mediaServerStreamRepository = mediaServerStreamRepository;
        private readonly ICachedRemoteMediaInfoRepository _cachedRemoteMediaInfoRepository = cachedRemoteMediaInfoRepository;
        private readonly Processes<SiteHub> _processes = processes;
        private readonly MediaServerLogs<SiteHub> _mediaServerLogs = mediaServerLogs;
        private readonly Connections<SiteHub> _activeConnections = activeConnections;
        private readonly ConfigurationSingleton _configurationSingleton = configurationSingleton;
        private readonly IPollRepository _pollRepository = pollRepository;
        private const string FFMPEGProcess = "ffmpeg";
        private const string WGETProcess = "wget";
        private const string FFProbeProcess = "ffprobe";
        private const string StreamsPath = "streams";
        private static string ShellProcess = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh";
        private static string ShellCommandOption = OperatingSystem.IsWindows() ? "/c" : "-c";
        private static bool Initialized = false;

        #region General init
        public void Initialize()
        {
            if (Initialized) throw new Exception("Initialize() can only be called once per runtime");
            KillAllProcesses();
            RecurringJob.AddOrUpdate("process-scheduler-tasks", () => ProcessSchedulerTasks(), Constants.SECONDS_TO_CRON(3));
            MediaServerLog("Initialized process scheduler tasks");
            Initialized = true;
        }

        #endregion

        #region Process lifecycle
        public async Task<JsonNode?> ProbeStreamProcess(string? Headers, string URL, bool ForceHLS)
        {
            var command = BuildProbeCommand(Headers, URL, ForceHLS);
            try
            {
                var probe = await ProcessLauncher.LaunchProcess(FFProbeProcess, command, ReturnOutput: true, OperationTimeout: 25);
                return JsonNode.Parse(probe);
            }
            catch (Exception)
            {
                return $"Error: Probe failed ({FFProbeProcess} {command})";
            }
        }

        private StreamInfo InitStreamProcess(MediaServerStream stream, MediaServerStream? playlist = null, bool isPlaylistOnEndEvent = false)
        {
            try
            {
                var streamName = playlist != null ? playlist.Name : stream.Name;
                CleanStreamDirectory(streamName);
                var streamInfo = BuildStreamCommand(stream, playlist, isPlaylistOnEndEvent);
                _processes.All.AddOrUpdate(streamName, streamInfo, (k, oldValue) => streamInfo);

                streamInfo.Process.OutputDataReceived += (_, e) => LogFfmpeg(streamName, e?.Data);
                streamInfo.Process.ErrorDataReceived += (_, e) => LogFfmpeg(streamName, e?.Data);
                streamInfo.Process.Exited += (sender, e) => LogProcessCrash(streamName);

                streamInfo.Process.Start();
                streamInfo.Process.BeginOutputReadLine();
                streamInfo.Process.BeginErrorReadLine();

                MediaServerLog($"Started process {streamName}{(playlist != null ? $". [PLAYLIST] Playing: {stream.Name}{(streamInfo.Playlist_CurrentlyPlaying == streamInfo.Stream_IngressUri ? "" : $" ({streamInfo.Stream_IngressUri})")}" : null)}");
                CleanExistingVotes(streamName);
                return streamInfo;
            }
            catch (Exception ex)
            {
                MediaServerLog($"Could not start process {stream.Name}. {ex.Message}");
                throw new Exception("Failed to start process");
            }
        }

        public void StopStreamProcess(string stream, string reason, bool resetPlaylist)
        {
            _processes.All.TryGetValue(stream, out var processInfo);
            if (processInfo == null || ProcessLauncher.HasProcessExited(processInfo.Process)) return;
            MediaServerLog($"Stop called on process {stream}. Reason = {reason}");
            processInfo.Stream.IsEnabled = false;

            if (resetPlaylist)
            {
                processInfo.Playlist_CurrentlyPlaying = null;
                processInfo.Playlist_IsPlaylistOnEndEvent = false;
                processInfo.Stream_IngressUri = null;
            }

            try
            {
                processInfo.Process.Kill(true);
                CleanStreamDirectory(stream);
                MediaServerLog($"Stopped process {stream}");
            }
            catch (Exception ex)
            {
                MediaServerLog($"ERROR: Could not stop {stream}. {ex.Message}");
                throw new Exception("Failed to stop process");
            }
        }
        #endregion

        #region Logs
        private void LogFfmpeg(string stream, string? log)
        {
            _processes.All.TryGetValue(stream, out var streamInfo);
            if (streamInfo == null || log == null) return;
            log = log.Trim();

            if (log == Constants.WGET_FINISHED_DOWNLOAD) streamInfo.Stream_IsDownloading = null;

            if (streamInfo.Stream_ShowStats && log.StartsWith(Constants.VOD_TOTAL_DURATION))
            {
                try
                {
                    var parsedLog = log[Constants.VOD_TOTAL_DURATION.Length..].Trim().Split(",")[0];
                    if (TimeSpan.TryParse(parsedLog, out var parsedTimespan))
                    {
                        var durationFile = Path.Combine(GetStreamDirectory(stream), "totalDuration.txt");
                        var currentTimeFormat = "%{eif:floor(t/3600):d:2}:%{eif:floor(mod(t,3600)/60):d:2}:%{eif:floor(mod(t,60)):d:2}";
                        File.WriteAllText(durationFile, $"{currentTimeFormat} / {parsedTimespan:hh\\:mm\\:ss}");
                    }
                }
                catch (Exception)
                {
                    MediaServerLog($"Warning: malformed duration: [{log}]");
                }
            }

            if (streamInfo.Logs.Count >= 200) streamInfo.Logs.TryDequeue(out _);
            streamInfo.Logs.Enqueue((DateTime.UtcNow, log));
        }

        private void LogProcessCrash(string streamName)
        {
            _processes.All.TryGetValue(streamName, out var streamInfo);
            var reason = string.Empty;
            MediaServerLog($"=============== BEGIN EXIT REPORT ===============");
            MediaServerLog($"Process {streamName} exited");
            if (streamInfo != null)
            {
                if (streamInfo.Stream.IsPlaylist && streamInfo.Playlist_CurrentlyPlaying != null)
                {
                    MediaServerLog($"Playlist item: {streamInfo.Playlist_CurrentlyPlaying}{(streamInfo.Playlist_CurrentlyPlaying == streamInfo.Stream_IngressUri ? "" : $" ({streamInfo.Stream_IngressUri}")}");
                }
                MediaServerLog($"Duration: {TimeSpan.FromSeconds((int)(DateTime.UtcNow - streamInfo.StartTime).TotalSeconds)}");
                MediaServerLog($"Last 5 logs: [{string.Join(",", streamInfo.Logs.TakeLast(5).Select(l => (l.AddedAt, l.Content.Trim())))}]");
                var exitCode = ProcessLauncher.GetExitCode(streamInfo.Process);
                if (exitCode != int.MinValue) MediaServerLog($"Exit code: {exitCode}");
            }
            MediaServerLog($"=============== END EXIT REPORT ===============");
        }

        public void MediaServerLog(string logContent)
        {
            if (_mediaServerLogs.Logs.Count >= 1000) _mediaServerLogs.Logs.TryDequeue(out _);
            _mediaServerLogs.Logs.Enqueue((DateTime.UtcNow, logContent));
        }
        #endregion

        #region Process scheduler tasks 
        [DisableConcurrentExecution(timeoutInSeconds: 5)]
        // Sequential process scheduler
        // Ensures the correct state of a stream process
        public async Task ProcessSchedulerTasks()
        {
            try
            {
                var streams = await _mediaServerStreamRepository.GetAll();

                foreach (var stream in streams)
                {
                    _processes.All.TryGetValue(stream.Name, out var streamInfo);

                    // stream disabled and process not in memory or running
                    if (streamInfo == null && !stream.IsEnabled)
                    {
                        continue;
                    }

                    // stream disabled and process still in memory or running
                    if (streamInfo != null && !stream.IsEnabled)
                    {
                        StopStreamProcess(stream.Name, "disabled", true);
                        _processes.All.TryRemove(stream.Name, out var _);
                        continue;
                    }

                    if (
                        // stream enabled and process not in memory
                        streamInfo == null && stream.IsEnabled
                        ||
                        // stream enabled and process in memory but not running
                        streamInfo != null && stream.IsEnabled && ProcessLauncher.HasProcessExited(streamInfo.Process)
                        )
                    {
                        if (stream.IsPlaylist)
                        {
                            var (nextStream, isPlaylistOnEndEvent) = GetPlaylistSource(streamInfo, streams, stream);
                            streamInfo = InitStreamProcess(await GetRemoteObject(nextStream, stream.Name), stream, isPlaylistOnEndEvent);
                        }
                        else
                        {
                            streamInfo = InitStreamProcess(await GetRemoteObject(stream, stream.Name));
                        }
                    }

                    var (AddedAt, Content) = streamInfo!.Logs.LastOrDefault();

                    // ------  check if process is stale  ------ //
                    if (Content != null && ((DateTime.UtcNow - AddedAt).TotalSeconds > 12))
                    {
                        StopStreamProcess(stream.Name, "stale", false);
                        continue;
                    }

                    // ------  check if process is corrupted  ------ //
                    if (Content != null && stream.ExitOnFail && Content.Contains(Constants.FFMPEG_INVALID_TS))
                    {
                        StopStreamProcess(stream.Name, "corrupted", false);
                        continue;
                    }

                    // ------  set process download progress ------ //
                    if (Content != null && streamInfo.Stream_IsDownloading != null)
                    {
                        CalculateDownloadPercentage(streamInfo, Content);
                    }

                    // ------ calculate process CPU usage ------ //
                    CalculateCPUUsage(streamInfo);

                    // ------ calculate stream bitrate ------ //
                    streamInfo.Bitrate = await GetStreamBitrate(stream.Name);

                    // ------ remove stale viewers ------ //
                    RemoveStaleViewers(streamInfo);

                    // ------ generate thumbnail ------ //
                    BackgroundJob.Enqueue(() => MakeThumbnail(stream.Name));
                }
            }
            catch (Exception ex)
            {
                MediaServerLog($"Job process-scheduler-tasks failed: {ex.Message}:{ex.InnerException}");
            }
        }

        private async Task<MediaServerStream> GetRemoteObject(MediaServerStream stream, string processName)
        {
            try
            {
                var config = _configurationSingleton.Configuration;
                string ingressUri = stream.IngressUri;
                if (config.IsPollAutomaticMode && processName == config.PollAutomaticModeStream)
                {
                    var (MeetsThreshold, Detail) = await _pollRepository.GetAutoPollTopOption();
                    if (MeetsThreshold)
                    {
                        var topOptionIngressUri = await _cachedRemoteMediaInfoRepository.GetCachedByTitle(HttpUtility.UrlEncode(Detail.PollOption.OptionValue));
                        MediaServerLog($"Found automatic poll leading option: {topOptionIngressUri.TMDBUrl}");
                        ingressUri = topOptionIngressUri.TMDBUrl;
                        try
                        {
                            await _pollRepository.RemoveAndNotify(Detail.PollOption.PollOptionId);
                            await _pollRepository.NotifyThresholdMet(Detail.PollOption.OptionValue);
                        }
                        catch (Exception ex)
                        {
                            MediaServerLog($"[Warning]: could not reset poll: {ex.Message}");
                        }
                    }
                }

                var (remoteMediaUrl, errorMessage) = await _cachedRemoteMediaInfoRepository.GetByTMDBUrl(ingressUri);
                if (errorMessage != null || remoteMediaUrl == null)
                {
                    if (errorMessage != null && (errorMessage.StartsWith("[Remote]:")
                        || errorMessage.StartsWith("[Parse]:"))) MediaServerLog(errorMessage);
                    return stream;
                }

                var clonedStream = stream.Clone();
                clonedStream.IngressUri = remoteMediaUrl;
                return clonedStream;
            }
            catch (Exception ex)
            {
                MediaServerLog($"Error while executing GetRemoteObject for {stream.Name}: {ex.Message}");
                return stream;
            }
        }

        private (MediaServerStream nextStream, bool isPlaylistOnEndEvent) GetPlaylistSource(StreamInfo? streamInfo, List<MediaServerStream> streams, MediaServerStream playlist)
        {
            var nextSourceName = string.Empty;
            var isPlaylistOnEndEvent = (streamInfo?.Playlist_IsPlaylistOnEndEvent).GetValueOrDefault();
            var getEndPlaylist = () => playlist = streams.First(stream => stream.Name == playlist.PlayOnEnd);

            try
            {
                var playlistSources = GetPlaylistItemsArray(isPlaylistOnEndEvent ? getEndPlaylist() : playlist);
                if (streamInfo == null)
                {
                    var playlistIndex = playlist.Randomize ? new Random().Next(0, playlistSources.Length) : 0;
                    nextSourceName = playlistSources[playlistIndex];
                }
                else
                {
                    var currentlyPlayingIndex = Array.FindIndex(playlistSources, p => p == streamInfo.Playlist_CurrentlyPlaying);
                    var hasPlaylistFinished = currentlyPlayingIndex + 1 == playlistSources.Length;

                    if (!isPlaylistOnEndEvent
                        && !playlist.Randomize
                        && hasPlaylistFinished
                        && !string.IsNullOrEmpty(playlist.PlayOnEnd))
                    {
                        isPlaylistOnEndEvent = true;
                        playlistSources = GetPlaylistItemsArray(getEndPlaylist());
                    }

                    if (playlist.Randomize)
                    {
                        nextSourceName = playlistSources[new Random().Next(0, playlistSources.Length)];
                    }
                    else if (currentlyPlayingIndex == -1 || hasPlaylistFinished)
                    {
                        nextSourceName = playlistSources[0];
                    }
                    else
                    {
                        nextSourceName = playlistSources[currentlyPlayingIndex + 1];
                    }
                }

                var nextSource = streams.FirstOrDefault(stream => stream.Name == nextSourceName);
                if (nextSource != null) return (nextSource, isPlaylistOnEndEvent);

                var presetStream = streams.First(stream => stream.Name == playlist.PlaylistPreset).Clone();
                presetStream.IngressUri = nextSourceName;
                presetStream.Name = nextSourceName;
                return (presetStream, isPlaylistOnEndEvent);
            }
            catch (Exception ex)
            {
                MediaServerLog($"Error on playlist [{playlist.Name}:{nextSourceName}] ({playlist.IngressUri}): {ex.Message}");
                // Return a placeholder object which will immediatly crash so the playlist can continue cycling items
                return (new MediaServerStream
                {
                    IngressUri = string.Empty,
                    IsEnabled = true,
                    IsPlaylist = false,
                    ExitOnFail = false,
                    Name = nextSourceName,
                    VideoEncodingPreset = string.Empty,
                    VideoStreamIndex = 0,
                }, isPlaylistOnEndEvent);
            }
        }

        private string[] GetPlaylistItemsArray(MediaServerStream playlist) => playlist.IngressUri.Split(",")
                                                 .Select(source => source.Trim())
                                                 .ToArray();

        private void CalculateDownloadPercentage(StreamInfo streamInfo, string logContent)
        {
            try
            {
                var percentage = int.Parse(logContent.Substring(logContent.LastIndexOf('%') - 3, 3).Trim());
                streamInfo.Stream_IsDownloading = Constants.DOWNLOADING_STATUS_FORMAT(percentage);
            }
            catch (Exception) { }
        }

        private void CalculateCPUUsage(StreamInfo streamInfo)
        {
            try
            {
                if (streamInfo.ProcessorUsage != null)
                {
                    var currentCpu = streamInfo.Process.TotalProcessorTime;
                    var curTime = DateTime.UtcNow;

                    double cpuUsedMs = (currentCpu - streamInfo.ProcessorUsage.Value.CpuTime).TotalMilliseconds;
                    double totalMsPassed = (curTime - streamInfo.ProcessorUsage.Value.Time).TotalMilliseconds;

                    double cpuUsageTotal = cpuUsedMs / (Environment.ProcessorCount * totalMsPassed) * 100;

                    streamInfo.ProcessorUsageComputed = $"CPU: {cpuUsageTotal:F2}%";
                }
                streamInfo.ProcessorUsage = (streamInfo.Process.TotalProcessorTime, DateTime.UtcNow);
            }
            catch (Exception)
            {
                MediaServerLog($"Error logging CPU time for {streamInfo.Stream.Name}");
            }
        }

        private async Task<int> GetStreamBitrate(string streamName)
        {
            try
            {
                var dir = GetStreamDirectory(streamName);
                var playlist = Directory.GetFiles(dir, "*.m3u8", SearchOption.TopDirectoryOnly).FirstOrDefault();
                if (playlist == null) return 0;

                var lines = await File.ReadAllLinesAsync(playlist);
                var TARGET_DURATION = "#EXT-X-TARGETDURATION:";
                var tdLine = lines.First(l => l.StartsWith(TARGET_DURATION));
                var targetDuration = int.Parse(tdLine.Substring(TARGET_DURATION.Length));

                var tsFiles = Directory.GetFiles(dir, "*.ts", SearchOption.TopDirectoryOnly);
                if (tsFiles.Length == 0) return 0;

                long totalBytes = tsFiles.Sum(f => new FileInfo(f).Length);
                double totalSeconds = tsFiles.Length * targetDuration;
                double bitrateBps = totalBytes * 8 / totalSeconds;
                double bitrateKbps = bitrateBps / 1000;
                return (int)bitrateKbps;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private static void RemoveStaleViewers(StreamInfo process)
        {
            var now = DateTime.UtcNow;
            var toRemove = process.Viewers.Where(v => (now - v.Value).TotalSeconds > 15);

            foreach (var item in toRemove)
            {
                process.Viewers.TryRemove(item);
            }
        }

        public async Task MakeThumbnail(string streamName)
        {
            _processes.All.TryGetValue(streamName, out var streamInfo);
            if (streamInfo == null) return;

            var stream = streamInfo.Stream;
            var now = DateTime.UtcNow;

            var lastScreenshotTime = streamInfo.LastScreenshot;
            if (lastScreenshotTime != null && (now - lastScreenshotTime).Value.TotalSeconds < 60) return;

            string? screenshotCommand = BuildScreenshotCommand(stream.Name);
            if (screenshotCommand == null) return;

            try
            {
                var captured = await ProcessLauncher.LaunchProcess(FFMPEGProcess, screenshotCommand, "Success", false, 1);
                if (captured == "Success")
                {
                    streamInfo.LastScreenshot = now;
                    MediaServerLog($"Captured snapshot for {stream.Name}");
                }
                else
                {
                    MediaServerLog($"Could not capture snapshot for {stream.Name} (ffmpeg fail)");
                }
            }
            catch (Exception ex)
            {
                MediaServerLog($"Could not capture snapshot for {stream.Name}. {ex.Message}");
            }
        }
        #endregion

        #region Process management
        private static Process[] GetActiveProcesses(string processName) => Process.GetProcessesByName(processName);

        public Process[] GetActiveFFMPEGProcesses() => GetActiveProcesses(FFMPEGProcess);

        public Process[] GetActiveDownloads() => GetActiveProcesses(WGETProcess);

        private void KillAllProcesses()
        {
            Process[] processes = [.. GetActiveFFMPEGProcesses(), .. GetActiveDownloads()];
            foreach (var process in processes) process.Kill(true);
            CleanStreamDirectory(CleanRoot: true);
        }

        public void CleanExistingVotes(string streamName)
        {
            var connectionsWithVotes = _activeConnections.All.Where(ac => ac.Value.VoteSkip == streamName
                                                                          || ac.Value.VoteKeep == streamName
                                                                          || ac.Value.MasterSkipConfirmed);
            foreach (var connectionWithVote in connectionsWithVotes)
            {
                connectionWithVote.Value.VoteSkip = null;
                connectionWithVote.Value.VoteKeep = null;
                connectionWithVote.Value.MasterSkipConfirmed = false;
            }
        }
        #endregion

        #region Directory
        private static string GetWebStreamPath(string stream) => $"/api/mediaserver/{StreamsPath}/{stream}/index.m3u8";

        private static string GetBaseDirectory() =>
            Path.Combine(Directory.GetCurrentDirectory(), StreamsPath);

        public string GetStreamDirectory(string Name) =>
            Path.Combine(GetBaseDirectory(), Name.ToLower());

        private void CleanStreamDirectory(string Name = "", bool CleanRoot = false)
        {
            try
            {
                var dir = CleanRoot ? GetBaseDirectory() : GetStreamDirectory(Name);
                Directory.Delete(dir, true);
            }
            catch (Exception) { }
        }
        #endregion

        #region Command builders
        private string BuildProbeCommand(string? Headers, string URL, bool ForceHLS)
        {
            var command = $"-v quiet -print_format json -show_format -show_streams";

            if (!string.IsNullOrEmpty(Headers)) command += $" -headers \"{Headers}\"";
            if (ForceHLS) command += " -f hls";
            command += $" -i \"{URL.Trim()}\"";

            return command;
        }

        public string? BuildScreenshotCommand(string streamName)
        {
            var streamDir = GetStreamDirectory(streamName);
            var playlist = Path.Combine(streamDir, "index.m3u8");
            if (!File.Exists(playlist)) return null;
            var command = $" -y -i \"{playlist}\" -frames:v 1 -q:v 2 \"{Path.Combine(streamDir, "index.jpg")}\"";
            return command;
        }

        private string BuildDownloadCommand(string path, string fileUrl) =>
             $"wget -O {path} \"{fileUrl}\"";

        private StreamInfo BuildStreamCommand(MediaServerStream stream, MediaServerStream? playlist = null, bool isPlaylistOnEndEvent = false)
        {
            var audioIndexSource = stream.DownloadBeforePlay || string.IsNullOrEmpty(stream.AudioCustomSource) ? 0 : 1;
            var command = $"-loglevel info -y {(stream.ExitOnFail ? "-xerror " : "")}-fflags +genpts -thread_queue_size 512";
            var shouldSeek = stream.StartAt != null && stream.StartAt.Value.ToString() != "00:00:00" ? $"-ss {stream.StartAt.Value} " : string.Empty;
            var streamName = playlist != null ? playlist.Name : stream.Name;
            var dirInfo = Directory.CreateDirectory(GetStreamDirectory(streamName));
            var ingressUri = stream.DownloadBeforePlay ? Path.Combine(dirInfo.FullName, "downloadedMedia") : stream.IngressUri;

            if (stream.CustomHeaders != "\r\n") command += $" -headers \"{stream.CustomHeaders}\"";
            if (stream.VideoStreamProbeForceHLS) command += $" -f hls";

            command += $" -re -rw_timeout 5000000 {shouldSeek}-i \"{ingressUri}\"{(!string.IsNullOrEmpty(shouldSeek) ? " -copyts" : "")}";

            var isPassthrough = stream.VideoEncodingPreset == "PASSTHROUGH";
            var hasWatermark = !isPassthrough && !string.IsNullOrEmpty(stream.Watermark);
            var hasSubtitles = !isPassthrough && (!string.IsNullOrEmpty(stream.Subtitles) || stream.SubtitleStreamIndex != null);
            var hasStats = !isPassthrough && stream.ShowStats;

            if (hasWatermark)
            {
                command += $" -i \"{stream.Watermark}\"";
                if (audioIndexSource > 0) audioIndexSource++;
            }

            if (audioIndexSource > 0)
            {
                if (stream.CustomAudioHeaders != "\r\n") command += $" -headers \"{stream.CustomAudioHeaders}\"";
                if (stream.AudioCustomSourceProbeForceHLS) command += $" -f hls";

                command += $" -fflags +genpts -thread_queue_size 512 -re -rw_timeout 5000000 -i \"{stream.AudioCustomSource}\"";
            }

            var videoMap = $"0:{stream.VideoStreamIndex}";

            if (hasWatermark || hasSubtitles || hasStats)
            {
                var subs = string.Empty;
                if (hasSubtitles)
                {
                    string subtitleSource, subtitleIndex = subs;
                    if (!string.IsNullOrEmpty(stream.Subtitles))
                    {
                        subtitleSource = stream.Subtitles;
                    }
                    else
                    {
                        subtitleSource = ingressUri;
                        subtitleIndex = $":si={stream.SubtitleStreamIndex}";
                    }

                    subs = $"subtitles='{subtitleSource.Replace(@"\", "/").Replace(":", @"\:")}'{subtitleIndex}";
                }

                var drawText = string.Empty;
                if (hasStats)
                {
                    var durationFile = Path.Combine(dirInfo.FullName, "totalDuration.txt");
                    File.WriteAllText(durationFile, string.Empty);

                    drawText = hasSubtitles ? "," : "";

                    var filename = _mediaServerStreamRepository.GetFilenameFromUrlQueryParams(stream.IngressUri, null);
                    var currentTimeHeightOffset = 10;
                    if (filename != string.Empty)
                    {
                        drawText += $@"drawtext=text='{EscapeFFMPEGDrawtext(filename)}':fontcolor=white:fontsize=24:box=1:boxcolor=black@0.5:boxborderw=6:x=17:y=10,";
                        currentTimeHeightOffset += 35;
                    }

                    var escDurationFile = durationFile!.Replace(@"\", "/").Replace(":", @"\:");
                    drawText += $@"drawtext=textfile='{escDurationFile}':reload=1:fontcolor=white:fontsize=20:box=1:boxcolor=black@0.5:boxborderw=6:x=17:y={currentTimeHeightOffset}";
                }

                command += $" -filter_complex ";
                if (hasWatermark && (hasSubtitles || hasStats))
                {
                    command += $"\"[{videoMap}][1:v]overlay=W-w-10:10[vw];[vw]{subs}{drawText}[v]\"";
                }
                else
                {
                    if (hasWatermark) command += $"\"[{videoMap}][1:v]overlay=W-w-10:10[v]\"";
                    if (hasSubtitles || hasStats) command += $"\"[{videoMap}]{subs}{drawText}[v]\"";
                }

                command += " -map \"[v]\"";
            }
            else command += $" -map {videoMap}";

            if (isPassthrough) command += " -codec:v copy";
            else
            {
                var bitrate = stream.VideoTranscodingBitrate;
                var keyInt = stream.VideoTranscodingFramerate * 6;
                command += $" -codec:v libx264 -preset:v {stream.VideoTranscodingPreset} -b:v {bitrate}k -maxrate:v {bitrate}k -bufsize:v {bitrate}k -r {stream.VideoTranscodingFramerate} -sc_threshold 0 -pix_fmt yuv420p -g {keyInt} -keyint_min {keyInt} -fps_mode auto -tune:v zerolatency";
            }

            if (stream.AudioStreamIndex != null)
            {
                command += $" -map {audioIndexSource}:{stream.AudioStreamIndex}";
                if (stream.AudioEncodingPreset == "PASSTHROUGH") command += $" -codec:a copy";
                else
                {
                    var loudNorm = stream.AudioTranscodingLoudnessNormalization ? ",loudnorm" : string.Empty;
                    var volume = stream.AudioTranscodingVolume != -1 ? $",volume=volume={stream.AudioTranscodingVolume}dB" : string.Empty;
                    command += $" -filter:a aresample=osr=44100:ochl=stereo{volume}{loudNorm} -codec:a aac -b:a {stream.AudioAACBitrate}k -shortest -bsf:a aac_adtstoasc";
                }
            }
            else command += " -an";

            command += $" -flags +low_delay -f hls -hls_time 6 -hls_list_size 6 -hls_flags delete_segments+append_list+program_date_time+temp_file -hls_delete_threshold 4 -hls_segment_filename \"{Path.Combine(dirInfo.FullName, "live_%03d.ts")}\" {Path.Combine(dirInfo.FullName, "index.m3u8")}";

            if (stream.DownloadBeforePlay)
            {
                command = $"{BuildDownloadCommand(ingressUri, stream.IngressUri)} && " +
                    $"echo {Constants.WGET_FINISHED_DOWNLOAD} && " +
                    $"{FFMPEGProcess} {command}";
            }

            return new StreamInfo
            {
                LaunchCommand = stream.DownloadBeforePlay ? command : $"{FFMPEGProcess} {command}",
                StreamPath = GetWebStreamPath(streamName),
                FullStreamPath = Path.Combine(dirInfo.FullName, "index.m3u8"),
                Stream = playlist ?? stream,
                Process = ProcessLauncher.MakeProcess(stream.DownloadBeforePlay ? ShellProcess : FFMPEGProcess,
                                                      command,
                                                      true,
                                                      stream.DownloadBeforePlay ? ShellCommandOption : null),
                StartTime = DateTime.UtcNow,
                Playlist_CurrentlyPlaying = stream.Name,
                Playlist_IsPlaylistOnEndEvent = isPlaylistOnEndEvent,
                Stream_IsDownloading = stream.DownloadBeforePlay ? Constants.DOWNLOADING_STATUS_FORMAT() : null,
                Stream_ShowStats = hasStats,
                Stream_IngressUri = stream.IngressUri,
            };
        }

        private static string EscapeFFMPEGDrawtext(string input) =>
            HttpUtility.UrlDecode(input.ToUpper())
            .Replace(":", " -")
            .Replace("'", "")
            .Replace("%", "");
        #endregion
    }
}
