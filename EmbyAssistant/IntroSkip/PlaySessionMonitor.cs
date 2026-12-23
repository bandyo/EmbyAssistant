using EmbyAssistant.Common;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Session;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using static EmbyAssistant.Options.OptionUtility;

namespace EmbyAssistant.IntroSkip
{
    public class PlaySessionMonitor
    {
        private readonly ILibraryManager _libraryManager;
        private readonly IUserManager _userManager;
        private readonly ISessionManager _sessionManager;
        private readonly ILogger _logger;

        private readonly TimeSpan _updateInterval = TimeSpan.FromSeconds(10);
        private readonly ConcurrentDictionary<string, PlaySessionData> _playSessionData = new ConcurrentDictionary<string, PlaySessionData>();
        private readonly ConcurrentDictionary<Episode, Task> _ongoingIntroUpdates = new ConcurrentDictionary<Episode, Task>();
        private readonly ConcurrentDictionary<Episode, Task> _ongoingCreditsUpdates = new ConcurrentDictionary<Episode, Task>();
        private readonly ConcurrentDictionary<Episode, DateTime> _lastIntroUpdateTimes = new ConcurrentDictionary<Episode, DateTime>();
        private readonly ConcurrentDictionary<Episode, DateTime> _lastCreditsUpdateTimes = new ConcurrentDictionary<Episode, DateTime>();
        private readonly object _introLock = new object();
        private readonly object _creditsLock = new object();

        private static Task _introSkipProcessTask;

        public static List<string> LibraryPathsInScope = new List<string>();
        public static User[] UsersInScope = Array.Empty<User>();
        public static HashSet<string> ClientsInScope = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public PlaySessionMonitor(ILibraryManager libraryManager, IUserManager userManager, ISessionManager sessionManager)
        {
            _logger = Plugin.Instance.Logger;
            _libraryManager = libraryManager;
            _userManager = userManager;
            _sessionManager = sessionManager;

            UpdateLibraryPathsInScope();
            UpdateUsersInScope();
            UpdateClientInScope();
        }

        public void UpdateLibraryPathsInScope()
        {
            var validLibraryIds = GetValidLibraryIds(Plugin.Instance.GetPluginOptions().IntroSkipOptions.LibraryScope);
            var libraries = _libraryManager.GetVirtualFolders()
                .Where(f => (f.CollectionType == CollectionType.TvShows.ToString() || f.CollectionType is null) &&
                            (!validLibraryIds.Any() || validLibraryIds.Contains(f.Id)))
                .ToList();

            LibraryPathsInScope = libraries.SelectMany(l => l.Locations)
                .Select(ls => ls.EndsWith(Path.DirectorySeparatorChar.ToString()) ? ls : ls + Path.DirectorySeparatorChar)
                .ToList();
        }

        public void UpdateUsersInScope()
        {
            var userIds = Plugin.Instance.GetPluginOptions().IntroSkipOptions.UserScope
                ?.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => long.TryParse(s, out var v) ? v : (long?)null)
                .Where(v => v.HasValue).Select(v => v.Value).ToArray();

            if (userIds != null && userIds.Any())
            {
                UsersInScope = _userManager.GetUserList(new UserQuery { IsDisabled = false, UserIds = userIds });
            }
            else
            {
                UsersInScope = Array.Empty<User>();
            }
        }

        public void UpdateClientInScope()
        {
            ClientsInScope = new HashSet<string>(
                (Plugin.Instance.GetPluginOptions().IntroSkipOptions.ClientScope ?? string.Empty)
                .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Trim()),
                StringComparer.OrdinalIgnoreCase);
        }

        public void Initialize()
        {
            Dispose();
            _sessionManager.PlaybackStart += OnPlaybackStart;
            _sessionManager.PlaybackProgress += OnPlaybackProgress;
            _sessionManager.PlaybackStopped += OnPlaybackStopped;

            if (_introSkipProcessTask == null || _introSkipProcessTask.IsCompleted)
            {
                QueueManager.IntroSkipItemQueue.Clear();
                _introSkipProcessTask = QueueManager.IntroSkip_ProcessItemQueueAsync();
            }
        }

        private void OnPlaybackStart(object sender, PlaybackProgressEventArgs e)
        {
            if (!(e.Item is Episode episode) || !e.PlaybackPositionTicks.HasValue || !episode.IndexNumber.HasValue ||
                !(episode.ParentIndexNumber > 0)) return;

            _playSessionData.TryRemove(e.PlaySessionId, out _);
            var data = GetPlaySessionData(e);
            if (data == null) return;

            data.PlaybackStartTicks = e.PlaybackPositionTicks.Value;
            data.PreviousPositionTicks = e.PlaybackPositionTicks.Value;
            data.PreviousEventTime = DateTime.UtcNow;
        }

        private void OnPlaybackProgress(object sender, PlaybackProgressEventArgs e)
        {
            if (!(e.Item is Episode episode) ||
                (e.EventName != ProgressEvent.TimeUpdate && e.EventName != ProgressEvent.Unpause &&
                 e.EventName != ProgressEvent.PlaybackRateChange && e.EventName != ProgressEvent.Pause) ||
                !e.PlaybackPositionTicks.HasValue || e.PlaybackPositionTicks.Value == 0)
                return;

            var data = GetPlaySessionData(e);
            if (data == null) return;

            var pos = e.PlaybackPositionTicks.Value;
            var now = DateTime.UtcNow;

            if (!data.NoDetectionButReset && e.EventName == ProgressEvent.TimeUpdate && !data.IntroEnd.HasValue)
            {
                var elapsed = (now - data.PreviousEventTime).TotalSeconds;
                var diff = TimeSpan.FromTicks(pos - data.PreviousPositionTicks).TotalSeconds;

                if (Math.Abs(diff) - elapsed > 5 && pos < data.MaxIntroDurationTicks)
                {
                    if (!data.FirstJumpPositionTicks.HasValue &&
                        TimeSpan.FromTicks(data.PlaybackStartTicks).TotalSeconds < 5 && diff > 0)
                    {
                        data.FirstJumpPositionTicks = data.PreviousPositionTicks;
                        if (data.PreviousPositionTicks > data.MinOpeningPlotDurationTicks)
                        {
                            data.MaxIntroDurationTicks += data.PreviousPositionTicks;
                        }
                    }
                    data.LastJumpPositionTicks = pos;
                }

                if (pos >= data.MaxIntroDurationTicks && data.LastJumpPositionTicks.HasValue)
                {
                    var start = data.FirstJumpPositionTicks.HasValue &&
                                data.FirstJumpPositionTicks.Value > data.MinOpeningPlotDurationTicks
                        ? data.FirstJumpPositionTicks.Value
                        : 0L;
                    UpdateIntroTask(episode, e.Session, data, start, data.LastJumpPositionTicks.Value);
                }

                data.PreviousPositionTicks = pos;
                data.PreviousEventTime = now;
            }

            if (e.EventName == ProgressEvent.Pause)
            {
                data.LastPauseEventTime = now;
                return;
            }

            if (e.EventName == ProgressEvent.PlaybackRateChange)
            {
                data.LastPlaybackRateChangeEventTime = now;
                return;
            }

            if (e.EventName == ProgressEvent.Unpause && data.LastPauseEventTime.HasValue)
            {
                var pauseMs = (now - data.LastPauseEventTime.Value).TotalMilliseconds;
                if (pauseMs < (data.LastPlaybackRateChangeEventTime.HasValue ? 1500 : 500))
                {
                    data.LastPauseEventTime = null;
                    return;
                }

                if (pauseMs > 500 && pauseMs < 5000)
                {
                    if (!data.NoDetectionButReset && data.IntroStart.HasValue && data.IntroEnd.HasValue &&
                        data.IntroStart.Value < pos && pos < Math.Max(data.MaxIntroDurationTicks, data.IntroEnd.Value))
                    {
                        UpdateIntroTask(episode, e.Session, data, data.IntroStart.Value, pos);
                    }
                    else if (data.NoDetectionButReset && pos < data.MaxIntroDurationTicks)
                    {
                        UpdateIntroTask(episode, e.Session, data, 0L, pos);
                    }

                    if (episode.RunTimeTicks.HasValue &&
                        pos > episode.RunTimeTicks.Value - data.MaxCreditsDurationTicks &&
                        pos < episode.RunTimeTicks.Value &&
                        (data.CreditsStart.HasValue || data.NoDetectionButReset))
                    {
                        UpdateCreditsTask(episode, e.Session, data, episode.RunTimeTicks.Value - pos);
                    }
                }
            }
        }

        private void OnPlaybackStopped(object sender, PlaybackStopEventArgs e)
        {
            if (!(e.Item is Episode episode) || !e.PlaybackPositionTicks.HasValue || !episode.RunTimeTicks.HasValue)
                return;

            var data = GetPlaySessionData(e);
            if (data != null && !data.CreditsStart.HasValue)
            {
                var pos = e.PlaybackPositionTicks.Value;
                if (pos > episode.RunTimeTicks.Value - data.MaxCreditsDurationTicks && pos < episode.RunTimeTicks.Value)
                {
                    UpdateCreditsTask(episode, e.Session, data, episode.RunTimeTicks.Value - pos);
                }
            }

            _playSessionData.TryRemove(e.PlaySessionId, out _);
            _lastIntroUpdateTimes.TryRemove(episode, out _);
            _lastCreditsUpdateTimes.TryRemove(episode, out _);
        }

        private PlaySessionData GetPlaySessionData(PlaybackProgressEventArgs e)
        {
            if (!IsLibraryInScope(e.Item) || !IsUserInScope(e.Session.UserInternalId) || !IsClientInScope(e.ClientName))
                return null;
            return _playSessionData.GetOrAdd(e.PlaySessionId, _ => new PlaySessionData(e.Item));
        }

        public bool IsLibraryInScope(BaseItem item) =>
            !string.IsNullOrEmpty(item?.Path) && LibraryPathsInScope.Any(l => item.Path.StartsWith(l, StringComparison.OrdinalIgnoreCase));

        public bool IsUserInScope(long userInternalId) =>
            !UsersInScope.Any() || UsersInScope.Any(u => u.InternalId == userInternalId);

        public bool IsClientInScope(string clientName) =>
            !string.IsNullOrEmpty(clientName) &&
            ClientsInScope.Any(c => clientName.IndexOf(c, StringComparison.OrdinalIgnoreCase) >= 0);

        private void UpdateIntroTask(Episode episode, SessionInfo session, PlaySessionData data, long startTicks, long endTicks)
        {
            var now = DateTime.UtcNow;
            lock (_introLock)
            {
                if (_ongoingIntroUpdates.ContainsKey(episode)) return;
                if (_lastIntroUpdateTimes.TryGetValue(episode, out var last) && now - last < _updateInterval) return;

                var task = new Task(() =>
                {
                    try
                    {
                        Plugin.ChapterApi.UpdateIntro(episode, session, startTicks, endTicks);
                        data.IntroStart = Plugin.ChapterApi.GetIntroStart(episode);
                        data.IntroEnd = Plugin.ChapterApi.GetIntroEnd(episode);
                    }
                    catch (Exception ex)
                    {
                        _logger.Debug("UpdateIntroTask error: {0}", ex.Message);
                    }
                });

                if (_ongoingIntroUpdates.TryAdd(episode, task))
                {
                    task.ContinueWith(_ => _ongoingIntroUpdates.TryRemove(episode, out var _), TaskContinuationOptions.ExecuteSynchronously);
                    _lastIntroUpdateTimes[episode] = now;
                    task.Start();
                }
            }
        }

        private void UpdateCreditsTask(Episode episode, SessionInfo session, PlaySessionData data, long creditsDurationTicks)
        {
            var now = DateTime.UtcNow;
            lock (_creditsLock)
            {
                if (_ongoingCreditsUpdates.ContainsKey(episode)) return;
                if (_lastCreditsUpdateTimes.TryGetValue(episode, out var last) && now - last < _updateInterval) return;

                var task = new Task(() =>
                {
                    try
                    {
                        Plugin.ChapterApi.UpdateCredits(episode, session, creditsDurationTicks);
                        data.CreditsStart = Plugin.ChapterApi.GetCreditsStart(episode);
                    }
                    catch (Exception ex)
                    {
                        _logger.Debug("UpdateCreditsTask error: {0}", ex.Message);
                    }
                });

                if (_ongoingCreditsUpdates.TryAdd(episode, task))
                {
                    task.ContinueWith(_ => _ongoingCreditsUpdates.TryRemove(episode, out var _), TaskContinuationOptions.ExecuteSynchronously);
                    _lastCreditsUpdateTimes[episode] = now;
                    task.Start();
                }
            }
        }

        public void Dispose()
        {
            _sessionManager.PlaybackStart -= OnPlaybackStart;
            _sessionManager.PlaybackProgress -= OnPlaybackProgress;
            _sessionManager.PlaybackStopped -= OnPlaybackStopped;
            QueueManager.IntroSkipTokenSource?.Cancel();
        }
    }
}
