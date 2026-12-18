using shrimpcast.Entities.DB;
using System.Text.RegularExpressions;

namespace shrimpcast.Helpers
{
    public static partial class TMDBLink
    {
        public static (CachedRemoteMediaInfo? mediaInfo, string? errorMessage) Parse(string TMDBUrl)
        {
            try
            {
                return DoParse(TMDBUrl);
            }
            catch (Exception)
            {
                return (null, $"Error: unknown error occurred [{TMDBUrl}]");
            }
        }

        private static (CachedRemoteMediaInfo? mediaInfo, string? errorMessage) DoParse(string TMDBUrl)
        {
            TMDBUrl = TMDBUrl.Trim();
            if (string.IsNullOrWhiteSpace(TMDBUrl))
            {
                return (null, "Error: TMDBUrl can not be null or empty");
            }

            var match = TMDBRegex().Match(TMDBUrl);
            if (!match.Success)
            {
                return (null, $"Error: [{TMDBUrl}] is not a valid themoviedb.org media release url");
            }

            var isShow = match.Groups["type"].Value.Equals("tv", StringComparison.OrdinalIgnoreCase);
            var validSeason = int.TryParse(match.Groups["season"].Value, out int season);
            var validEpisode = int.TryParse(match.Groups["episode"].Value, out int episode);

            // Movies don't have seasons or episodes
            if (!isShow && (validSeason || validEpisode))
            {
                return (null, $"[Parse]: error: A movie can't have seasons or episodes.");
            }

            // Shows must have episode and season specified
            if (isShow && (!validSeason || !validEpisode))
            {
                return (null, $"[Parse]: error: A show must specify season and episode.");
            }

            return (new CachedRemoteMediaInfo
            {
                TMDBId = int.Parse(match.Groups["id"].Value),
                IsShowEpisode = isShow,
                SeasonNo = validSeason ? season : null,
                EpisodeNo = validEpisode ? episode : null,
                TMDBUrl = TMDBUrl,
            }, null);
        }

        [GeneratedRegex(@"^(?:https?://)?(?:www\.)?themoviedb\.org/(?<type>movie|tv)/(?<id>[0-9]{1,9})(?:-[^/?#]*)?(?:/season/(?<season>[0-9]{1,3})(?:/episode/(?<episode>[0-9]{1,4}))?)?(?:/[^?#]*)?(?:[?#].*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex TMDBRegex();
    }
}
