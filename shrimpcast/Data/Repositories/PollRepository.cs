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

        public async Task<List<dynamic>> GetOptionVotes(int PollOptionId)
        {
            var votes = from pvotes in _context.PollVotes
                        join poptions in _context.PollOptions on pvotes.PollOptionId equals poptions.PollOptionId
                        where pvotes.PollOptionId == PollOptionId && poptions.IsActive
                        select new
                        {
                            pvotes.SessionId,
                            // Only used to determine if the user is connected or not
                            pvotes.RemoteAddress,
                            SessionName = (from sn in _context.SessionNames where sn.SessionId == pvotes.SessionId orderby sn.CreatedAt select sn.Name).Last(),
                        };
            var result = await votes.AsNoTracking().ToListAsync();
            return result.Cast<object>().ToList();
        }

        public async Task<List<PollOption>> GetOptions(int PollId)
        {
            var options = (from poptions in _context.PollOptions
                           where poptions.IsActive
                           select new PollOption
                           {
                               CreatedAt = poptions.CreatedAt,
                               Value = poptions.Value,
                               IsActive = poptions.IsActive,
                               PollId = poptions.PollId,
                               PollOptionId = poptions.PollOptionId,
                               SessionId = poptions.SessionId,
                               IsAuto = poptions.IsAuto,
                               VoteCount = (from pvotes in _context.PollVotes where pvotes.PollOptionId == poptions.PollOptionId select pvotes.PollVoteId).Count(),
                           });
            return await options.AsNoTracking().ToListAsync();
        }

        public async Task<Poll> GetExistingOrNew(bool SkipOptions)
        {
            var Poll = await _context.Polls.AsNoTracking().FirstOrDefaultAsync();
            if (Poll != null)
            {
                if (!SkipOptions)
                {
                    Poll.Options = await GetOptions(Poll.PollId);
                }
                return Poll;
            }

            Poll = new Poll
            {
                CreatedAt = DateTime.UtcNow,
            };
            await _context.AddAsync(Poll);
            await _context.SaveChangesAsync();
            return Poll;
        }


        public async Task<PollOption> AddOption(int SessionId, string Option)
        {
            var Poll = await GetExistingOrNew(true);
            var PollOption = new PollOption
            {
                CreatedAt = DateTime.UtcNow,
                Value = Option,
                PollId = Poll.PollId,
                IsActive = true,
                SessionId = SessionId,
                IsAuto = _configurationSingleton.Configuration.IsPollAutomaticMode,
            };

            var exists = await _context.PollOptions.FirstOrDefaultAsync(po => po.IsActive && po.Value == Option);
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
            var userVoted = await query.FirstOrDefaultAsync();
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
                var Poll = await GetExistingOrNew(true);
                var query = _context.PollOptions.Where(po => po.PollId == Poll.PollId && po.IsActive);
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
            var boundPollStream = _configurationSingleton.Configuration.PollAutomaticModeStream;
            var poll = await GetExistingOrNew(false);
            var autoOptions = poll.Options.Where(po => po.IsAuto);
            Dictionary<int, int> voteCountByOptionId = [];

            foreach (var option in autoOptions)
            {
                var voteDetail = await GetOptionVotes(option.PollOptionId);
                foreach (var vote in voteDetail)
                {
                    if (_activeConnections.All.Any(ac => ac.Value.Session.SessionId == vote.SessionId && ac.Value.QueryParams == boundPollStream))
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
            var amountUsersWatching = _activeConnections.All.Where(ac => ac.Value.QueryParams == boundPollStream && recentChatInteractions.Contains(ac.Value.Session.SessionId))
                                                            .DistinctBy(ac => ac.Value.RemoteAdress)
                                                            .Count();

            var leadingOption = voteCountByOptionId.Count > 0 ? voteCountByOptionId.MaxBy(kvp => kvp.Value) : new();
            var requiredVotes = Math.Ceiling((float)(75 * amountUsersWatching) / 100);

            if (requiredVotes < _configurationSingleton.Configuration.MinAutomaticModeVoteThreshold)
            {
                requiredVotes = _configurationSingleton.Configuration.MinAutomaticModeVoteThreshold;
            }

            return (leadingOption.Value >= requiredVotes, (
                    (leadingOption.Key, autoOptions.FirstOrDefault(o => o.PollOptionId == leadingOption.Key)?.Value ?? ""), 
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
            var configuration = _configurationSingleton.Configuration;
            var poll = await GetExistingOrNew(false);
            var votes = poll.Options.Select(option => new { pollOptionId = option.PollOptionId, count = option.VoteCount });
            await _hubContext.Clients.All.SendAsync("VoteUpdate", votes);
        }
    }
}

