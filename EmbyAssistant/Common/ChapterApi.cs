using EmbyAssistant.IntroSkip;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Querying;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using static EmbyAssistant.Options.IntroSkipOptions;
using static EmbyAssistant.Options.OptionUtility;

namespace EmbyAssistant.Common
{
    public class ChapterApi
    {
        private readonly ILogger _logger;
        private readonly ILibraryManager _libraryManager;
        private readonly IItemRepository _itemRepository;
        private readonly IFileSystem _fileSystem;

        public const string BehaviorMarkerSuffix = "#SA";
        public const string IntroDbMarkerSuffix = "#DB";

        public ChapterApi(ILibraryManager libraryManager, IItemRepository itemRepository, IFileSystem fileSystem)
        {
            _logger = Plugin.Instance.Logger;
            _libraryManager = libraryManager;
            _itemRepository = itemRepository;
            _fileSystem = fileSystem;
        }

        public bool HasIntro(BaseItem item) =>
            _itemRepository.GetChapters(item.InternalId, new[] { MarkerType.IntroStart }).Any();

        public long? GetIntroStart(BaseItem item) =>
            _itemRepository.GetChapters(item.InternalId, new[] { MarkerType.IntroStart }).FirstOrDefault()?.StartPositionTicks;

        public long? GetIntroEnd(BaseItem item) =>
            _itemRepository.GetChapters(item.InternalId, new[] { MarkerType.IntroEnd }).FirstOrDefault()?.StartPositionTicks;

        public bool HasCredits(BaseItem item) =>
            _itemRepository.GetChapters(item.InternalId, new[] { MarkerType.CreditsStart }).Any();

        public long? GetCreditsStart(BaseItem item) =>
            _itemRepository.GetChapters(item.InternalId, new[] { MarkerType.CreditsStart }).FirstOrDefault()?.StartPositionTicks;

        public void SaveIntroDbMarkers(BaseItem item, long? introStartTicks, long? introEndTicks, long? creditsStartTicks)
        {
            if (item == null) return;
            var chapters = _itemRepository.GetChapters(item) ?? new List<ChapterInfo>();

            if (introStartTicks.HasValue && introEndTicks.HasValue && introEndTicks.Value > introStartTicks.Value)
            {
                chapters.RemoveAll(c => c.MarkerType == MarkerType.IntroStart || c.MarkerType == MarkerType.IntroEnd);
                chapters.Add(new ChapterInfo
                {
                    Name = MarkerType.IntroStart + IntroDbMarkerSuffix,
                    MarkerType = MarkerType.IntroStart,
                    StartPositionTicks = introStartTicks.Value
                });
                chapters.Add(new ChapterInfo
                {
                    Name = MarkerType.IntroEnd + IntroDbMarkerSuffix,
                    MarkerType = MarkerType.IntroEnd,
                    StartPositionTicks = introEndTicks.Value
                });
            }

            if (creditsStartTicks.HasValue && creditsStartTicks.Value > 0)
            {
                chapters.RemoveAll(c => c.MarkerType == MarkerType.CreditsStart);
                chapters.Add(new ChapterInfo
                {
                    Name = MarkerType.CreditsStart + IntroDbMarkerSuffix,
                    MarkerType = MarkerType.CreditsStart,
                    StartPositionTicks = creditsStartTicks.Value
                });
            }

            chapters.Sort((c1, c2) => c1.StartPositionTicks.CompareTo(c2.StartPositionTicks));
            _itemRepository.SaveChapters(item.InternalId, chapters);
        }

        public void UpdateIntro(Episode item, SessionInfo session, long introStartPositionTicks, long introEndPositionTicks)
        {
            if (introStartPositionTicks > introEndPositionTicks) return;

            var resultEpisodes = FetchEpisodes(item, MarkerType.IntroEnd);
            foreach (var episode in resultEpisodes)
            {
                var chapters = _itemRepository.GetChapters(episode);
                chapters.RemoveAll(c => c.MarkerType == MarkerType.IntroStart || c.MarkerType == MarkerType.IntroEnd);
                chapters.Add(new ChapterInfo
                {
                    Name = MarkerType.IntroStart + BehaviorMarkerSuffix,
                    MarkerType = MarkerType.IntroStart,
                    StartPositionTicks = introStartPositionTicks
                });
                chapters.Add(new ChapterInfo
                {
                    Name = MarkerType.IntroEnd + BehaviorMarkerSuffix,
                    MarkerType = MarkerType.IntroEnd,
                    StartPositionTicks = introEndPositionTicks
                });
                chapters.Sort((c1, c2) => c1.StartPositionTicks.CompareTo(c2.StartPositionTicks));
                _itemRepository.SaveChapters(episode.InternalId, chapters);
            }

            var introStartTime = new TimeSpan(introStartPositionTicks).ToString(@"hh\:mm\:ss\.fff");
            var introEndTime = new TimeSpan(introEndPositionTicks).ToString(@"hh\:mm\:ss\.fff");
            _logger.Info("IntroSkip - Intro updated by {0} for {1} {2}: {3} -> {4}",
                session.UserName, item.FindSeriesName(), item.FindSeasonName(), introStartTime, introEndTime);
            _ = Plugin.NotificationApi.IntroUpdateSendNotification(item, session, introStartTime, introEndTime);
        }

        public void UpdateCredits(Episode item, SessionInfo session, long creditsDurationTicks)
        {
            var resultEpisodes = FetchEpisodes(item, MarkerType.CreditsStart);
            foreach (var episode in resultEpisodes)
            {
                if (!episode.RunTimeTicks.HasValue || episode.RunTimeTicks.Value <= creditsDurationTicks) continue;

                var chapters = _itemRepository.GetChapters(episode);
                chapters.RemoveAll(c => c.MarkerType == MarkerType.CreditsStart);
                chapters.Add(new ChapterInfo
                {
                    Name = MarkerType.CreditsStart + BehaviorMarkerSuffix,
                    MarkerType = MarkerType.CreditsStart,
                    StartPositionTicks = episode.RunTimeTicks.Value - creditsDurationTicks
                });
                chapters.Sort((c1, c2) => c1.StartPositionTicks.CompareTo(c2.StartPositionTicks));
                _itemRepository.SaveChapters(episode.InternalId, chapters);
            }

            var creditsDuration = new TimeSpan(creditsDurationTicks).ToString(@"hh\:mm\:ss\.fff");
            _logger.Info("IntroSkip - Credits updated by {0} for {1} {2}: duration {3}",
                session.UserName, item.FindSeriesName(), item.FindSeasonName(), creditsDuration);
            _ = Plugin.NotificationApi.CreditsUpdateSendNotification(item, session, creditsDuration);
        }

        private static bool IsMarkerAddedByIntroSkip(ChapterInfo chapter) =>
            chapter?.Name != null && chapter.Name.EndsWith(BehaviorMarkerSuffix, StringComparison.Ordinal);

        private static bool AllowOverwrite(ChapterInfo chapter, bool force = false) =>
            force || IsMarkerAddedByIntroSkip(chapter) || IsIntroSkipPreferenceSelected(IntroSkipPreference.ResetAndOverwrite);

        private static BaseItem[] GetEpisodesInSeason(Season season, int? minIndexNumber = null)
        {
            if (season == null) return Array.Empty<BaseItem>();
            return season.GetEpisodes(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { nameof(Episode) },
                HasPath = true,
                MediaTypes = new[] { MediaType.Video },
                MinIndexNumber = minIndexNumber ?? 1,
                OrderBy = new (string, SortOrder)[] { (ItemSortBy.IndexNumber, SortOrder.Ascending) }
            }).Items;
        }

        public List<BaseItem> FetchEpisodes(Episode item, MarkerType markerType)
        {
            var episodesInSeason = GetEpisodesInSeason(item.Season);

            var prior = episodesInSeason.Where(e => e.IndexNumber < item.IndexNumber).Where(e =>
            {
                if (!Plugin.LibraryApi.HasMediaInfo(e))
                {
                    QueueManager.MediaInfoExtractItemQueue.Enqueue(e);
                    return false;
                }
                var chapters = _itemRepository.GetChapters(e);
                return markerType == MarkerType.IntroEnd
                    ? !chapters.Any(c => c.MarkerType == MarkerType.IntroStart) || !chapters.Any(c => c.MarkerType == MarkerType.IntroEnd)
                    : !chapters.Any(c => c.MarkerType == MarkerType.CreditsStart);
            });

            var current = episodesInSeason.Where(e => e.IndexNumber == item.IndexNumber);

            var following = episodesInSeason.Where(e => e.IndexNumber > item.IndexNumber).Where(e =>
            {
                if (!Plugin.LibraryApi.HasMediaInfo(e))
                {
                    QueueManager.MediaInfoExtractItemQueue.Enqueue(e);
                    return false;
                }
                var chapters = _itemRepository.GetChapters(e);
                return markerType == MarkerType.IntroEnd
                    ? !chapters.Any(c => c.MarkerType == MarkerType.IntroStart && !AllowOverwrite(c)) ||
                      !chapters.Any(c => c.MarkerType == MarkerType.IntroEnd && !AllowOverwrite(c))
                    : !chapters.Any(c => c.MarkerType == MarkerType.CreditsStart && !AllowOverwrite(c));
            });

            return prior.Concat(current).Concat(following).ToList();
        }

        public void RemoveIntroCreditsMarkers(BaseItem item, bool removeFingerprintFiles = true)
        {
            if (item == null) return;
            var chapters = _itemRepository.GetChapters(item);
            if (chapters != null)
            {
                chapters.RemoveAll(c =>
                    c.MarkerType == MarkerType.IntroStart ||
                    c.MarkerType == MarkerType.IntroEnd ||
                    c.MarkerType == MarkerType.CreditsStart);
                _itemRepository.SaveChapters(item.InternalId, chapters);
            }

            if (removeFingerprintFiles)
            {
                DeleteFingerprintFiles(item);
            }
        }

        public void DeleteFingerprintFiles(BaseItem item)
        {
            try
            {
                var metadataPath = item.GetInternalMetadataPath();
                if (!string.IsNullOrEmpty(metadataPath) && Directory.Exists(metadataPath))
                {
                    foreach (var fp in Directory.EnumerateFiles(metadataPath, "title_*.fp"))
                    {
                        _fileSystem.DeleteFile(fp);
                        _logger.Debug("IntroSkipClear - Deleted fingerprint file: {0}", fp);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Debug("DeleteFingerprintFiles failed for {0}: {1}", item?.Name, ex.Message);
            }
        }

        public List<BaseItem> FetchClearTaskItems(List<BaseItem> clearItems)
        {
            var query = new InternalItemsQuery
            {
                IncludeItemTypes = new[] { nameof(Episode) },
                HasPath = true,
                MediaTypes = new[] { MediaType.Video }
            };

            var clearAll = clearItems == null || !clearItems.Any();
            var results = new List<BaseItem>();

            if (clearAll)
            {
                if (PlaySessionMonitor.LibraryPathsInScope != null && PlaySessionMonitor.LibraryPathsInScope.Any())
                {
                    query.PathStartsWithAny = PlaySessionMonitor.LibraryPathsInScope.ToArray();
                }
                results = _libraryManager.GetItemList(query).ToList();
            }
            else
            {
                foreach (var item in clearItems)
                {
                    if (item is Series series)
                    {
                        query.SeriesPresentationUniqueKey = series.PresentationUniqueKey;
                        query.ParentWithPresentationUniqueKey = null;
                        results.AddRange(_libraryManager.GetItemList(query));
                    }
                    else if (item is Season season)
                    {
                        query.ParentWithPresentationUniqueKey = season.PresentationUniqueKey;
                        query.SeriesPresentationUniqueKey = null;
                        results.AddRange(_libraryManager.GetItemList(query));
                    }
                    else if (item is Episode ep)
                    {
                        results.Add(ep);
                    }
                }
                results = results.GroupBy(i => i.InternalId).Select(g => g.First()).ToList();
            }

            var items = new List<BaseItem>();
            foreach (var item in results)
            {
                var chapters = _itemRepository.GetChapters(item);
                bool hasMarkers = chapters != null && chapters.Any(c =>
                    (c.MarkerType == MarkerType.IntroStart || c.MarkerType == MarkerType.IntroEnd ||
                     c.MarkerType == MarkerType.CreditsStart) && AllowOverwrite(c, !clearAll));

                if (hasMarkers || !string.IsNullOrEmpty(_itemRepository.GetIntroDetectionFailureResult(item.InternalId)))
                {
                    items.Add(item);
                }
            }

            _logger.Info("IntroSkipClear - Number of items: {0}", items.Count);
            return items;
        }

        public bool SeasonHasIntroCredits(Episode item)
        {
            if (item?.Season == null || !item.IndexNumber.HasValue || !(item.ParentIndexNumber > 0))
                return false;

            return GetEpisodesInSeason(item.Season).Any(e =>
            {
                var chapters = _itemRepository.GetChapters(e);
                return (chapters.Any(c => c.MarkerType == MarkerType.IntroStart && IsMarkerAddedByIntroSkip(c)) &&
                        chapters.Any(c => c.MarkerType == MarkerType.IntroEnd && IsMarkerAddedByIntroSkip(c))) ||
                       chapters.Any(c => c.MarkerType == MarkerType.CreditsStart && IsMarkerAddedByIntroSkip(c));
            });
        }

        public List<Episode> SeasonHasIntroCredits(List<Episode> episodes)
        {
            var inScope = episodes.Where(e => Plugin.PlaySessionMonitor.IsLibraryInScope(e)).ToList();
            if (!inScope.Any()) return new List<Episode>();

            var parentIds = inScope.Select(e => e.ParentId).Distinct().ToArray();
            var excludeIds = inScope.Select(e => e.InternalId).ToHashSet();

            var grouped = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { nameof(Episode) },
                HasPath = true,
                MediaTypes = new[] { MediaType.Video },
                ParentIds = parentIds,
                HasIndexNumber = true
            }).OfType<Episode>().Where(ep => !excludeIds.Contains(ep.InternalId)).GroupBy(ep => ep.ParentId);

            var result = new List<Episode>();
            foreach (var g in grouped)
            {
                bool has = g.Any(e =>
                {
                    var chapters = _itemRepository.GetChapters(e);
                    return chapters != null &&
                           ((chapters.Any(c => c.MarkerType == MarkerType.IntroStart && IsMarkerAddedByIntroSkip(c)) &&
                             chapters.Any(c => c.MarkerType == MarkerType.IntroEnd && IsMarkerAddedByIntroSkip(c))) ||
                            chapters.Any(c => c.MarkerType == MarkerType.CreditsStart && IsMarkerAddedByIntroSkip(c)));
                });

                if (has) result.AddRange(inScope.Where(e => e.ParentId == g.Key));
            }

            return result;
        }

        public void PopulateIntroCredits(List<Episode> incomingEpisodes)
        {
            if (incomingEpisodes == null || incomingEpisodes.Count == 0) return;

            var episodes = _libraryManager.GetItemList(new InternalItemsQuery
            {
                ItemIds = incomingEpisodes.Select(e => e.InternalId).ToArray()
            });

            var parentIds = episodes.Select(e => e.ParentId).Distinct().ToArray();
            var incomingIds = episodes.Select(e => e.InternalId).ToHashSet();

            var grouped = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { nameof(Episode) },
                HasPath = true,
                MediaTypes = new[] { MediaType.Video },
                ParentIds = parentIds,
                HasIndexNumber = true
            }).Where(ep => !incomingIds.Contains(ep.InternalId)).OfType<Episode>().GroupBy(ep => ep.ParentId);

            foreach (var group in grouped)
            {
                Episode lastIntroEp = null;
                Episode lastCreditsEp = null;

                foreach (var ep in group.Reverse())
                {
                    var chapters = _itemRepository.GetChapters(ep);
                    if (lastIntroEp == null &&
                        chapters.Any(c => c.MarkerType == MarkerType.IntroStart && IsMarkerAddedByIntroSkip(c)) &&
                        chapters.Any(c => c.MarkerType == MarkerType.IntroEnd && IsMarkerAddedByIntroSkip(c)))
                    {
                        lastIntroEp = ep;
                    }
                    if (lastCreditsEp == null && ep.RunTimeTicks.HasValue &&
                        chapters.Any(c => c.MarkerType == MarkerType.CreditsStart && IsMarkerAddedByIntroSkip(c)))
                    {
                        lastCreditsEp = ep;
                    }
                    if (lastIntroEp != null && lastCreditsEp != null) break;
                }

                if (lastIntroEp != null)
                {
                    var introChapters = _itemRepository.GetChapters(lastIntroEp);
                    var introStart = introChapters.FirstOrDefault(c => c.MarkerType == MarkerType.IntroStart);
                    var introEnd = introChapters.FirstOrDefault(c => c.MarkerType == MarkerType.IntroEnd);
                    if (introStart != null && introEnd != null)
                    {
                        foreach (var target in episodes.Where(e => e.ParentId == group.Key && e.IndexNumber.HasValue))
                        {
                            var chapters = _itemRepository.GetChapters(target);
                            chapters.RemoveAll(c => c.MarkerType == MarkerType.IntroStart || c.MarkerType == MarkerType.IntroEnd);
                            chapters.Add(introStart);
                            chapters.Add(introEnd);
                            chapters.Sort((c1, c2) => c1.StartPositionTicks.CompareTo(c2.StartPositionTicks));
                            _itemRepository.SaveChapters(target.InternalId, chapters);
                        }
                    }
                }

                if (lastCreditsEp?.RunTimeTicks != null)
                {
                    var cStart = _itemRepository.GetChapters(lastCreditsEp).FirstOrDefault(c => c.MarkerType == MarkerType.CreditsStart);
                    if (cStart != null)
                    {
                        var creditsDuration = lastCreditsEp.RunTimeTicks.Value - cStart.StartPositionTicks;
                        if (creditsDuration > 0)
                        {
                            foreach (var target in episodes.Where(e => e.ParentId == group.Key && e.IndexNumber.HasValue && e.RunTimeTicks.HasValue))
                            {
                                var pos = target.RunTimeTicks.Value - creditsDuration;
                                if (pos <= 0) continue;
                                var chapters = _itemRepository.GetChapters(target);
                                chapters.RemoveAll(c => c.MarkerType == MarkerType.CreditsStart);
                                chapters.Add(new ChapterInfo
                                {
                                    Name = MarkerType.CreditsStart + BehaviorMarkerSuffix,
                                    MarkerType = MarkerType.CreditsStart,
                                    StartPositionTicks = pos
                                });
                                chapters.Sort((c1, c2) => c1.StartPositionTicks.CompareTo(c2.StartPositionTicks));
                                _itemRepository.SaveChapters(target.InternalId, chapters);
                            }
                        }
                    }
                }
            }
        }
    }
}
