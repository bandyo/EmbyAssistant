using MediaBrowser.Model.Entities;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace EmbyAssistant.Common
{
    public class MplsStreamEntry
    {
        public int Pid { get; set; }
        public byte StreamCodingType { get; set; }
        public string Language { get; set; }
        public bool IsDolbyVisionEnhancementLayer { get; set; }
        public MediaStreamType MediaStreamType { get; set; }
    }

    public class MplsParseResult
    {
        public string PlaylistFile { get; set; }
        public TimeSpan TotalDuration { get; set; }
        public List<MplsStreamEntry> Streams { get; set; } = new List<MplsStreamEntry>();
        public List<ChapterInfo> Chapters { get; set; } = new List<ChapterInfo>();
        public bool HasDolbyVisionProfile7DualLayer => Streams.Any(s => s.IsDolbyVisionEnhancementLayer);
    }

    /// <summary>
    /// Parses Blu-ray MPLS playlist binary structures (MPLS0100/0200/0300) to recover
    /// accurate audio/subtitle ISO-639-2 languages, chapter marks, and Dolby Vision P7 dual-layer streams.
    /// </summary>
    public static class MplsParser
    {
        public static MplsParseResult Parse(byte[] data, string sourceName = null)
        {
            var result = new MplsParseResult { PlaylistFile = sourceName };
            if (data == null || data.Length < 40) return result;

            var magic = Encoding.ASCII.GetString(data, 0, 4);
            if (!string.Equals(magic, "MPLS", StringComparison.Ordinal)) return result;

            int playListStart = ReadInt32BE(data, 8);
            int playListMarkStart = ReadInt32BE(data, 12);

            var playItemInTimes = new List<uint>();
            var playItemOutTimes = new List<uint>();
            var playItemCumulativeTicks = new List<long>();
            long cumulativeTicks = 0;

            // Parse PlayList section
            if (playListStart > 0 && playListStart + 10 <= data.Length)
            {
                int pos = playListStart + 4; // skip length
                pos += 2; // reserved
                int playItemCount = ReadUInt16BE(data, pos);
                pos += 2;
                pos += 2; // subPathCount

                for (int i = 0; i < playItemCount && pos + 2 <= data.Length; i++)
                {
                    int itemLength = ReadUInt16BE(data, pos);
                    int itemStart = pos + 2;
                    int nextItemPos = itemStart + itemLength;
                    if (nextItemPos > data.Length) break;

                    if (itemLength >= 22)
                    {
                        // 5 bytes clip name + 4 bytes codec + 2 bytes flags + 1 byte ref_to_stc_id
                        uint inTime = ReadUInt32BE(data, itemStart + 12);
                        uint outTime = ReadUInt32BE(data, itemStart + 16);
                        playItemInTimes.Add(inTime);
                        playItemOutTimes.Add(outTime);
                        playItemCumulativeTicks.Add(cumulativeTicks);

                        if (outTime > inTime)
                        {
                            long durationTicks = (long)((outTime - inTime) / 45000.0 * TimeSpan.TicksPerSecond);
                            cumulativeTicks += durationTicks;
                        }

                        // Parse STN_table of the first (main) PlayItem
                        if (i == 0)
                        {
                            int stnOffset = itemStart + 20;
                            // UO_mask_table (8) + flags (1) + still_mode (1) + still_time (2) + [multi_angle]
                            stnOffset += 12;
                            if (stnOffset + 2 <= nextItemPos)
                            {
                                // Check is_multi_angle bit in itemStart + 10..11
                                ushort miscFlags = ReadUInt16BE(data, itemStart + 10);
                                bool isMultiAngle = (miscFlags & 0x0010) != 0;
                                if (isMultiAngle && stnOffset + 2 <= nextItemPos)
                                {
                                    int angleCount = data[stnOffset];
                                    stnOffset += 2 + Math.Max(0, angleCount - 1) * 10;
                                }

                                if (stnOffset + 16 <= nextItemPos)
                                {
                                    ParseStnTable(data, stnOffset, nextItemPos, result.Streams);
                                }
                            }
                        }
                    }

                    pos = nextItemPos;
                }
            }

            result.TotalDuration = TimeSpan.FromTicks(cumulativeTicks);

            // Parse PlayListMark section for accurate Blu-ray chapters
            if (playListMarkStart > 0 && playListMarkStart + 6 <= data.Length)
            {
                int markCount = ReadUInt16BE(data, playListMarkStart + 4);
                int pos = playListMarkStart + 6;
                int chapterIdx = 0;

                for (int i = 0; i < markCount && pos + 14 <= data.Length; i++)
                {
                    byte markType = data[pos + 1]; // 1 = entry-mark (chapter)
                    int refPlayItem = ReadUInt16BE(data, pos + 2);
                    uint markTimeStamp = ReadUInt32BE(data, pos + 4);

                    if (markType == 1 && refPlayItem < playItemInTimes.Count)
                    {
                        uint rel = markTimeStamp >= playItemInTimes[refPlayItem]
                            ? markTimeStamp - playItemInTimes[refPlayItem]
                            : 0;
                        long ticks = playItemCumulativeTicks[refPlayItem] +
                                     (long)(rel / 45000.0 * TimeSpan.TicksPerSecond);

                        result.Chapters.Add(new ChapterInfo
                        {
                            ChapterIndex = chapterIdx++,
                            Name = $"Chapter {chapterIdx}",
                            MarkerType = MarkerType.Chapter,
                            StartPositionTicks = ticks
                        });
                    }

                    pos += 14;
                }
            }

            return result;
        }

        public static MplsParseResult ParseMainPlaylistFromBdmvFolder(string bdmvFolderPath)
        {
            var playlistDir = Path.Combine(bdmvFolderPath, "PLAYLIST");
            if (!Directory.Exists(playlistDir))
            {
                playlistDir = Path.Combine(bdmvFolderPath, "BDMV", "PLAYLIST");
            }
            if (!Directory.Exists(playlistDir)) return null;

            MplsParseResult longest = null;
            foreach (var mplsFile in Directory.EnumerateFiles(playlistDir, "*.mpls"))
            {
                try
                {
                    var bytes = File.ReadAllBytes(mplsFile);
                    var parsed = Parse(bytes, Path.GetFileName(mplsFile));
                    if (longest == null || parsed.TotalDuration > longest.TotalDuration)
                    {
                        longest = parsed;
                    }
                }
                catch
                {
                    // skip corrupt playlists
                }
            }

            return longest;
        }

        private static void ParseStnTable(byte[] data, int stnStart, int maxEnd, List<MplsStreamEntry> streams)
        {
            int stnLen = ReadUInt16BE(data, stnStart);
            int stnEnd = Math.Min(maxEnd, stnStart + 2 + stnLen);
            int pos = stnStart + 4; // length (2) + reserved (2)
            if (pos + 12 > stnEnd) return;

            int numVideo = data[pos++];
            int numAudio = data[pos++];
            int numPg = data[pos++]; // Presentation Graphics (PGS subtitles)
            int numIg = data[pos++];
            int numSecAudio = data[pos++];
            int numSecVideo = data[pos++];
            pos += 6; // pip_pg + dv_el/reserved

            void ReadEntries(int count, MediaStreamType kind, bool isSecondaryVideo = false)
            {
                for (int i = 0; i < count && pos + 2 <= stnEnd; i++)
                {
                    int entryLen = data[pos++];
                    int entryEnd = Math.Min(stnEnd, pos + entryLen);
                    int pid = 0;
                    if (entryLen >= 3 && pos + 3 <= entryEnd)
                    {
                        byte streamType = data[pos];
                        if (streamType == 1 || streamType == 2 || streamType == 3)
                            pid = ReadUInt16BE(data, pos + 1);
                    }
                    pos = entryEnd;

                    if (pos >= stnEnd) break;
                    int attrLen = data[pos++];
                    int attrEnd = Math.Min(stnEnd, pos + attrLen);
                    if (attrLen >= 1 && pos < attrEnd)
                    {
                        byte codingType = data[pos];
                        string lang = null;
                        if (kind == MediaStreamType.Audio && attrLen >= 5 && pos + 5 <= attrEnd)
                        {
                            lang = ReadIsoLang(data, pos + 2);
                        }
                        else if (kind == MediaStreamType.Subtitle && attrLen >= 4 && pos + 4 <= attrEnd)
                        {
                            lang = ReadIsoLang(data, pos + 1);
                        }

                        // PID 0x1015 (4117) or HEVC secondary video stream coding 0x24 indicates Dolby Vision EL
                        bool isDvEl = (isSecondaryVideo && codingType == 0x24) || pid == 0x1015;
                        streams.Add(new MplsStreamEntry
                        {
                            Pid = pid,
                            StreamCodingType = codingType,
                            Language = lang,
                            MediaStreamType = kind,
                            IsDolbyVisionEnhancementLayer = isDvEl
                        });
                    }
                    pos = attrEnd;
                }
            }

            ReadEntries(numVideo, MediaStreamType.Video);
            ReadEntries(numAudio, MediaStreamType.Audio);
            ReadEntries(numPg, MediaStreamType.Subtitle);
            ReadEntries(numIg, MediaStreamType.Data);
            ReadEntries(numSecAudio, MediaStreamType.Audio);
            ReadEntries(numSecVideo, MediaStreamType.Video, isSecondaryVideo: true);
        }

        private static string ReadIsoLang(byte[] data, int offset)
        {
            var s = Encoding.ASCII.GetString(data, offset, 3).Trim('\0', ' ');
            return s.Length == 3 && s.All(char.IsLetter) ? s.ToLowerInvariant() : null;
        }

        private static int ReadInt32BE(byte[] b, int o) =>
            (b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3];

        private static uint ReadUInt32BE(byte[] b, int o) =>
            ((uint)b[o] << 24) | ((uint)b[o + 1] << 16) | ((uint)b[o + 2] << 8) | b[o + 3];

        private static ushort ReadUInt16BE(byte[] b, int o) =>
            (ushort)((b[o] << 8) | b[o + 1]);
    }
}
