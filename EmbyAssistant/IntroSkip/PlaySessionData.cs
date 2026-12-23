using MediaBrowser.Controller.Entities;
using System;
using static EmbyAssistant.Options.IntroSkipOptions;
using static EmbyAssistant.Options.OptionUtility;

namespace EmbyAssistant.IntroSkip
{
    public class PlaySessionData
    {
        public PlaySessionData(BaseItem item)
        {
            IntroStart = Plugin.ChapterApi.GetIntroStart(item);
            IntroEnd = Plugin.ChapterApi.GetIntroEnd(item);
            CreditsStart = Plugin.ChapterApi.GetCreditsStart(item);
        }

        public long? IntroStart { get; set; }
        public long? IntroEnd { get; set; }
        public long? CreditsStart { get; set; }
        public long PlaybackStartTicks { get; set; }
        public long PreviousPositionTicks { get; set; }
        public DateTime PreviousEventTime { get; set; } = DateTime.MinValue;
        public long? FirstJumpPositionTicks { get; set; }
        public long? LastJumpPositionTicks { get; set; }
        public long MaxIntroDurationTicks { get; set; } =
            Plugin.Instance.GetPluginOptions().IntroSkipOptions.MaxIntroDurationSeconds * TimeSpan.TicksPerSecond;
        public long MaxCreditsDurationTicks { get; set; } =
            Plugin.Instance.GetPluginOptions().IntroSkipOptions.MaxCreditsDurationSeconds * TimeSpan.TicksPerSecond;
        public long MinOpeningPlotDurationTicks { get; set; } =
            Plugin.Instance.GetPluginOptions().IntroSkipOptions.MinOpeningPlotDurationSeconds * TimeSpan.TicksPerSecond;
        public DateTime? LastPauseEventTime { get; set; }
        public DateTime? LastPlaybackRateChangeEventTime { get; set; }
        public bool NoDetectionButReset { get; set; } =
            IsIntroSkipPreferenceSelected(IntroSkipPreference.NoDetectionButReset);
    }
}
