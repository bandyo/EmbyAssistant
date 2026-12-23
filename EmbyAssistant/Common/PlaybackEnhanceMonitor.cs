using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Querying;
using System;
using System.Linq;
using System.Threading;

namespace EmbyAssistant.Common
{
    /// <summary>
    /// Handles playback completion enhancements:
    /// 1) Automatically marks earlier episodes with partial watch progress as played when current episode finishes.
    /// 2) Optionally triggers alternate-version MediaInfo extraction when playback stops in exclusive mode.
    /// </summary>
    public class PlaybackEnhanceMonitor : IDisposable
    {
        private readonly ILogger _logger;
        private readonly ISessionManager _sessionManager;
        private readonly ILibraryManager _libraryManager;
        private readonly IUserManager _userManager;
        private readonly IUserDataManager _userDataManager;

        public PlaybackEnhanceMonitor(ISessionManager sessionManager, ILibraryManager libraryManager,
            IUserManager userManager, IUserDataManager userDataManager)
        {
            _logger = Plugin.Instance.Logger;
            _sessionManager = sessionManager;
            _libraryManager = libraryManager;
            _userManager = userManager;
            _userDataManager = userDataManager;

            _sessionManager.PlaybackStopped += OnPlaybackStopped;
        }

        private void OnPlaybackStopped(object sender, PlaybackStopEventArgs e)
        {
            try
            {
                var options = Plugin.Instance.GetPluginOptions();

                // 1) Auto-mark prior partially-watched episodes as played
                if (options.ExperienceEnhanceOptions.AutoMarkPreviousEpisodesPlayed &&
                    e.PlayedToCompletion &&
                    e.Item is Episode episode &&
                    episode.Series != null &&
                    episode.ParentIndexNumber.HasValue &&
                    episode.IndexNumber.HasValue &&
                    e.Session != null)
                {
                    var user = _userManager.GetUserById(e.Session.UserInternalId);
                    if (user != null)
                    {
                        MarkPriorInProgressEpisodesPlayed(episode, user);
                    }
                }

                // 2) Exclusive mode: extract alternate versions on playback stop
                if (options.GeneralOptions.ExclusiveExtract &&
                    Options.OptionUtility.IsExclusiveControlSelected(Options.GeneralOptions.ExclusiveControl.ExtractAltVersionsOnStop) &&
                    e.Item is Video video)
                {
                    var refreshOptions = Plugin.MediaInfoApi.GetMediaInfoRefreshOptions();
                    Plugin.MediaInfoApi.QueueRefreshAlternateVersions(video, refreshOptions, false);
                }
            }
            catch (Exception ex)
            {
                _logger.Debug("PlaybackEnhanceMonitor error: {0}", ex.Message);
            }
        }

        private void MarkPriorInProgressEpisodesPlayed(Episode completedEpisode, User user)
        {
            var episodes = _libraryManager.GetItemList(new InternalItemsQuery
            {
                AncestorIds = new[] { completedEpisode.SeriesId },
                IncludeItemTypes = new[] { nameof(Episode) },
                Recursive = true,
                OrderBy = new (string, SortOrder)[]
                {
                    (ItemSortBy.ParentIndexNumber, SortOrder.Ascending),
                    (ItemSortBy.IndexNumber, SortOrder.Ascending)
                }
            }).OfType<Episode>();

            int curSeason = completedEpisode.ParentIndexNumber.Value;
            int curEp = completedEpisode.IndexNumber.Value;
            int markedCount = 0;

            foreach (var ep in episodes)
            {
                if (!ep.ParentIndexNumber.HasValue || !ep.IndexNumber.HasValue) continue;
                if (ep.ParentIndexNumber.Value <= 0) continue; // skip Specials

                bool isPrior = ep.ParentIndexNumber.Value < curSeason ||
                               (ep.ParentIndexNumber.Value == curSeason && ep.IndexNumber.Value < curEp);
                if (!isPrior) continue;

                var userData = _userDataManager.GetUserData(user, ep);
                if (userData != null && !userData.Played && userData.PlaybackPositionTicks > 0)
                {
                    userData.Played = true;
                    userData.PlaybackPositionTicks = 0;
                    userData.PlayCount = Math.Max(1, userData.PlayCount);
                    userData.LastPlayedDate = DateTimeOffset.UtcNow;
                    _userDataManager.SaveUserData(user.InternalId, ep, userData, UserDataSaveReason.PlaybackFinished, CancellationToken.None);
                    markedCount++;
                }
            }

            if (markedCount > 0)
            {
                _logger.Info("PlaybackEnhance - Marked {0} prior partially-watched episode(s) as played for {1} (User: {2})",
                    markedCount, completedEpisode.FindSeriesName(), user.Name);
            }
        }

        public void Dispose()
        {
            _sessionManager.PlaybackStopped -= OnPlaybackStopped;
        }
    }
}
