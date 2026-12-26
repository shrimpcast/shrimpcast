using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using shrimpcast.Data.Context;
using shrimpcast.Data.Repositories.Interfaces;
using shrimpcast.Entities;
using shrimpcast.Entities.DB;
using shrimpcast.Hubs;
using shrimpcast.Hubs.Dictionaries;

namespace shrimpcast.Data.Repositories
{
    public class PollRepository(APPContext context, ConfigurationSingleton configurationSingleton, Connections<SiteHub> activeConnections, IMessageRepository messageRepository, IHubContext<SiteHub> hubContext) : IPollRepository
    {
        private readonly APPContext _context = context;
        private readonly Connections<SiteHub> _activeConnections = activeConnections;
        private readonly ConfigurationSingleton _configurationSingleton = configurationSingleton;
        private readonly IMessageRepository _messageRepository = messageRepository;
        private readonly IHubContext<SiteHub> _hubContext = hubContext;

        public async Task<List<PollOption>> GetOptions()
        {
            var options = from poptions in _context.PollOptions
                          where poptions.IsActive
                          select new PollOption
                          {
                              CreatedAt = poptions.CreatedAt,
                              Value = poptions.Value,
                              IsActive = poptions.IsActive,
                              PollOptionId = poptions.PollOptionId,
                              SessionId = poptions.SessionId,
                              IsAuto = poptions.IsAuto,
                              VoteCount = (from pvotes in _context.PollVotes where pvotes.PollOptionId == poptions.PollOptionId select pvotes.PollVoteId).Count(),
                          };
            return await options.AsNoTracking().ToListAsync();
        }

        public async Task<List<dynamic>> GetOptionVotes(int PollOptionId)
        {
            var votes = from pvotes in _context.PollVotes
                        join poptions in _context.PollOptions on pvotes.PollOptionId equals poptions.PollOptionId
                        where pvotes.PollOptionId == PollOptionId && poptions.IsActive
                        select new
                        {
                            pvotes.SessionId,
                            // RemoteAddress must always be removed before being sent to the response
                            // Only used to determine if the user is connected or not
                            pvotes.RemoteAddress,
                            SessionName = (from sn in _context.SessionNames where sn.SessionId == pvotes.SessionId orderby sn.CreatedAt select sn.Name).Last(),
                        };
            var result = await votes.AsNoTracking().ToListAsync();
            return result.Cast<object>().ToList();
        }

        public async Task<PollOption> AddOption(int SessionId, string Option)
        {
            var PollOption = new PollOption
            {
                CreatedAt = DateTime.UtcNow,
                Value = Option,
                IsActive = true,
                SessionId = SessionId,
                IsAuto = _configurationSingleton.Configuration.IsPollAutomaticMode,
            };

            var exists = await _context.PollOptions.AsNoTracking().FirstOrDefaultAsync(po => po.IsActive && po.Value == Option);
            if (exists != null) throw new InvalidDataException();

            await _context.AddAsync(PollOption);
            await _context.SaveChangesAsync();
            return PollOption;
        }

        public async Task<PollVote?> CanAddVote(string RemoteAddress, int SessionId)
        {
            var query = (from pvotes in _context.PollVotes
                         join poptions in _context.PollOptions on pvotes.PollOptionId equals poptions.PollOptionId
                         where poptions.IsActive && (pvotes.RemoteAddress == RemoteAddress || pvotes.SessionId == SessionId)
                         select pvotes).Take(1);
            var userVoted = await query.AsNoTracking().FirstOrDefaultAsync();
            return userVoted;
        }

        public async Task<bool> AddVote(int PollOptionId, int SessionId, string RemoteAddress)
        {
            var vote = new PollVote
            {
                CreatedAt = DateTime.UtcNow,
                PollOptionId = PollOptionId,
                SessionId = SessionId,
                RemoteAddress = RemoteAddress,
            };

            await _context.AddAsync(vote);
            var result = await _context.SaveChangesAsync();
            return result > 0 ? true : throw new Exception("Could not add record.");
        }

        public async Task<bool> UpdateVote(int PollVoteId, int PollOptionId, int SessionId, string RemoteAddress)
        {
            var vote = await _context.PollVotes.Where(pv => pv.PollVoteId == PollVoteId).FirstAsync();
            if (vote.PollOptionId == PollOptionId)
            {
                _context.PollVotes.Remove(vote);
            }
            else
            {
                vote.PollOptionId = PollOptionId;
            }

            var result = await _context.SaveChangesAsync();
            return result > 0;
        }

        private async Task<bool> RemovePollOption(int PollOptionId, bool RemoveAll)
        {
            var result = 0;
            if (!RemoveAll)
            {
                var pollOption = await _context.PollOptions.FirstAsync(po => po.PollOptionId == PollOptionId);
                pollOption.IsActive = false;
                result = await _context.SaveChangesAsync();
            }
            else
            {
                var query = _context.PollOptions.Where(po => po.IsActive);
                result = await query.ExecuteUpdateAsync(po => po.SetProperty(p => p.IsActive, p => false));
            }
            return result > 0 ? true : throw new Exception("Could not update record.");
        }

        public async Task<bool> IsOptionEnabled(int PollOptionId)
        {
            var option = await _context.PollOptions.AsNoTracking().FirstAsync(p => p.PollOptionId == PollOptionId);
            return option.IsActive;
        }

        public async Task<(bool MeetsThreshold, ((int PollOptionId, string OptionValue) PollOption, string FormattedCount) Detail)> GetAutoPollTopOption()
        {
            var config = _configurationSingleton.Configuration;
            var boundPollStream = config.PollAutomaticModeStream;
            var minRequiredVotes = config.MinAutomaticModeVoteThreshold;

            var pollOptions = (await GetOptions()).Where(po => po.IsAuto);
            Dictionary<int, int> voteCountByOptionId = [];

            foreach (var option in pollOptions)
            {
                var voteDetail = await GetOptionVotes(option.PollOptionId);
                foreach (var vote in voteDetail)
                {
                    if (_activeConnections.All.Any
                        (ac => (ac.Value.Session.SessionId == vote.SessionId
                                || ac.Value.RemoteAdress == vote.RemoteAddress)
                               && ac.Value.QueryParams == boundPollStream)
                       )
                    {
                        if (!voteCountByOptionId.TryGetValue(option.PollOptionId, out _))
                        {
                            voteCountByOptionId.TryAdd(option.PollOptionId, 1);
                        }
                        else
                        {
                            voteCountByOptionId[option.PollOptionId]++;
                        }
                    }
                }
            }

            var recentChatInteractions = await _messageRepository.GetRecentInteractionCount();
            var amountUsersWatching = _activeConnections.All.Where(ac => ac.Value.QueryParams == boundPollStream
                                                                         && recentChatInteractions
                                                                         .Contains(ac.Value.Session.SessionId))
                                                            .DistinctBy(ac => ac.Value.RemoteAdress)
                                                            .Count();

            var leadingOption = voteCountByOptionId.Count > 0 ? voteCountByOptionId.MaxBy(kvp => kvp.Value) : new();
            var requiredVotes = Math.Ceiling((float)(75 * amountUsersWatching) / 100);
            if (requiredVotes < minRequiredVotes) requiredVotes = minRequiredVotes;

            return (leadingOption.Value >= requiredVotes, (
                    (leadingOption.Key, pollOptions.FirstOrDefault(o => o.PollOptionId == leadingOption.Key)?.Value ?? ""),
                   $"[{leadingOption.Value}/{requiredVotes}]"));
        }

        public async Task<bool> RemoveAndNotify(int PollOptionId)
        {
            var optionRemoved = await RemovePollOption(PollOptionId, PollOptionId == 0);
            await _hubContext.Clients.All.SendAsync("OptionRemoved", PollOptionId);
            await DispatchUpdatedVoteCount();
            return optionRemoved;
        }

        public async Task DispatchUpdatedVoteCount()
        {
            var pollOptions = await GetOptions();
            var votes = pollOptions.Select(option => new { pollOptionId = option.PollOptionId, count = option.VoteCount });
            await _hubContext.Clients.All.SendAsync("VoteUpdate", votes);
        }

        public async Task NotifyThresholdMet(string MediaItemTitle) =>
           await _hubContext.Clients.All.SendAsync("ChatMessage", new Message
           {
               Content = $"{MediaItemTitle} has reached the poll threshold",
               CreatedAt = DateTime.UtcNow,
               MessageType = "SystemMessage",
               MessageId = new Random().Next(),
               SessionId = 0,
               UserColorDisplay = null,
           });
    }
}

