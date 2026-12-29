using Hangfire;
using Hangfire.Storage;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using shrimpcast.Data.Repositories.Interfaces;
using shrimpcast.Entities;
using shrimpcast.Entities.DB;
using shrimpcast.Entities.DTO;
using shrimpcast.Helpers;
using shrimpcast.Hubs.Dictionaries;
using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using Message = shrimpcast.Entities.DB.Message;

namespace shrimpcast.Hubs
{
    public partial class SiteHub : Hub
    {
        private readonly IConfigurationRepository _configurationRepository;
        private readonly ISessionRepository _sessionRepository;
        private readonly IMessageRepository _messageRepository;
        private readonly IBanRepository _banRepository;
        private readonly IPollRepository _pollRepository;
        private readonly ITorExitNodeRepository _torExitNodeRepository;
        private readonly IVpnAddressRepository _vpnAddressRepository;
        private readonly IOBSCommandsRepository _obsCommandsRepository;
        private readonly IAutoModFilterRepository _autoModFilterRepository;
        private readonly INotificationRepository _notificationRepository;
        private readonly IEmoteRepository _emoteRepository;
        private readonly IBingoRepository _bingoRepository;
        private readonly IBTCServerRepository _btcServerRepository;
        private readonly IStripeRepository _stripeRepository;
        private readonly ISourceRepository _sourceRepository;
        private readonly IMediaServerStreamRepository _mediaServerStreamRepository;
        private readonly IFFMPEGRepository _ffmpegRepository;
        private readonly IRTMPEndpointRepository _rtmpEndpointRepository;
        private readonly IHubContext<SiteHub> _hubContext;
        private readonly ConfigurationSingleton _configurationSingleton;
        private readonly Connections<SiteHub> _activeConnections;
        private readonly Pings<SiteHub> _pings;
        private readonly BingoSuggestions<SiteHub> _bingoSuggestions;
        private readonly Processes<SiteHub> _processes;
        private readonly RateLimits<SiteHub> _rateLimits;
        private readonly ICachedRemoteMediaInfoRepository _cachedRemoteMediaInfoRepository;

        public SiteHub(IConfigurationRepository configurationRepository, ISessionRepository sessionRepository, IMessageRepository messageRepository, IBanRepository banRepository, IPollRepository pollRepository, ITorExitNodeRepository torExitNodeRepository, IHubContext<SiteHub> hubContext, ConfigurationSingleton configurationSingleton, Connections<SiteHub> activeConnections, Pings<SiteHub> pings, IOBSCommandsRepository obsCommandsRepository, IAutoModFilterRepository autoModFilterRepository, INotificationRepository notificationRepository, IEmoteRepository emoteRepository, IBingoRepository bingoRepository, IVpnAddressRepository vpnAddressRepository, BingoSuggestions<SiteHub> bingoSuggestions, IBTCServerRepository btcServerRepository, ISourceRepository sourceRepository, IStripeRepository stripeRepository, IMediaServerStreamRepository mediaServerStreamRepository, Processes<SiteHub> proccesses, IFFMPEGRepository ffmpegRepository, IRTMPEndpointRepository rtmpEndpointRepository, RateLimits<SiteHub> rateLimits, ICachedRemoteMediaInfoRepository cachedRemoteMediaInfoRepository)
        {
            _configurationRepository = configurationRepository;
            _sessionRepository = sessionRepository;
            _messageRepository = messageRepository;
            _banRepository = banRepository;
            _pollRepository = pollRepository;
            _torExitNodeRepository = torExitNodeRepository;
            _hubContext = hubContext;
            _configurationSingleton = configurationSingleton;
            _activeConnections = activeConnections;
            _pings = pings;
            _obsCommandsRepository = obsCommandsRepository;
            _autoModFilterRepository = autoModFilterRepository;
            _notificationRepository = notificationRepository;
            _emoteRepository = emoteRepository;
            _bingoRepository = bingoRepository;
            _vpnAddressRepository = vpnAddressRepository;
            _bingoSuggestions = bingoSuggestions;
            _btcServerRepository = btcServerRepository;
            _sourceRepository = sourceRepository;
            _stripeRepository = stripeRepository;
            _mediaServerStreamRepository = mediaServerStreamRepository;
            _processes = proccesses;
            _ffmpegRepository = ffmpegRepository;
            _rtmpEndpointRepository = rtmpEndpointRepository;
            _rateLimits = rateLimits;
            _cachedRemoteMediaInfoRepository = cachedRemoteMediaInfoRepository;
            EnsureInitialized();
        }

        private void EnsureInitialized()
        {
            if (Interlocked.CompareExchange(ref _configurationSingleton.AppInitialized, 1, 0) != 0) return;

            ScheduleBackgroundJobs();

            RecurringJob.AddOrUpdate("remove-stale-clients", () => RemoveStaleClients(Constants.FIREANDFORGET_TOKEN), Constants.SECONDS_TO_CRON(15));
            RecurringJob.AddOrUpdate("auto-poll-threshold-status", () => AutoPollThresholdStatus(Constants.FIREANDFORGET_TOKEN), Constants.SECONDS_TO_CRON(6));

            _ffmpegRepository.MediaServerLog($"Initialized hub jobs");
        }

        private Configuration Configuration => _configurationSingleton.Configuration;
        private ConcurrentDictionary<string, SignalRConnection> ActiveConnections => _activeConnections.All;
        private SignalRConnection GetCurrentConnection() => ActiveConnections.First(ac => ac.Key == Context.ConnectionId).Value;
        private IEnumerable<string> GetAdminSessions() => ActiveConnections.Where(ac => ac.Value.Session.IsAdmin).Select(ac => ac.Key);

        #region Connection
        public override async Task OnConnectedAsync()
        {
            var RemoteAddress = (Context.GetHttpContext()?.Connection.RemoteIpAddress?.ToString()) ?? throw new Exception("RemoteAddress can't be null.");
            var accessToken = (Context.GetHttpContext()?.Request.Query["accessToken"].ToString()) ?? throw new Exception("AccessToken can't be null.");
            var userAgent = Context.GetHttpContext()?.Request.Headers.UserAgent.ToString();
            var Session = await _sessionRepository.GetExistingAsync(accessToken, RemoteAddress);
            var isClosed = !(Session?.IsAdmin).GetValueOrDefault() && Configuration.OpenAt > DateTime.UtcNow;
            var underMaintenance = !(Session?.IsAdmin).GetValueOrDefault() && MaintenanceMode.IsUnderMaintenance();

            var reachedMaxUsers = Configuration.MaxConnectedUsers != 0 && ActiveConnections.Count >= Configuration.MaxConnectedUsers
                                  && !(Session?.IsAdmin).GetValueOrDefault() && !(Session?.IsMod).GetValueOrDefault() && !(Session?.IsGolden).GetValueOrDefault();

            var reachedMaxConnectionsPerAddress = !(Session?.IsAdmin).GetValueOrDefault() &&
                ActiveConnections.Where(ac => ac.Value.RemoteAdress == RemoteAddress || ac.Value.Session.SessionId == Session?.SessionId).Count()
                >= Configuration.MaxConnectionsPerIP;

            var mustPassTurnstail = await NeedsPassTurnstail(Session);

            if (Session == null || isClosed || reachedMaxUsers || reachedMaxConnectionsPerAddress || mustPassTurnstail || underMaintenance)
            {
                if (isClosed) await ForceDisconnect([Context.ConnectionId], Configuration.OpenAt);
                if (reachedMaxUsers) await ForceDisconnect([Context.ConnectionId], Constants.MAX_USERS_REACHED);
                if (reachedMaxConnectionsPerAddress) await ForceDisconnect([Context.ConnectionId], Constants.MAX_IP_USER_REACHED);
                if (mustPassTurnstail) await ForceDisconnect([Context.ConnectionId], Constants.TURNSTILE_REQUIRED);
                if (underMaintenance) await ForceDisconnect([Context.ConnectionId], Constants.UNDER_MAINTENANCE);
                Context.Abort();
                return;
            }

            ActiveConnections.TryAdd(Context.ConnectionId, new SignalRConnection()
            {
                RemoteAdress = RemoteAddress,
                Session = Session,
                ConnectedAt = DateTime.UtcNow,
                UserAgent = userAgent,
            });

            await AbortIfBanned();
            await TriggerUserCountChange(false, Session, null);
            await base.OnConnectedAsync();
        }

        public override async Task OnDisconnectedAsync(Exception? exception)
        {
            try
            {
                var SessionId = GetCurrentConnection().Session.SessionId;
                await DoDisconnectCleanup(Context.ConnectionId, SessionId);
                await base.OnDisconnectedAsync(exception);
            }
            catch (Exception) { } // Session already disconnected. OnDisconnected isn't 100% reliable and can sometimes be fired twice or not at all. This is a SignalR issue.
        }

        public async Task GetUserCount() => await TriggerUserCountChange(true, null, null);

        public async Task GetSourceViewerCount() => await TriggerSourceViewerCountChange(true);

        public async Task SetQueryParams([FromBody] string? source)
        {
            var Connection = GetCurrentConnection();
            source = source?.ToLower();

            if (Connection.QueryParams == source || (!string.IsNullOrEmpty(source)
                                                     && !await _sourceRepository.ExistsByName(source)))
            {
                return;
            }

            Connection.QueryParams = source;
            Connection.VoteSkip = null;
            Connection.VoteKeep = null;
            Connection.MasterSkipConfirmed = false;
            await TriggerSourceViewerCountChange(false);
        }
        #endregion

        #region Chat
        public async Task<string?> ChangeName([FromBody] string newName)
        {
            var CurrentConnection = GetCurrentConnection();
            var Session = CurrentConnection.Session;
            var RemoteAddress = CurrentConnection.RemoteAdress;

            newName = NormalizeString(newName);
            var notAllowedMessage = await IsChatActionAllowed(newName);
            if (notAllowedMessage != null)
            {
                await DispatchSystemMessage(notAllowedMessage);
                return null;
            }

            var currentName = await _sessionRepository.GetCurrentName(Session.SessionId);
            var isEmpty = string.IsNullOrEmpty(newName.Trim());
            if (newName.Trim() == currentName || isEmpty)
            {
                await DispatchSystemMessage(isEmpty ? "Your name can not be empty." : "You are already using that name.");
                return null;
            }

            var addedName = await _sessionRepository.ChangeName(Session.SessionId, newName);
            foreach (var connection in ActiveConnections.Where(ac => ac.Value.Session.SessionId == Session.SessionId))
            {
                connection.Value.Session.SessionNames.Add(addedName);
            }

            string Content = $"{currentName} changed his name to {newName}.",
                   MessageType = "NameChange";

            var addedMessage = await _messageRepository.Add(!Session.IsAdmin && !Session.IsGolden && !Session.IsMod, Session.SessionId, RemoteAddress, CurrentConnection.UserAgent, Content, MessageType);
            addedMessage.SentBy = newName;
            addedMessage.RemoteAddress = string.Empty;
            addedMessage.UserAgent = string.Empty;
            addedMessage.UserColorDisplay = string.Empty;
            await NotifyNewMessage(addedMessage);

            var nameChangePayload = new
            {
                addedMessage.SessionId,
                newName,
            };
            if (Configuration.ShowConnectedUsers) await Clients.All.SendAsync("NameChange", nameChangePayload);
            else await Clients.Clients(GetAdminSessions()).SendAsync("NameChange", nameChangePayload);

            var shouldBan = await _autoModFilterRepository.Contains(newName, true);
            if (shouldBan) BackgroundJob.Enqueue(() => PerformBackgroundBan(Content, addedMessage.SentBy, addedMessage.SessionId, Constants.FIREANDFORGET_TOKEN));
            return newName;
        }

        public async Task<int> NewMessage([FromBody] string message)
        {
            var CurrentConnection = GetCurrentConnection();
            var RemoteAddress = CurrentConnection.RemoteAdress;

            message = NormalizeString(message);
            var notAllowedMessage = await IsChatActionAllowed(message);
            if (notAllowedMessage != null)
            {
                await DispatchSystemMessage(notAllowedMessage);
                return -1;
            }

            message = message.Trim();
            if (string.IsNullOrEmpty(message))
            {
                await DispatchSystemMessage("Your message can not be empty.");
                return 0;
            }

            var postIsToken = await _sessionRepository.GetExistingByTokenAsync(message);
            if (postIsToken != null)
            {
                await DispatchSystemMessage("Your post contains a session token. Do not share it.");
                return -1;
            }

            if (await DispatchCommand(message, CurrentConnection)) return 1;

            var session = CurrentConnection.Session;
            var addedMessage = await _messageRepository.Add(!session.IsAdmin && !session.IsGolden && !session.IsMod,
                                                            session.SessionId, RemoteAddress,
                                                            CurrentConnection.UserAgent, message, "UserMessage",
                                                            CurrentConnection.QueryParams);
            addedMessage.SentBy = session.SessionNames.Last().Name;
            addedMessage.IsAdmin = session.IsAdmin;
            addedMessage.IsMod = session.IsMod;
            addedMessage.IsGolden = session.IsGolden;
            addedMessage.RemoteAddress = string.Empty;
            addedMessage.UserAgent = string.Empty;
            addedMessage.UserColorDisplay = session.UserColorDisplay;
            addedMessage.UserLabel = session.UserLabel;
            await NotifyNewMessage(addedMessage);
            await DispatchUserCommand(message, CurrentConnection, false);

            var shouldBan = await _autoModFilterRepository.Contains(addedMessage.Content, true);
            if (shouldBan) BackgroundJob.Enqueue(() => PerformBackgroundBan(addedMessage.Content, addedMessage.SentBy, addedMessage.SessionId, Constants.FIREANDFORGET_TOKEN));
            return 1;
        }

        public async Task<object> GetInformation([FromBody] int MessageId, [FromBody] int SessionId)
        {
            await AbortIfBanned();
            var messageInfo = MessageId != 0 ? await _messageRepository.GetById(MessageId) : null;
            var userInfo = await _sessionRepository.GetExistingByIdAsync(messageInfo != null ? messageInfo.SessionId : SessionId, false);
            var session = GetCurrentConnection().Session;
            var basicResponse = new
            {
                PreviousNames = userInfo.SessionNames.Select(sn => sn.Name),
                userInfo.CreatedAt,
                userInfo.IsAdmin,
                userInfo.IsMod,
            };

            if (!session.IsAdmin) return new { basicResponse };

            var IPs = await _sessionRepository.GetAllIPs(userInfo.SessionId);
            List<string>? activeSessions = [];

            if (messageInfo != null)
            {
                activeSessions = ActiveConnections.Where(ac => ac.Value.RemoteAdress == messageInfo.RemoteAddress)
                                                  .DistinctBy(ac => ac.Value.Session.SessionId)
                                                  .Select(ac => ac.Value.Session.SessionNames.Last().Name)
                                                  .ToList();
            }
            else
            {
                activeSessions = ActiveConnections.Where(ac => ac.Value.Session.SessionId == SessionId)
                                                  .Select(ac => $"{ac.Value.RemoteAdress}~{ac.Value.UserAgent}~{ac.Key}")
                                                  .ToList();
            }

            return new
            {
                basicResponse,
                IP = messageInfo?.RemoteAddress,
                UA = messageInfo?.UserAgent,
                IPs = IPs.Select(ip => ip.RemoteAddress),
                activeSessions,
                userInfo.MutedUntil,
                userInfo.IsMod,
                userInfo.IsVerified,
            };
        }

        public async Task<string?> ChangeColour([FromBody] int NameColourId)
        {
            var notAllowedMessage = await IsChatActionAllowed(string.Empty);
            if (notAllowedMessage != null)
            {
                await DispatchSystemMessage(notAllowedMessage);
                return null;
            }
            var SessionId = GetCurrentConnection().Session.SessionId;
            var result = await _sessionRepository.UpdateColour(SessionId, NameColourId);
            foreach (var connection in ActiveConnections.Where(ac => ac.Value.Session.SessionId == SessionId))
            {
                connection.Value.Session.UserColorDisplay = result;
            }

            await NotifyNewMessage(new Message
            {
                Content = result,
                CreatedAt = DateTime.UtcNow,
                MessageType = "UserColourChange",
                SessionId = SessionId,
                MessageId = new Random().Next()
            });
            return result;
        }

        public async Task<bool> RemoveMessage([FromBody] int MessageId)
        {
            await ShouldGrantAccess(true);
            var Session = GetCurrentConnection().Session;
            Message RemovedMessage;

            try
            {
                RemovedMessage = await _messageRepository.Remove(MessageId, Session.IsMod);
            }
            catch (Exception ex)
            {
                await DispatchSystemMessage(ex.Message);
                return true;
            }

            await NotifyNewMessage(new Message
            {
                Content = string.Empty,
                CreatedAt = DateTime.UtcNow,
                MessageType = "MessageRemoved",
                MessageId = MessageId,
                SessionId = 0,
            });

            if (Session.IsMod)
            {
                var removedSessionName = await _sessionRepository.GetCurrentName(RemovedMessage.SessionId);
                var logMessage = $"{Session.SessionNames.Last().Name} removed a post from {removedSessionName}";
                await LogModAction(logMessage, $"{logMessage} [{RemovedMessage.Content}]");
                var userConnections = ActiveConnections.Where(ac => ac.Value.Session.SessionId == RemovedMessage.SessionId).Select(ac => ac.Key);
                await DispatchSystemMessage($"{Session.SessionNames.Last().Name} removed one of your posts", true, false, userConnections);
            }

            return true;
        }
        #endregion

        #region Bans
        public async Task<bool> Ban([FromBody] int SessionId, [FromBody] bool IsSilent, [FromBody] bool SilentDelete)
        {
            await ShouldGrantAccess();
            return await PerformBan(SessionId, IsSilent, SilentDelete, GetCurrentConnection().Session.SessionId);
        }

        public async Task PerformBackgroundBan(string content, string sentBy, int SessionId, string VerificationToken)
        {
            if (VerificationToken != Constants.FIREANDFORGET_TOKEN) return;
            await Task.Delay(new Random().Next(Configuration.MinABTimeInMs, Configuration.MaxABTimeInMs));
            await PerformBan(SessionId, true, true, -1);
            var logMessage = $"[{sentBy}] has been banned by the auto-mod";
            await LogModAction(logMessage, $"{logMessage}: [{content}]");
        }

        public async Task<object> ListBans()
        {
            await ShouldGrantAccess();
            var bans = await _banRepository.GetAllBans();
            return new
            {
                totalBans = bans.Count,
                bans,
            };
        }

        public async Task<bool> Unban([FromBody] int banId)
        {
            await ShouldGrantAccess();
            return await _banRepository.Unban(banId);
        }
        #endregion

        #region Mutes
        public async Task<bool> Mute([FromBody] int SessionId, bool IsPermanent)
        {
            await ShouldGrantAccess(true);
            var session = GetCurrentConnection().Session;
            var mutedUntil = await _sessionRepository.Mute(SessionId, IsPermanent, session.SessionId);

            foreach (var connection in ActiveConnections.Where(ac => ac.Value.Session.SessionId == SessionId))
            {
                connection.Value.Session.MutedUntil = mutedUntil;
            }

            if (session.IsMod)
            {
                var mutedSessionName = await _sessionRepository.GetCurrentName(SessionId);
                var logMessage = $"{session.SessionNames.Last().Name} {(IsPermanent ? "permanently" : "temporarily")} muted {mutedSessionName}";
                await LogModAction(logMessage);
            }
            return true;
        }

        public async Task<object> ListActiveMutes()
        {
            await ShouldGrantAccess();
            var activeMutes = await _sessionRepository.ListActiveMutes();
            return new
            {
                totalMutes = activeMutes.Count,
                activeMutes,
            };
        }

        public async Task<bool> Unmute([FromBody] int SessionId)
        {
            await ShouldGrantAccess();
            var isUnmuted = await _sessionRepository.Unmute(SessionId);
            foreach (var connection in ActiveConnections.Where(ac => ac.Value.Session.SessionId == SessionId))
            {
                connection.Value.Session.MutedUntil = null;
            }
            return isUnmuted;
        }
        #endregion

        #region Moderators
        public async Task<bool> ToggleModStatus([FromBody] int SessionId, [FromBody] bool ShouldAdd)
        {
            await ShouldGrantAccess();
            var status = await _sessionRepository.ToggleModStatus(SessionId, ShouldAdd);
            var connections = ActiveConnections.Where(ac => ac.Value.Session.SessionId == SessionId);
            foreach (var connection in connections) connection.Value.Session.IsMod = ShouldAdd;
            await Clients.Clients(connections.Select(c => c.Key)).SendAsync("ModStatusUpdate", ShouldAdd);
            if (ShouldAdd) await DispatchSystemMessage("You are now a janny", true, false, connections.Select(c => c.Key));
            await Task.Delay(100);
            await NotifyNewMessage(new Message
            {
                Content = ShouldAdd ? "ModAdded" : "ModRemoved",
                CreatedAt = DateTime.UtcNow,
                MessageType = "UserColourChange",
                SessionId = SessionId,
                MessageId = new Random().Next()
            });
            return status;
        }

        public async Task<List<object>> ListMods()
        {
            await ShouldGrantAccess();
            return await _sessionRepository.ListMods();
        }

        public async Task<bool> ToggleVerifiedStatus([FromBody] int SessionId, [FromBody] bool ShouldVerify)
        {
            await ShouldGrantAccess();
            var status = await _sessionRepository.ToggleVerifiedStatus(SessionId, ShouldVerify);
            var connections = ActiveConnections.Where(ac => ac.Value.Session.SessionId == SessionId);
            foreach (var connection in connections) connection.Value.Session.IsVerified = ShouldVerify;
            return status;
        }
        #endregion

        #region AutoMod
        public async Task<bool> AddAutoModFilter([FromBody] int SessionId, [FromBody] int MessageId)
        {
            await ShouldGrantAccess();
            var Message = await _messageRepository.GetById(MessageId);
            await _autoModFilterRepository.Add(new AutoModFilter
            {
                Content = Message.Content,
                IgnoreCase = false,
                IgnoreDiacritic = false,
                AutoBan = true,
            });
            return await PerformBan(SessionId, true, true, GetCurrentConnection().Session.SessionId);
        }

        public async Task<AutoModFilter?> AddAutoModFilterWithText([FromBody] AutoModFilter filter)
        {
            await ShouldGrantAccess();
            filter.Content = filter.Content.Trim();
            if (string.IsNullOrEmpty(filter.Content) || filter.Content.Length < 2)
            {
                await DispatchSystemMessage("Content length must be at least 2.");
                return null;
            }
            return await _autoModFilterRepository.Add(filter);
        }

        public async Task<bool> RemoveAutoModFilter([FromBody] int AutoModFilterId)
        {
            await ShouldGrantAccess();
            return await _autoModFilterRepository.Remove(AutoModFilterId);
        }

        public async Task<bool> EditAutoModFilter([FromBody] AutoModFilter filter)
        {
            await ShouldGrantAccess();
            return await _autoModFilterRepository.Edit(filter);
        }

        public async Task<List<AutoModFilter>> GetAllAutoModFilters()
        {
            await ShouldGrantAccess();
            return await _autoModFilterRepository.GetAll();
        }
        #endregion

        #region Poll
        public async Task<int> AddPollOption([FromBody] string option)
        {
            var Connection = GetCurrentConnection();
            var Session = Connection.Session;
            if (await CanUsePoll(option) is var notAllowedMessage && notAllowedMessage != null)
            {
                await DispatchSystemMessage(notAllowedMessage);
                return 0;
            }

            var existingVote = Session.IsAdmin ? null : await _pollRepository.CanAddVote(Connection.RemoteAdress, Session.SessionId);
            if (existingVote != null)
            {
                await DispatchSystemMessage("You already voted on this poll.");
                return 0;
            }

            if (!Session.IsAdmin && !Configuration.AcceptNewOptions)
            {
                await DispatchSystemMessage("Currently not accepting new options.");
                return 0;
            }

            option = NormalizeString(option);
            if (string.IsNullOrEmpty(option))
            {
                await DispatchSystemMessage("Suggestion can not be empty.");
                return 0;
            }

            if (Configuration.IsPollAutomaticMode)
            {
                const string unresolvedMessage = "Error: could not find a suitable torrent release for your suggestion.";
                if (await _cachedRemoteMediaInfoRepository.GetByTMDBUrl(option) is var tmdbLink && tmdbLink.errorMessage != null)
                {
                    var isRemoteError = tmdbLink.errorMessage.StartsWith("[Remote]:");
                    if (isRemoteError) _ffmpegRepository.MediaServerLog($"Poll: {tmdbLink.errorMessage}");
                    await DispatchSystemMessage(isRemoteError ? unresolvedMessage : tmdbLink.errorMessage);
                    return 0;
                }

                if (tmdbLink.remoteMediaUrl == null)
                {
                    await DispatchSystemMessage(unresolvedMessage);
                    return 0;
                }

                option = $"{_mediaServerStreamRepository.GetFilenameFromUrlQueryParams(tmdbLink.remoteMediaUrl, null)}";
            }

            PollOption pollOption;

            try
            {
                pollOption = await _pollRepository.AddOption(Session.SessionId, option);
            }
            catch (InvalidDataException)
            {
                await DispatchSystemMessage("Suggestion already exists.");
                return 0;
            }

            await Clients.All.SendAsync("OptionAdded", pollOption);
            int result = 0;
            if (!Connection.Session.IsAdmin)
            {
                await Task.Delay(15);
                result = await VoteOption(pollOption.PollOptionId);
            }
            return result;
        }

        public async Task<bool> RemovePollOption([FromBody] int pollOptionId)
        {
            await ShouldGrantAccess();
            return await _pollRepository.RemoveAndNotify(pollOptionId);
        }

        public async Task<int> VoteOption([FromBody] int pollOptionId)
        {
            var Connection = GetCurrentConnection();
            var Session = Connection.Session;
            if (await CanUsePoll() is var notAllowedMessage && notAllowedMessage != null)
            {
                await DispatchSystemMessage(notAllowedMessage);
                return 0;
            }

            if (!Session.IsAdmin && !Configuration.AcceptNewVotes)
            {
                await DispatchSystemMessage("Currently not accepting new votes.");
                return 0;
            }

            if (!await _pollRepository.IsOptionEnabled(pollOptionId))
            {
                await DispatchSystemMessage("Option does not exist.");
                return 0;
            }

            var existingVote = await _pollRepository.CanAddVote(Connection.RemoteAdress, Session.SessionId);
            int? existingPollOptionId = existingVote?.PollOptionId;
            bool result;
            if (existingVote != null)
            {
                result = await _pollRepository.UpdateVote(existingVote.PollVoteId, pollOptionId, Session.SessionId, Connection.RemoteAdress);
            }
            else
            {
                result = await _pollRepository.AddVote(pollOptionId, Session.SessionId, Connection.RemoteAdress);
            }

            await _pollRepository.DispatchUpdatedVoteCount();
            return result ? existingPollOptionId == pollOptionId ? -1 : pollOptionId : 0;
        }

        public async Task<object> GetPollVotes([FromBody] int pollOptionId)
        {
            var Connection = GetCurrentConnection();
            var Session = Connection.Session;

            if (!Session.IsAdmin && !Configuration.ShowVotes)
            {
                await DispatchSystemMessage(Constants.UNAUTORHIZED_ACCESS);
                Constants.THROW_UNAUTHORIZED_ACCESS();
            }

            var votes = await _pollRepository.GetOptionVotes(pollOptionId);
            var activeConnectionsCount = votes.Where(v => ActiveConnections.Any(ac => ac.Value.Session.SessionId == v.SessionId
                                                                                   || ac.Value.RemoteAdress == v.RemoteAddress));
            return new
            {
                activeUsers = activeConnectionsCount.Count(),
                votes = votes.Select(vote => new
                {
                    vote.SessionId,
                    vote.SessionName,
                    connected = activeConnectionsCount.Any(v => v.SessionId == vote.SessionId),
                })
            };
        }
        #endregion

        #region Bingo
        public async Task<List<BingoOption>> GetAll() => await _bingoRepository.GetAllOptions();

        public async Task<BingoOption?> AddBingoOption([FromBody] string Content)
        {
            await ShouldGrantAccess();
            Content = Content.Trim();
            if (string.IsNullOrEmpty(Content))
            {
                await DispatchSystemMessage("Option content can not be empty.");
                return null;
            }

            var newOption = await _bingoRepository.AddOption(Content);
            await Clients.All.SendAsync("BingoOptionAdded", newOption);
            return newOption;
        }

        public async Task<bool> RemoveBingoOption([FromBody] int BingoOptionId)
        {
            await ShouldGrantAccess();
            await _bingoRepository.RemoveOption(BingoOptionId);
            await Clients.All.SendAsync("BingoOptionRemoved", BingoOptionId);
            return true;
        }

        public async Task<bool> ToggleBingoOptionStatus([FromBody] int BingoOptionId)
        {
            if (!Configuration.ShowBingo)
            {
                await DispatchSystemMessage("Bingo is currently disabled.");
                return false;
            }

            var existingOption = await _bingoRepository.ExistsById(BingoOptionId);
            if (existingOption == null)
            {
                await DispatchSystemMessage("This option has been removed.");
                return false;
            }

            var Connection = GetCurrentConnection();
            var Session = Connection.Session;
            if (!Session.IsMod && !Session.IsAdmin)
            {
                var bingoOptionVotesCount = GetBingoOptionVoteCount(existingOption.BingoOptionId);
                var autoMarkingThreshold = Configuration.AutoMarkingUserCountThreshold;
                var shouldPreAddVote = CanVote(Connection.RemoteAdress, existingOption.BingoOptionId) ? 1 : 0;
                var remainingVotes = Configuration.EnableAutoBingoMarking && autoMarkingThreshold > 1
                                     ? $" ({bingoOptionVotesCount + shouldPreAddVote}/{autoMarkingThreshold})"
                                     : string.Empty;

                if (existingOption.IsChecked ||
                   await NewMessage($"[BINGO]: I suggest marking [{existingOption.Content}]{remainingVotes}.") == -1) return true;
                var ShouldTriggerAutoMarking = ShouldTriggerBingoAutoMarking(Connection.RemoteAdress, existingOption.BingoOptionId);
                if (!ShouldTriggerAutoMarking) return true;
            }

            var isChecked = await _bingoRepository.ToggleOptionStatus(BingoOptionId);
            await Clients.All.SendAsync("BingoOptionStatusUpdate", new
            {
                BingoOptionId,
                isChecked,
            });
            if (isChecked) await DispatchSystemMessage($"[BINGO]: marked [{existingOption.Content}].", true, true);
            if (await _bingoRepository.IsBingo()) await DispatchSystemMessage($"BINGO!", true, true);
            return true;
        }

        public async Task<bool> ResetBingo()
        {
            await ShouldGrantAccess();
            var isReset = await _bingoRepository.ResetBingo();
            await Clients.All.SendAsync("BingoReset");
            return isReset;
        }
        #endregion

        #region Admin
        public async Task<bool> SaveConfig([FromBody] Configuration updatedConfiguration)
        {
            await ShouldGrantAccess();
            var (updated, updatedSources) = await _configurationRepository.SaveAsync(updatedConfiguration);
            _configurationSingleton.Configuration = updatedConfiguration;
            await _hubContext.Clients.All.SendAsync("ConfigUpdated", Configuration.ToPublicConfiguration());
            if (updatedSources) ScheduleBackgroundJobs();
            return updated;
        }

        private void ScheduleBackgroundJobs()
        {
            static string dateToCron(DateTime scheduledTime) => $"{scheduledTime.Minute} {scheduledTime.Hour} {scheduledTime.Day} {scheduledTime.Month} *";
            var UtcNow = DateTime.UtcNow;

            foreach (var source in _configurationSingleton.Configuration.Sources)
            {
                if (source.StartsAt > UtcNow)
                {
                    RecurringJob.AddOrUpdate(
                        $"{source.Name}-enable",
                        () => ChangeSourceStatusBackground(Constants.FIREANDFORGET_TOKEN, source.Name, true, source.ResetOnScheduledSwitch)
                        , dateToCron(source.StartsAt.Value));
                }
                else RecurringJob.RemoveIfExists($"{source.Name}-enable");

                if (source.EndsAt > UtcNow)
                {
                    RecurringJob.AddOrUpdate(
                        $"{source.Name}-disable",
                        () => ChangeSourceStatusBackground(Constants.FIREANDFORGET_TOKEN, source.Name, false, source.ResetOnScheduledSwitch),
                        dateToCron(source.EndsAt.Value));
                }
                else RecurringJob.RemoveIfExists($"{source.Name}-disable");
            }
        }

        public async Task ChangeSourceStatusBackground(string VerificationToken, string sourceName, bool status, bool resetOnScheduledSwitch)
        {
            if (VerificationToken != Constants.FIREANDFORGET_TOKEN) Constants.THROW_UNAUTHORIZED_ACCESS();
            var sourceUpdated = false;
            try
            {
                sourceUpdated = await _sourceRepository.ChangeSourceStatus(sourceName, status);
            }
            catch (Exception) { }

            if (sourceUpdated)
            {
                _configurationSingleton.Configuration.Sources = await _sourceRepository.GetAll();
                if (resetOnScheduledSwitch)
                {
                    var mediaServerStream = await _mediaServerStreamRepository.GetByName(sourceName.ToLower());
                    if (mediaServerStream != null)
                    {
                        if (status) await DispatchSystemMessage($"[SYSTEM] Executing scheduled switch for {mediaServerStream.Name}. Playback will automatically begin shortly.", true, true);
                        mediaServerStream.IsEnabled = status;
                        await _mediaServerStreamRepository.Edit(mediaServerStream);
                        _ffmpegRepository.StopStreamProcess(mediaServerStream.Name, "scheduled-job", true);
                    }
                }

                await _hubContext.Clients.All.SendAsync("ConfigUpdated", Configuration.ToPublicConfiguration());
            }

            await DispatchSystemMessage($"{(sourceUpdated ? "Executed" : "Could not execute")} scheduled job for [{sourceName}, {status}]", true, false, GetAdminSessions());
            RecurringJob.RemoveIfExists($"{sourceName}-{(status ? "enable" : "disable")}");
        }

        public async Task<object> GetScheduledJobs()
        {
            await ShouldGrantAccess();
            using var connection = JobStorage.Current.GetConnection();
            var recurringJobs = connection.GetRecurringJobs();
            return recurringJobs.Select((rj, i) => new
            {
                id = rj.Id,
                content = $"{i + 1}. Name: [{rj.Id}]. Executes on: [{rj.NextExecution} UTC].",
            });
        }

        public async Task<object> GetOrderedConfig()
        {
            await ShouldGrantAccess();
            return new
            {
                OrderedConfig = Configuration.BuildJSONConfiguration(),
                UnorderedConfig = Configuration,
                OpenKey = nameof(Configuration.OpenAt).ToLower(),
                TableKeys = new string[]
                {
                    nameof(Configuration.Sources).ToLower(),
                },
                ColorPickerKeys = new string[]
                {
                    nameof(Configuration.PalettePrimary).ToLower(),
                    nameof(Configuration.PaletteSecondary).ToLower()
                }
            };
        }

        public async Task<bool> RemoveEmote(int EmoteId)
        {
            await ShouldGrantAccess();
            var result = await _emoteRepository.Remove(EmoteId);
            await Clients.All.SendAsync("EmoteRemoved", EmoteId);
            return result;
        }

        public async Task<List<object>> ListActiveUsers()
        {
            if (!Configuration.ShowConnectedUsers) await ShouldGrantAccess();
            var users = ActiveConnections.OrderBy(ac => ac.Value.ConnectedAt).DistinctBy(ac => ac.Value.Session.SessionId).Select(ac => (object)new
            {
                ac.Value.Session.SessionId,
                ac.Value.Session.SessionNames.Last().Name,
            }).ToList();
            return users;
        }
        #endregion

        #region Push notifications
        public async Task<bool> SubscribeToPush([FromBody] string Endpoint, [FromBody] string P256, [FromBody] string Auth)
        {
            var result = await _notificationRepository.Add(GetCurrentConnection().Session.SessionId, Endpoint, P256, Auth);
            return result;
        }

        public async Task<string> DispatchPushNotifications()
        {
            await ShouldGrantAccess();
            var result = await _notificationRepository.SendAll();
            return result;
        }
        #endregion

        #region Ping
        public async Task Ping([FromBody] long Timestamp) => await Clients.Caller.SendAsync("Pong", Timestamp);

        public async Task ConfirmPingReception([FromBody] string PingId, [FromBody] bool ConfirmSeen)
        {
            if (_pings.All.TryGetValue(PingId, out var Ping) && ((!Ping.ConfirmedReception && !ConfirmSeen) || (!Ping.ConfirmedSeen && ConfirmSeen)))
            {
                var targets = ActiveConnections.Where(ac => ac.Value.Session.SessionId == Ping.SentBy)
                                               .Select(ac => ac.Key);

                await DispatchSystemMessage($"ID {Ping.Target}: ping {(ConfirmSeen ? "seen" : "received")}.", true, false, targets);
                if (ConfirmSeen) Ping.ConfirmedSeen = true;
                else Ping.ConfirmedReception = true;
            }
        }
        #endregion

        #region Golden pass
        public async Task<string> BeginPurchase(bool isCrypto, int amount)
        {
            if (amount < Configuration.GoldenPassValue) return $"Error: Minimum amount is ${Configuration.GoldenPassValue}";
            string? response;
            try
            {
                var session = GetCurrentConnection().Session;
                if (isCrypto)
                {
                    if (Configuration.EnableBTCServer)
                    {
                        response = await _btcServerRepository.GenerateInvoice(session.SessionNames.Last().Name, session.SessionId, amount);
                    }
                    else response = "Error: BTCServer is disabled.";
                }
                else
                {
                    if (Configuration.EnableStripe)
                    {
                        var host = Context.GetHttpContext()?.Request.Host.Value ?? string.Empty;
                        response = await _stripeRepository.GenerateInvoice(session.SessionNames.Last().Name, session.SessionId, host, amount);
                    }
                    else response = "Error: Stripe is disabled.";
                }
            }
            catch (Exception ex)
            {
                response = $"Error: {ex.Message}";
            }
            return response;
        }

        public async Task<List<InvoiceDTO>?> GetSessionInvoices()
        {
            var sessionId = GetCurrentConnection().Session.SessionId;
            List<Task<List<InvoiceDTO>?>> invoices = [];
            if (Configuration.EnableBTCServer) invoices.Add(_btcServerRepository.GetInvoices(sessionId));
            // Retrieving invoices from stripe currently not implemented because Stripe's list API is a mess
            // if (Configuration.EnableStripe) invoices.Add(_stripeRepository.GetInvoices(sessionId));
            var result = await Task.WhenAll(invoices);
            return result.SelectMany(task => task ?? []).ToList();
        }
        #endregion

        #region Media server
        public async Task<MediaServerStream?> AddMediaServerStream([FromBody] MediaServerStream MediaServerStream)
        {
            await ShouldGrantAccess();
            var added = await _mediaServerStreamRepository.Add(MediaServerStream);
            if (added == null) return null;
            return added;
        }

        public async Task<bool> RemoveMediaServerStream([FromBody] int MediaServerStreamId)
        {
            await ShouldGrantAccess();
            var removed = await _mediaServerStreamRepository.Remove(MediaServerStreamId);
            _ffmpegRepository.StopStreamProcess(removed, "removed", true);
            _processes.All.TryRemove(removed, out var _);
            return true;
        }

        public async Task<List<MediaServerStream>> GetAllMediaServerStreams(bool playlistsOnly)
        {
            await ShouldGrantAccess();
            return await _mediaServerStreamRepository.GetAll(playlistsOnly);
        }

        public async Task<RTMPEndpoint?> AddRTMPEndpoint([FromBody] RTMPEndpoint rtmpEndpoint)
        {
            await ShouldGrantAccess();
            return await _rtmpEndpointRepository.Add(rtmpEndpoint);
        }

        public async Task<bool> RemoveRTMPEndpoint([FromBody] int RTMPEndpointId)
        {
            await ShouldGrantAccess();
            return await _rtmpEndpointRepository.Remove(RTMPEndpointId);
        }

        public async Task<bool> EditRTMPEndpoint([FromBody] RTMPEndpoint RTMPEndpoint)
        {
            await ShouldGrantAccess();
            return await _rtmpEndpointRepository.Edit(RTMPEndpoint);
        }

        public async Task<List<RTMPEndpoint>> GetAllRTMPEndpoints()
        {
            await ShouldGrantAccess();
            return await _rtmpEndpointRepository.GetAll();
        }
        #endregion

        #region Private methods
        private async Task<bool> ShouldGrantAccess(bool modActionAllowed = false)
        {
            var session = GetCurrentConnection().Session;
            if (!session.IsAdmin && (!session.IsMod || !modActionAllowed))
            {
                await DispatchSystemMessage(Constants.UNAUTORHIZED_ACCESS);
                Constants.THROW_UNAUTHORIZED_ACCESS();
            }

            return true;
        }

        private async Task TriggerUserCountChange(bool SelfInvoked, Session? session, int? sessionId)
        {
            int byIp = ActiveConnections.DistinctBy(connection => connection.Value.RemoteAdress).Count();
            var obj = new
            {
                ByConnection = ActiveConnections.DistinctBy(connection => connection.Key).Count(),
                byIp,
            };

            if (SelfInvoked) await Clients.Caller.SendAsync("UserCountChange", obj);
            else
            {
                await _hubContext.Clients.All.SendAsync("UserCountChange", obj);
                // Session being different to null means it's a connected event
                if (session != null) await SendAdminUserStatusUpdate(session);
                else if (!ActiveConnections.Any(ac => ac.Value.Session.SessionId == sessionId))
                {
                    await SendAdminUserStatusUpdate(sessionId: sessionId);
                }
            }
        }

        private async Task TriggerSourceViewerCountChange(bool SelfInvoked)
        {
            if (!Configuration.ShowViewerCountPerStream) return;
            var values = Configuration.Sources.Where(source => source.IsEnabled)
                                               .Select(source => new
                                               {
                                                   name = source.Name,
                                                   count = ActiveConnections.Where(ac => ac.Value.QueryParams == source.Name)
                                                                            .DistinctBy(ac => ac.Value.RemoteAdress)
                                                                            .Count()
                                               });
            if (SelfInvoked) await Clients.Caller.SendAsync("SourceViewerCountChange", values);
            else await _hubContext.Clients.All.SendAsync("SourceViewerCountChange", values);
        }


        private async Task SendAdminUserStatusUpdate(Session? session = null, int? sessionId = null)
        {
            var admins = GetAdminSessions();
            var eventType = session != null ? "UserConnected" : "UserDisconnected";
            object? value = session != null ? new
            {
                session.SessionId,
                session.SessionNames.Last().Name,
                session.IsAdmin,
            } : sessionId;

            if (Configuration.ShowConnectedUsers) await _hubContext.Clients.All.SendAsync(eventType, value);
            else await _hubContext.Clients.Clients(admins).SendAsync(eventType, value);
        }

        private async Task DoDisconnectCleanup(string ConnectionId, int SessionId)
        {
            ActiveConnections.TryRemove(ConnectionId, out _);
            await TriggerUserCountChange(false, null, SessionId);
            await TriggerSourceViewerCountChange(false);
        }

        private async Task<string?> IsChatActionAllowed(string Post)
        {
            await AbortIfBanned();
            var connection = GetCurrentConnection();
            if (connection.Session.IsAdmin) return null;
            if (!Configuration.ChatEnabled)
            {
                return "Chat is temporarily disabled.";
            }

            var containsProhibitedWords = await _autoModFilterRepository.Contains(Post, false);
            if (containsProhibitedWords)
            {
                return "Your post contains banned text. Please reformat.";
            }

            var IsMuted = await _sessionRepository.IsMuted(connection.RemoteAdress, connection.Session.SessionId);
            if (IsMuted != null)
            {
                return IsMuted;
            }

            if (connection.Session.IsGolden || connection.Session.IsMod) return null;

            if (Configuration.EnableVerifiedMode && !connection.Session.IsVerified)
            {
                return "Error: Chat is currently restricted to verified users only.";
            }

            var shouldEnforceCooldown = await _messageRepository.ShouldEnforceCooldown(connection.RemoteAdress);
            if (shouldEnforceCooldown != null)
            {
                return shouldEnforceCooldown;
            }

            if (connection.Session.IsVerified) return null;

            int requiredSessionTime = Configuration.RequiredTokenTimeInMinutes;
            var minutesDifference = DateTime.UtcNow.Subtract(connection.Session.CreatedAt).TotalMinutes;
            if (minutesDifference < requiredSessionTime)
            {
                var diff = Math.Ceiling(requiredSessionTime - minutesDifference);
                return $"You account is too new to post. You need to wait {diff} more {(diff == 1 ? "minute" : "minutes")}.";
            }

            if (Configuration.ChatBlockTORConnections && await _torExitNodeRepository.IsTorExitNode(connection.RemoteAdress))
            {
                return $"Error: {Constants.TOR_DISABLED_MESSAGE}";
            }

            if (Configuration.ChatBlockVPNConnections && await _vpnAddressRepository.IsVpnAddress(connection.RemoteAdress))
            {
                return $"Error: {Constants.VPN_DISABLED_MESSAGE}";
            }

            var linkMatches = URLRegex().Matches(Post.ToLower()).Count;
            if (linkMatches == 0) return null;

            int requiredSessionTimeForLinks = Configuration.RequiredTimeToPostLinksMinutes;
            if (minutesDifference < requiredSessionTimeForLinks)
            {
                var diff = Math.Ceiling(requiredSessionTimeForLinks - minutesDifference);
                return $"You account is too new to post links. You need to wait {diff} more {(diff == 1 ? "minute" : "minutes")}.";
            }

            if (requiredSessionTimeForLinks == -1)
            {
                return $"Posting links by unverified users is temporarily disabled.";
            }

            return null;
        }

        private async Task<string?> CanUsePoll(string? Post = null, bool SkipActionAllowedVerification = false)
        {
            var Connection = GetCurrentConnection();
            var Session = Connection.Session;
            if (Session.IsAdmin) return null;

            var notAllowedMessage = SkipActionAllowedVerification ? null : await IsChatActionAllowed(Post ?? string.Empty);
            if (notAllowedMessage != null) return notAllowedMessage;

            var MinCount = Configuration.MinSentToParticipate;
            if (!await _messageRepository.HasEnoughCountBySessionId(Session.SessionId, MinCount))
            {
                return $"You need to have sent at least {MinCount} messages in total to use this feature.";
            }

            return null;
        }

        private int GetBingoOptionVoteCount(int BingoSuggestionId)
        {
            var suggestions = _bingoSuggestions.All;
            var utcNow = DateTime.UtcNow;
            var keysToRemove = suggestions.Where(suggestion => (utcNow - suggestion.Value.Timestamp).TotalSeconds >= Configuration.AutoMarkingSecondsThreshold)
                              .Select(suggestion => suggestion.Key);

            foreach (var key in keysToRemove) suggestions.TryRemove(key, out _);

            return _bingoSuggestions.All.Where(suggestion => suggestion.Value.BingoSuggestionId == BingoSuggestionId)
                                        .DistinctBy(suggestion => suggestion.Value.RemoteAddress).Count();
        }

        private bool CanVote(string RemoteAddress, int BingoSuggestionId) =>
            !_bingoSuggestions.All.Any(bS => bS.Value.RemoteAddress == RemoteAddress && bS.Value.BingoSuggestionId == BingoSuggestionId);

        private bool ShouldTriggerBingoAutoMarking(string RemoteAddress, int BingoSuggestionId)
        {
            if (!Configuration.EnableAutoBingoMarking) return false;
            if (CanVote(RemoteAddress, BingoSuggestionId))
            {
                _bingoSuggestions.All.TryAdd(Guid.NewGuid().ToString(), new BingoSuggestion
                {
                    BingoSuggestionId = BingoSuggestionId,
                    RemoteAddress = RemoteAddress,
                    Timestamp = DateTime.UtcNow
                });
            }

            return GetBingoOptionVoteCount(BingoSuggestionId) >= Configuration.AutoMarkingUserCountThreshold;
        }

        private async Task NotifyNewMessage(Message message) =>
            await _hubContext.Clients.All.SendAsync("ChatMessage", message);

        private async Task DispatchSystemMessage(string Message, bool useCallers = false, bool useAll = false, IEnumerable<string>? Callers = null)
        {
            var obj = new Message
            {
                Content = Message,
                CreatedAt = DateTime.UtcNow,
                MessageType = "SystemMessage",
                MessageId = new Random().Next(),
                SessionId = 0,
                UserColorDisplay = null,
            };

            var Action = "ChatMessage";
            if (!useCallers) await Clients.Caller.SendAsync(Action, obj);
            else if (useAll) await _hubContext.Clients.All.SendAsync(Action, obj);
            else if (Callers != null) await _hubContext.Clients.Clients(Callers).SendAsync(Action, obj);
        }

        private async Task<bool> PerformBan(int SessionId, bool IsSilent, bool SilentDelete, int bannedBy)
        {
            var result = await _banRepository.Ban(SessionId, bannedBy);
            if (result == null) return false;
            var connectionsToRemove = ActiveConnections.Where(ac => result.SessionIPs.Any(SessionIP => SessionIP.RemoteAddress == ac.Value.RemoteAdress) && !ac.Value.Session.IsAdmin)
                                                       .Select(ac => ac.Key);
            await ForceDisconnect(connectionsToRemove, "You have been banned.");
            if (!IsSilent || (IsSilent && SilentDelete))
            {
                await NotifyNewMessage(new Message
                {
                    Content = SilentDelete ? "" : $"{result.SessionNames.Last().Name} has been removed from chat",
                    CreatedAt = DateTime.UtcNow,
                    MessageType = "UserBanned",
                    SessionId = SessionId,
                    MessageId = new Random().Next()
                });
            }
            return true;
        }

        private async Task AbortIfBanned()
        {
            var Connection = GetCurrentConnection();
            if (Connection.Session.IsAdmin) return;
            var IsVerified = Connection.Session.IsVerified;
            var IsBanned = await _banRepository.IsBanned(Connection.RemoteAdress, Connection.Session.SessionId);
            var triggeredVPNVerification = false;
            if (!IsVerified && (Configuration.SiteBlockVPNConnections || Configuration.ChatBlockVPNConnections))
            {
                triggeredVPNVerification = await _vpnAddressRepository.IsVpnAddress(Connection.RemoteAdress);
            }
            var IsVpnAndBlocked = !IsVerified && Configuration.SiteBlockVPNConnections && triggeredVPNVerification;
            var IsTorAndBlocked = !IsVerified && Configuration.SiteBlockTORConnections && await _torExitNodeRepository.IsTorExitNode(Connection.RemoteAdress);
            var NeedsTurnstile = await NeedsPassTurnstail(Connection.Session);
            string? message = null;

            if (IsBanned) message = Constants.BANNED_MESSAGE;
            else if (IsVpnAndBlocked) message = Constants.VPN_DISABLED_MESSAGE;
            else if (IsTorAndBlocked) message = Constants.TOR_DISABLED_MESSAGE;
            else if (NeedsTurnstile) message = Constants.TURNSTILE_REQUIRED;

            if (message != null)
            {
                await ForceDisconnect([Context.ConnectionId], message);
                Context.Abort();
                throw new Exception(string.Format("Forced disconnect: {0}", message));
            }
        }

        private async Task ForceDisconnect(IEnumerable<string> connectionsToRemove, object Message) =>
            await _hubContext.Clients.Clients(connectionsToRemove).SendAsync("ForceDisconnect", Message);

        private async Task DispatchUserCommand(string message, SignalRConnection connection, bool validationStatus)
        {
            switch (message)
            {
                case Constants.VOTE_SKIP:
                    await VoteSkip(connection, validationStatus, false, false);
                    break;
                case Constants.REMOVE_VOTE_SKIP:
                    await RemoveVoteSkip(connection, validationStatus);
                    break;
                case Constants.VOTE_KEEP:
                    await VoteSkip(connection, validationStatus, false, true);
                    break;
                case string _message when (connection.Session.IsMod
                    || connection.Session.IsAdmin) && _message == Constants.MASTER_SKIP:
                    await VoteSkip(connection, validationStatus, true, false);
                    break;
                default:
                    break;
            }
        }

        private async Task<bool> DispatchCommand(string message, SignalRConnection connection)
        {
            await DispatchUserCommand(message, connection, true);
            if (!connection.Session.IsAdmin) return false;
            try
            {
                switch (message)
                {
                    case string _message when _message.StartsWith(Constants.PING_COMMAND):
                        await SendPing(message, connection);
                        return true;
                    case string _message when _message.StartsWith(Constants.PLAY_COMMAND):
                        await SendOBSCommand(message);
                        return true;
                    case string _message when _message.StartsWith(Constants.TRY_IP_SERVICE_COMMAND):
                        await TryIPService(connection.RemoteAdress, message);
                        return true;
                    case Constants.RESET_VPN_RECORDS:
                        await ResetVPNRecords();
                        return true;
                    case Constants.RESET_CACHED_MEDIA:
                        await ResetCachedMedia();
                        return true;
                    case string _message when _message.StartsWith(Constants.REDIRECT_SOURCE):
                        await RedirectFromSource(message);
                        return true;
                    case string _message when _message.StartsWith(Constants.RUN_COMMAND):
                        await RunCommand(_message);
                        return true;
                    case string _message when _message.StartsWith(Constants.SET_USER_LABEL):
                        await SetUserLabel(_message);
                        return true;
                    case string _message when _message.StartsWith(Constants.FETCH_IMAGE):
                        await FetchImage(_message);
                        return true;
                    default:
                        return false;
                }
            }
            catch (Exception ex)
            {
                await DispatchSystemMessage($"Could not dispatch command: {ex.Message}");
                return true;
            }
        }

        private async Task RaiseExceptionWithMessage(string Message)
        {
            await DispatchSystemMessage(Message);
            throw new Exception(Message);
        }

        private async Task VoteSkip(SignalRConnection connection, bool isValidationStage, bool isMasterSkip, bool isVoteKeep)
        {
            if (isValidationStage && !Configuration.EnableVoteSkip)
            {
                await RaiseExceptionWithMessage($"{Constants.VOTE_SKIP} is disabled for the moment");
            }

            var userWatching = connection.QueryParams;
            if (isValidationStage && userWatching == null)
            {
                await RaiseExceptionWithMessage("You need to be watching a channel in order to vote skip");
            }

            _processes.All.TryGetValue(userWatching!, out var streamInfo);
            if (isValidationStage && (streamInfo == null || !streamInfo.Stream.IsPlaylist))
            {
                await RaiseExceptionWithMessage("You can't vote skip this channel");
            }

            if (isValidationStage
                && await CanUsePoll(SkipActionAllowedVerification: true) is var notAllowedMessage
                && notAllowedMessage != null)
            {
                await RaiseExceptionWithMessage(notAllowedMessage);
            }

            var runningTimeInMinutes = (int)(DateTime.UtcNow - streamInfo!.StartTime).TotalMinutes;
            var VoteSkipMaxTimeMinutes = Configuration.VoteSkipMaxTimeMinutes;
            if (isValidationStage && !isMasterSkip && VoteSkipMaxTimeMinutes > 0 && runningTimeInMinutes >= VoteSkipMaxTimeMinutes)
            {
                await RaiseExceptionWithMessage($"Vote skipping is disabled after {Configuration.VoteSkipMaxTimeMinutes} minute" +
                    $"{(VoteSkipMaxTimeMinutes == 1 ? "" : "s")}");
            }

            if (isValidationStage
                && !isMasterSkip
                && _mediaServerStreamRepository.GetFilenameFromUrlQueryParams(streamInfo!.Stream_IngressUri,
                                                                              null,
                                                                              true) == Constants.VIP_MOVIE)
            {
                await RaiseExceptionWithMessage($"This media item can't be skipped.");
            }

            if (isValidationStage && isMasterSkip && !connection.Session.IsAdmin && VoteSkipMaxTimeMinutes == 0)
            {
                await RaiseExceptionWithMessage($"{Constants.MASTER_SKIP} is temporarily disabled");
            }

            if (isValidationStage && isMasterSkip && runningTimeInMinutes < 1)
            {
                await RaiseExceptionWithMessage($"Item has to run for a minute before it can be master skipped.");
            }

            if (isValidationStage && isMasterSkip && !connection.MasterSkipConfirmed)
            {
                connection.MasterSkipConfirmed = true;
                await RaiseExceptionWithMessage("Are you sure you want to skip this item? DO NOT abuse this feature. Send it again to confirm.");
            }

            if (isValidationStage && isVoteKeep && connection.VoteKeep == userWatching)
            {
                await RaiseExceptionWithMessage($"You already voted to keep this item.");
            }

            if (isValidationStage) return;

            var currentlyPlaying = _mediaServerStreamRepository.GetFilenameFromUrlQueryParams(streamInfo!.Stream_IngressUri, null);
            var playlistItem = currentlyPlaying != string.Empty ? $"[{currentlyPlaying.Trim()}]" : $"the current item in {userWatching}";
            var hasMasterSkipped = isMasterSkip && connection.MasterSkipConfirmed;
            var skipMessage = hasMasterSkipped ? $"{connection.Session.SessionNames.Last().Name} has master skipped {playlistItem}"
                                               : $"!voteskip achieved. Skipping {playlistItem}";

            if (isVoteKeep)
            {
                connection.VoteKeep = userWatching;
                connection.VoteSkip = null;
                var message = $"{connection.Session.SessionNames.Last().Name} has voted to keep {playlistItem}";
                await DispatchSystemMessage(message, true, true);
                return;
            }

            if (!hasMasterSkipped)
            {
                connection.VoteSkip = userWatching;
                connection.VoteKeep = null;
                var recentChatInteractions = await _messageRepository.GetRecentInteractionCount();

                var amountUsersWatching = ActiveConnections.Where(ac => ac.Value.QueryParams == userWatching
                                                                        && recentChatInteractions
                                                                        .Contains(ac.Value.Session.SessionId))
                                                           .DistinctBy(ac => ac.Value.RemoteAdress)
                                                           .Count();

                var amountVotes = ActiveConnections.Where(ac => ac.Value.VoteSkip == userWatching)
                                                   .DistinctBy(ac => ac.Value.RemoteAdress)
                                                   .Count();

                var amountForceKeep = ActiveConnections.Where(ac => ac.Value.VoteKeep == userWatching)
                                                       .DistinctBy(ac => ac.Value.RemoteAdress)
                                                       .Count();

                var requiredVotes = Math.Ceiling((float)(75 * amountUsersWatching) / 100);

                var voteKeepText = amountForceKeep > 0 ? $" ({amountForceKeep} keep{(amountForceKeep > 1 ? "s" : string.Empty)})" : string.Empty;
                var message = $"{connection.Session.SessionNames.Last().Name} has voted to skip {playlistItem} [{amountVotes - amountForceKeep}/{requiredVotes}]{voteKeepText}";
                await DispatchSystemMessage(message, true, true);
                if (amountVotes - amountForceKeep < requiredVotes) return;
            }

            await DispatchSystemMessage(skipMessage, true, true);
            _ffmpegRepository.CleanExistingVotes(userWatching!);
            _ffmpegRepository.StopStreamProcess(userWatching!,
                                                hasMasterSkipped ? $"master-skip (invoked by {connection.Session.SessionNames.Last().Name})" : "vote-skip",
                                                false);
        }

        private async Task RemoveVoteSkip(SignalRConnection connection, bool isValidationStage)
        {
            if (isValidationStage && !Configuration.EnableVoteSkip)
            {
                await RaiseExceptionWithMessage($"{Constants.REMOVE_VOTE_SKIP} is disabled for the moment");
            }

            if (isValidationStage && connection.VoteSkip == null)
            {
                await RaiseExceptionWithMessage($"You don't have an active vote");
            }

            if (isValidationStage) return;

            connection.VoteSkip = null;
            var message = $"{connection.Session.SessionNames.Last().Name} removed their !voteskip";
            await DispatchSystemMessage(message, true, true);
        }

        private async Task SendPing(string message, SignalRConnection connection)
        {
            var Matches = PingRegex().Matches(message);
            var ID = int.Parse(Matches[0].Groups[1].Value);
            var text = Matches[0].Groups[2].Value;

            var targets = ActiveConnections.Where(ac => ac.Value.Session.SessionId == ID).Select(ac => ac.Key);
            if (!targets.Any()) return;
            var pingId = Guid.NewGuid().ToString();
            await Clients.Clients(targets).SendAsync("Ping", new
            {
                text,
                PingId = pingId,
                connection.Session.SessionNames.Last().Name
            });

            _pings.All.TryAdd(pingId, new Ping
            {
                SentBy = connection.Session.SessionId,
                Target = ID,
            });
        }

        private async Task SendOBSCommand(string message)
        {
            var matches = OBSRegex().Matches(message);
            string? url = null;
            if (matches.Count != 0)
            {
                url = matches[0].Value.Trim();
                bool result = Uri.TryCreate(url, UriKind.Absolute, out var uriResult)
                    && (uriResult.Scheme == Uri.UriSchemeHttp || uriResult.Scheme == Uri.UriSchemeHttps);
                if (!result) throw new Exception("Invalid url.");
            }
            switch (message)
            {
                case string _message when _message.StartsWith(Constants.PLAY_MAIN_COMMAND):
                    await DispatchSystemMessage($"Executing {Constants.PLAY_MAIN_COMMAND} command...");
                    await _obsCommandsRepository.PlayMain(url);
                    await DispatchSystemMessage($"Successfully executed {Constants.PLAY_MAIN_COMMAND}.");
                    break;
                case string _message when _message.StartsWith(Constants.PLAY_KINO_COMMAND):
                    await DispatchSystemMessage($"Executing {Constants.PLAY_KINO_COMMAND} command...");
                    await _obsCommandsRepository.PlayKino(url);
                    await DispatchSystemMessage($"Successfully executed {Constants.PLAY_KINO_COMMAND}.");
                    break;
                case string _message when _message.StartsWith(Constants.PLAY_MUSIC_MAIN_MUTED):
                    await DispatchSystemMessage($"Executing {Constants.PLAY_MUSIC_MAIN_MUTED} command...");
                    await _obsCommandsRepository.PlayMusic(url);
                    await DispatchSystemMessage($"Successfully executed {Constants.PLAY_MUSIC_MAIN_MUTED}.");
                    break;
                default: throw new NotImplementedException();
            }
        }

        private async Task TryIPService(string RemoteAddress, string Message)
        {
            var matches = OBSRegex().Matches(Message);
            if (matches.Count != 0) RemoteAddress = matches[0].Value.Trim();
            await DispatchSystemMessage($"Executing {Constants.TRY_IP_SERVICE_COMMAND} command...");
            string? result;
            try
            {
                result = await _vpnAddressRepository.InvokeVerificationService(RemoteAddress);
                result = JToken.Parse(result).ToString(Formatting.Indented);
            }
            catch (Exception ex)
            {
                result = ex.Message;
            }
            await DispatchSystemMessage(result);
        }

        private async Task ResetVPNRecords()
        {
            await DispatchSystemMessage($"Executing {Constants.RESET_VPN_RECORDS} command...");
            try
            {
                var result = await _vpnAddressRepository.ResetRecords();
                await DispatchSystemMessage($"Removed {result} records");
            }
            catch (Exception ex)
            {
                await DispatchSystemMessage(ex.Message);
            }
        }

        private async Task ResetCachedMedia()
        {
            await DispatchSystemMessage($"Executing {Constants.RESET_CACHED_MEDIA} command...");
            try
            {
                var result = await _cachedRemoteMediaInfoRepository.ResetRecords();
                await DispatchSystemMessage($"Removed {result} records");
            }
            catch (Exception ex)
            {
                await DispatchSystemMessage(ex.Message);
            }
        }

        private async Task RedirectFromSource(string Message)
        {
            await DispatchSystemMessage($"Executing {Constants.REDIRECT_SOURCE} command...");
            try
            {
                var strings = Message.Split(" ");
                var from = strings[1].Trim().ToLower();
                var to = strings[2].Trim().ToLower();

                var isFromValid = await _sourceRepository.ExistsByName(from);
                var isToValid = await _sourceRepository.ExistsByName(to);
                if (!isFromValid || !isToValid)
                {
                    await DispatchSystemMessage($"One or more sources are invalid [{from}] [{to}]");
                    return;
                }

                await Clients.All.SendAsync("RedirectSource", new
                {
                    from,
                    to,
                });
                await DispatchSystemMessage($"Redirected users from {from} to {to}");
            }
            catch (Exception ex)
            {
                await DispatchSystemMessage(ex.Message);
            }
        }

        private async Task RunCommand(string CommandName)
        {
            string ProcessName, Arguments, SuccessMessage;

            switch (CommandName)
            {
                case Constants.DOCKER_RESTART:
                    ProcessName = "sudo";
                    Arguments = "systemctl restart docker";
                    SuccessMessage = "Docker restarted successfully";
                    break;
                case Constants.TRUNCATE_LOGS:
                    ProcessName = "sudo";
                    Arguments = "find /var/log -type f -exec truncate -s 0 {} +";
                    SuccessMessage = "Logs truncated successfully";
                    break;
                default: throw new NotImplementedException();
            }

            await DispatchSystemMessage($"Executing {CommandName} command...");
            try
            {
                await ProcessLauncher.LaunchProcess(ProcessName, Arguments);
                await DispatchSystemMessage(SuccessMessage);
            }
            catch (Exception ex)
            {
                await DispatchSystemMessage(ex.Message);
            }
        }

        private async Task SetUserLabel(string message)
        {
            await DispatchSystemMessage($"Executing {Constants.SET_USER_LABEL} command...");
            try
            {
                var Matches = PingRegex().Matches(message);
                var SessionId = int.Parse(Matches[0].Groups[1].Value);
                var Label = NormalizeString(Matches[0].Groups[2].Value);
                var UpdatedLabel = await _sessionRepository.SetUserLabel(Label, SessionId);

                var connections = ActiveConnections.Where(ac => ac.Value.Session.SessionId == SessionId);
                foreach (var connection in connections) connection.Value.Session.UserLabel = UpdatedLabel;

                await NotifyNewMessage(new Message
                {
                    Content = $"[UL]{UpdatedLabel}",
                    CreatedAt = DateTime.UtcNow,
                    MessageType = "UserColourChange",
                    SessionId = SessionId,
                    MessageId = new Random().Next()
                });

                await DispatchSystemMessage($"Successfully executed {Constants.SET_USER_LABEL}");
            }
            catch (Exception ex)
            {
                await DispatchSystemMessage(ex.Message);
            }
        }

        private async Task FetchImage(string message)
        {
            await DispatchSystemMessage($"Executing {Constants.FETCH_IMAGE} command...");
            try
            {
                var strings = message.Split(" ");
                using HttpClient client = new()
                {
                    MaxResponseContentBufferSize = 10_000_000,
                    Timeout = TimeSpan.FromSeconds(10)
                };
                client.DefaultRequestHeaders.Add("User-Agent", $"shrimpcast/{Constants.BACKEND_VERSION}");
                var downloadBytes = await client.GetByteArrayAsync(strings[2].Trim());

                var imageType = ImageDetection.GetImageFormat(downloadBytes).ToString().ToLower();
                var imageName = $"{strings[1].Trim()}.{imageType}".ToLower();
                using var ms = new MemoryStream(downloadBytes);
                var formFile = new FormFile(ms, 0, ms.Length, string.Empty, string.Empty)
                {
                    Headers = new HeaderDictionary(),
                    ContentType = $"image/{imageType}"
                };

                var imageExists = await _emoteRepository.Get(imageName);
                if (imageExists != null) await _emoteRepository.Remove(imageExists.EmoteId);
                dynamic upload = await _emoteRepository.Add(formFile, imageName, false);

                await DispatchSystemMessage($"Uploaded image: {upload.url}");
            }
            catch (Exception ex)
            {
                await DispatchSystemMessage(ex.Message);
            }
        }

        private async Task<bool> NeedsPassTurnstail(Session? session)
        {
            return Configuration.EnableTurnstileMode
                 && !Configuration.TurnstileManagedMode
                 && session != null
                 && !session.PassedTurnstile
                 && !session.IsVerified
                 && !session.IsMod
                 && !session.IsAdmin
                 && !session.IsGolden
                 && !await _messageRepository.HasEnoughCountBySessionId(session.SessionId, (int)Configuration.TurnstileSkipThreshold);
        }

        private string NormalizeString(string input) =>
            Configuration.StripNonASCIIChars
            ? ASCIIRegex().Replace(input.Trim().Normalize(NormalizationForm.FormKD).Normalize(NormalizationForm.FormC), "")
            : input.Trim();

        [DisableConcurrentExecution(timeoutInSeconds: 3)]
        public async Task RemoveStaleClients(string VerificationToken)
        {
            if (VerificationToken != Constants.FIREANDFORGET_TOKEN) return;

            try
            {
                _rateLimits.CleanupIfNeeded();
                await _hubContext.Clients.All.SendAsync("Heartbeat");

                var utcNow = DateTime.UtcNow;
                var toRemove = ActiveConnections.Where(ac => (utcNow - ac.Value.LastPing).TotalSeconds > 60);
                foreach (var toBeRemoved in toRemove)
                {
                    await DoDisconnectCleanup(toBeRemoved.Key, toBeRemoved.Value.Session.SessionId);
                    _ffmpegRepository.MediaServerLog($"Removed [{toBeRemoved.Key}::{toBeRemoved.Value.Session.SessionId}:{toBeRemoved.Value.Session.SessionNames.Last().Name}] due to inactivity.");
                }
            }
            catch (Exception ex)
            {
                _ffmpegRepository.MediaServerLog($"Job remove-stale-clients failed: {ex.Message}");
            }
        }

        [DisableConcurrentExecution(timeoutInSeconds: 3)]
        public async Task AutoPollThresholdStatus(string VerificationToken)
        {
            if (VerificationToken != Constants.FIREANDFORGET_TOKEN || !Configuration.IsPollAutomaticMode) return;

            try
            {
                var (MeetsThreshold, Detail) = await _pollRepository.GetAutoPollTopOption();
                await _hubContext.Clients.All.SendAsync("AutoPollThresholdStatus", new
                {
                    value = Detail.FormattedCount,
                    passes = MeetsThreshold,
                });
            }
            catch (Exception ex)
            {
                _ffmpegRepository.MediaServerLog($"Job auto-poll-threshold-status failed: {ex.Message}");
            }
        }

        private async Task LogModAction(string log, string? mediaServerLog = null)
        {
            await DispatchSystemMessage(log, true, false, GetAdminSessions());
            _ffmpegRepository.MediaServerLog(mediaServerLog ?? log);
        }

        [GeneratedRegex(@"(\d+) (.+)$")]
        private static partial Regex PingRegex();

        [GeneratedRegex(@"\s+(.+)$")]
        private static partial Regex OBSRegex();

        [GeneratedRegex("https?://\\S+")]
        private static partial Regex URLRegex();

        [GeneratedRegex(@"[^\x20-\x7F\u00C0-\u00FF\u0100-\u017F]+")]
        private static partial Regex ASCIIRegex();
        #endregion
    }
}
