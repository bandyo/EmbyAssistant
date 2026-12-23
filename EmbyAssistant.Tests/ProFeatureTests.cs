using EmbyAssistant.Common;
using EmbyAssistant.Mod;
using EmbyAssistant.Options;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.System;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;
using static EmbyAssistant.Options.ExperienceEnhanceOptions;
using static EmbyAssistant.Options.MediaInfoExtractOptions;

namespace EmbyAssistant.Tests
{
    public class ProFeatureTests
    {
        // --- 1. Search Tests ---
        [Fact]
        public void Search_TermConversion_And_MixedChinese_Work()
        {
            var simplified = LanguageUtility.NormalizeSearchTerm("駭客任務", SearchTermConversionMode.TraditionalToSimplified);
            Assert.Equal("骇客任务", simplified);

            var mixed = EnhanceChineseSearchMod.BuildMixedVariantQueryTerm("骇客任务", simpleTokenizerActive: true);
            Assert.Contains("骇客任务", mixed);
            Assert.Contains("駭客任務", mixed);
            Assert.Contains("OR", mixed);
        }

        [Fact]
        public void Search_SpecialSymbolPinyin_MatchesHarryPotterAndBradPitt()
        {
            var (_, hlbt, _) = LanguageUtility.BuildSearchIndexTokens("哈利·波特");
            Assert.Equal("hlbt", hlbt);

            var (_, bldpt, _) = LanguageUtility.BuildSearchIndexTokens("布拉德·皮特");
            Assert.Equal("bldpt", bldpt);
        }

        [Fact]
        public void ChineseSearchIndex_PinyinInitials_Polyphones_FullPinyin_And_MixedChtChs_Work()
        {
            var idx = new ChineseSearchIndex(null);
            idx.IndexRaw(1, "Movie", "流浪地球", "The Wandering Earth");
            idx.IndexRaw(2, "Movie", "哈利·波特与魔法石", "Harry Potter");
            idx.IndexRaw(3, "Person", "布拉德·皮特", "Brad Pitt");
            idx.IndexRaw(4, "Movie", "重庆森林", "Chungking Express");
            idx.IndexRaw(5, "Movie", "长津湖", "The Battle at Lake Changjin");
            idx.IndexRaw(6, "Series", "駭客任務", "The Matrix");

            // Pinyin initials
            Assert.Contains(1L, idx.Search("lldq", new[] { "Movie" }));
            Assert.Contains(2L, idx.Search("hlbt", new[] { "Movie" }));
            Assert.Contains(3L, idx.Search("bldpt", new[] { "Person" }));
            Assert.DoesNotContain(3L, idx.Search("bldpt", new[] { "Movie" })); // type filter works

            // Polyphones: 重庆森林 -> both cqsl and zqsl; 长津湖 -> both cjh and zjh
            Assert.Contains(4L, idx.Search("cqsl"));
            Assert.Contains(4L, idx.Search("zqsl"));
            Assert.Contains(5L, idx.Search("cjh"));
            Assert.Contains(5L, idx.Search("zjh"));

            // Full Pinyin
            Assert.Contains(1L, idx.Search("liulangdiqiu"));
            Assert.Contains(2L, idx.Search("halibote"));

            // Mixed Simplified query matching Traditional title
            Assert.Contains(6L, idx.Search("骇客"));
            Assert.Contains(6L, idx.Search("駭客"));

            // ExcludeOriginalTitle respected
            Assert.Contains(1L, idx.Search("wandering", excludeOriginalTitle: false));
            Assert.DoesNotContain(1L, idx.Search("wandering", excludeOriginalTitle: true));
        }

        [Theory]
        [InlineData("tt9114286", "Imdb", "tt9114286")]
        [InlineData("nm2204178", "Imdb", "nm2204178")]
        [InlineData("tmdb=505642", "Tmdb", "505642")]
        [InlineData("tmdbid=505642", "Tmdb", "505642")]
        [InlineData("tvdb=31110", "Tvdb", "31110")]
        [InlineData("douban=36657787", "Douban", "36657787")]
        [InlineData("bangumi=245665", "Bangumi", "245665")]
        public void Search_ExternalIdParsing_Works(string input, string expectedKey, string expectedVal)
        {
            Assert.True(EnhanceChineseSearchMod.TryParseExternalIdQuery(input, out var key, out var val));
            Assert.Equal(expectedKey, key);
            Assert.Equal(expectedVal, val);
        }

        // --- 2. Network & Proxy Tests ---
        [Fact]
        public void Proxy_ScrapeWhitelist_And_GlobalMode_Work()
        {
            Assert.True(CommonUtility.ShouldUseProxy(new Uri("https://api.themoviedb.org/3/movie/1"), ProxyServerMode.ScrapeWhitelist));
            Assert.True(CommonUtility.ShouldUseProxy(new Uri("https://api.theintrodb.org/v1/media"), ProxyServerMode.ScrapeWhitelist));
            Assert.False(CommonUtility.ShouldUseProxy(new Uri("https://example.com/file.mkv"), ProxyServerMode.ScrapeWhitelist));
            Assert.True(CommonUtility.ShouldUseProxy(new Uri("https://sub.example.com/file"), ProxyServerMode.ScrapeWhitelist, "*.example.com"));

            // Global mode proxies arbitrary internet hosts but bypasses RFC1918 & localhost
            Assert.True(CommonUtility.ShouldUseProxy(new Uri("https://example.com/file.mkv"), ProxyServerMode.GlobalProxy));
            Assert.False(CommonUtility.ShouldUseProxy(new Uri("http://192.168.1.100:8096/emby"), ProxyServerMode.GlobalProxy));
            Assert.False(CommonUtility.ShouldUseProxy(new Uri("http://10.0.0.5:8096/emby"), ProxyServerMode.GlobalProxy));
            Assert.False(CommonUtility.ShouldUseProxy(new Uri("http://172.16.5.4:8096/emby"), ProxyServerMode.GlobalProxy));
            Assert.False(CommonUtility.ShouldUseProxy(new Uri("http://localhost:8096/emby"), ProxyServerMode.GlobalProxy));
        }

        // --- 3. MediaInfo, ISO/MPLS, DV P5, PostProcess, Blacklist, Distributed Sync ---
        [Fact]
        public void Iso_MplsBinaryParser_ExtractsLanguagesChaptersAndDvP7()
        {
            // Construct minimal valid MPLS0200 binary with 1 PlayItem, 1 video, 1 audio (zho), 1 PGS (chi), 1 DV EL (PID 0x1015), 2 chapter marks
            using var ms = new MemoryStream();
            void WriteBE16(ushort v) { ms.WriteByte((byte)(v >> 8)); ms.WriteByte((byte)(v & 0xFF)); }
            void WriteBE32(uint v) { ms.WriteByte((byte)(v >> 24)); ms.WriteByte((byte)(v >> 16)); ms.WriteByte((byte)(v >> 8)); ms.WriteByte((byte)(v & 0xFF)); }

            // Header (40 bytes)
            ms.Write(Encoding.ASCII.GetBytes("MPLS0200"));
            WriteBE32(40); // PlayListStart
            long markStartPatchPos = ms.Position;
            WriteBE32(0);  // PlayListMarkStart (patched later)
            ms.Write(new byte[24]); // rest of header

            // PlayList section at offset 40
            using var stn = new MemoryStream();
            stn.Write(new byte[] { 0, 0 }); // reserved
            stn.WriteByte(1); // video
            stn.WriteByte(1); // audio
            stn.WriteByte(1); // pg
            stn.WriteByte(0); // ig
            stn.WriteByte(0); // sec audio
            stn.WriteByte(1); // sec video (DV EL)
            stn.Write(new byte[6]); // padding

            // Video entry
            stn.Write(new byte[] { 3, 1, 0x10, 0x11 }); // entryLen=3, type=1, PID=0x1011
            stn.Write(new byte[] { 2, 0x24, 0x00 });    // attrLen=2, HEVC=0x24
            // Audio entry (zho)
            stn.Write(new byte[] { 3, 1, 0x11, 0x00 });
            stn.Write(new byte[] { 5, 0x83, 0x00, (byte)'z', (byte)'h', (byte)'o' });
            // PGS subtitle entry (chi)
            stn.Write(new byte[] { 3, 1, 0x12, 0x00 });
            stn.Write(new byte[] { 4, 0x90, (byte)'c', (byte)'h', (byte)'i' });
            // Secondary video DV P7 EL (PID 0x1015, HEVC 0x24)
            stn.Write(new byte[] { 3, 1, 0x10, 0x15 });
            stn.Write(new byte[] { 2, 0x24, 0x00 });

            var stnBytes = stn.ToArray();

            using var playItem = new MemoryStream();
            playItem.Write(Encoding.ASCII.GetBytes("00001M2TS")); // 9 bytes
            playItem.Write(new byte[] { 0, 0, 0 }); // 3 bytes (flags + stc) -> offset 12
            // IN=45000 (1s), OUT=45000*601 (601s => 600s duration)
            uint inT = 45000, outT = 45000 * 601;
            playItem.Write(new byte[] { (byte)(inT >> 24), (byte)(inT >> 16), (byte)(inT >> 8), (byte)inT });
            playItem.Write(new byte[] { (byte)(outT >> 24), (byte)(outT >> 16), (byte)(outT >> 8), (byte)outT });
            playItem.Write(new byte[12]); // UO_mask + still
            playItem.WriteByte((byte)(stnBytes.Length >> 8));
            playItem.WriteByte((byte)(stnBytes.Length & 0xFF));
            playItem.Write(stnBytes);
            var piBytes = playItem.ToArray();

            WriteBE32((uint)(6 + 2 + piBytes.Length));
            WriteBE16(0); // reserved
            WriteBE16(1); // 1 playItem
            WriteBE16(0); // 0 subPaths
            WriteBE16((ushort)piBytes.Length);
            ms.Write(piBytes);

            uint markStart = (uint)ms.Position;
            // PlayListMark section with 2 chapter entry-marks (0s and 300s)
            WriteBE32(2 + 28);
            WriteBE16(2);
            // Mark 1 at IN (0s)
            ms.Write(new byte[] { 0, 1, 0, 0 });
            WriteBE32(inT);
            ms.Write(new byte[6]);
            // Mark 2 at IN + 300s
            ms.Write(new byte[] { 0, 1, 0, 0 });
            WriteBE32(inT + 45000 * 300);
            ms.Write(new byte[6]);

            var bytes = ms.ToArray();
            bytes[markStartPatchPos] = (byte)(markStart >> 24);
            bytes[markStartPatchPos + 1] = (byte)(markStart >> 16);
            bytes[markStartPatchPos + 2] = (byte)(markStart >> 8);
            bytes[markStartPatchPos + 3] = (byte)(markStart & 0xFF);

            var parsed = MplsParser.Parse(bytes, "00001.mpls");
            Assert.Equal(TimeSpan.FromSeconds(600), parsed.TotalDuration);
            Assert.True(parsed.HasDolbyVisionProfile7DualLayer);
            Assert.Contains(parsed.Streams, s => s.MediaStreamType == MediaStreamType.Audio && s.Language == "zho");
            Assert.Contains(parsed.Streams, s => s.MediaStreamType == MediaStreamType.Subtitle && s.Language == "chi");
            Assert.Equal(2, parsed.Chapters.Count);
            Assert.Equal(TimeSpan.FromSeconds(300).Ticks, parsed.Chapters[1].StartPositionTicks);
        }

        [Fact]
        public void ImagePostProcessor_AspectRatios_And_DvP5_FfmpegArgs_Work()
        {
            // 21:9 ultrawide snaps to 16:9
            var ratioWide = ImagePostProcessor.ResolveTargetAspectRatio(2560, 1080, ImagePostProcessOption.OptimalAspect, false);
            Assert.NotNull(ratioWide);
            Assert.Equal(16.0 / 9.0, ratioWide.Value, 4);

            // ForcePortrait snaps landscape to 2:3
            var ratioPortrait = ImagePostProcessor.ResolveTargetAspectRatio(1920, 1080, ImagePostProcessOption.ForcePortrait, false);
            Assert.NotNull(ratioPortrait);
            Assert.Equal(2.0 / 3.0, ratioPortrait.Value, 4);

            var cmd = ImagePostProcessor.BuildCustomCaptureFfmpegArgs("/media/movie.iso", TimeSpan.FromMinutes(5), "/tmp/out.jpg",
                useVulkanLibplacebo: true, isBlurayIso: true, targetAspectRatio: 16.0 / 9.0);
            Assert.Contains("-init_hw_device vulkan=vulkan", cmd);
            Assert.Contains("libplacebo", cmd);
            Assert.Contains("bluray:/media/movie.iso", cmd);
            Assert.Contains("crop=", cmd);
        }

        [Fact]
        public void DistributedSync_SanitizePayload_RemovesExternalSubtitlesAndIntroMarkers()
        {
            var payload = new List<MediaInfoApi.MediaSourceWithChapters>
            {
                new MediaInfoApi.MediaSourceWithChapters
                {
                    ZeroFingerprintConfidence = true,
                    MediaSourceInfo = new MediaSourceInfo
                    {
                        Size = 100000,
                        RunTimeTicks = TimeSpan.FromMinutes(45).Ticks,
                        MediaStreams = new List<MediaStream>
                        {
                            new MediaStream { Type = MediaStreamType.Video, IsExternal = false },
                            new MediaStream { Type = MediaStreamType.Subtitle, IsExternal = false },
                            new MediaStream { Type = MediaStreamType.Subtitle, IsExternal = true, Path = "sub.srt" }
                        }
                    },
                    Chapters = new List<ChapterInfo>
                    {
                        new ChapterInfo { MarkerType = MarkerType.Chapter, Name = "Ch 1" },
                        new ChapterInfo { MarkerType = MarkerType.IntroStart, Name = "IntroStart" },
                        new ChapterInfo { MarkerType = MarkerType.CreditsStart, Name = "CreditsStart" }
                    }
                }
            };

            MediaInfoApi.SanitizeDistributedPayload(payload);
            Assert.Equal(2, payload[0].MediaSourceInfo.MediaStreams.Count);
            Assert.Single(payload[0].Chapters);
            Assert.Null(payload[0].ZeroFingerprintConfidence);
        }

        // --- 4. Local TMDB, Douban, Unified IntroDb ---
        [Fact]
        public void LocalTmdb_CachePriority_PatchMerge_And_Extensions_Work()
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), "ea_test_localtmdb_" + Guid.NewGuid().ToString("N"));
            try
            {
                var api = new LocalTmdbApi();
                api.InitializeDirectoryStructure(tempRoot);

                var movieDir = Path.Combine(tempRoot, "override", "tmdb-movies2", "550");
                Directory.CreateDirectory(Path.Combine(movieDir, "patches"));
                Directory.CreateDirectory(Path.Combine(movieDir, "images"));

                File.WriteAllText(Path.Combine(movieDir, "patches", "all.json"), "{\"title\":\"搏击俱乐部 (自定义)\"}", Encoding.UTF8);
                File.WriteAllText(Path.Combine(movieDir, "tags.json"), "{\"tags\":[\"经典\",\"高分\"]}", Encoding.UTF8);
                File.WriteAllText(Path.Combine(movieDir, "external_ids.json"), "{\"external_ids\":{\"douban_id\":1292000,\"bgm_id\":\"123,456\"}}", Encoding.UTF8);
                File.WriteAllText(Path.Combine(movieDir, "images", "poster.jpg"), "fakejpg");
                File.WriteAllText(Path.Combine(tempRoot, "override", "tmdb-movies2", "us_content_rating_fallback.json"), "{\"18\":\"R\"}");
                api.LoadContentRatingFallbacks(tempRoot);

                var resolved = api.ResolveMetadataJson(tempRoot, LocalTmdbCacheMode.OnlineAndCache, "tmdb-movies2", "550", "all.json",
                    () => "{\"id\":550,\"title\":\"Fight Club\",\"overview\":\"original\"}");

                Assert.Contains("搏击俱乐部 (自定义)", resolved);
                Assert.Contains("original", resolved);
                Assert.True(File.Exists(Path.Combine(tempRoot, "cache", "tmdb-movies2", "550", "all.json")));

                Assert.Equal(new[] { "经典", "高分" }, api.ReadCustomTags(tempRoot, "tmdb-movies2", "550"));
                var extIds = api.ReadCustomExternalIds(tempRoot, "tmdb-movies2", "550");
                Assert.Equal("1292000", extIds["Douban"]);
                Assert.Equal("123,456", extIds["Bangumi"]);
                Assert.EndsWith("poster.jpg", api.FindOverrideImagePath(tempRoot, "tmdb-movies2", "550", ImageType.Primary));
                Assert.Equal("R", api.MapContentRatingFallback("tmdb-movies2", "us", "18"));
            }
            finally
            {
                if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
            }
        }

        [Fact]
        public void Douban_SeasonParsing_And_SubjectJson_Work()
        {
            Assert.Equal(2, LanguageUtility.ExtractDoubanSeasonNumber("权力的游戏 第二季"));
            Assert.Equal(12, LanguageUtility.ExtractDoubanSeasonNumber("生活大爆炸 第十二季"));
            Assert.Equal(5, LanguageUtility.ExtractDoubanSeasonNumber("纸房子 第5季"));

            var sample = "{\"id\":\"1292052\",\"title\":\"肖申克的救赎\",\"intro\":\"希望让人自由\",\"rating\":{\"value\":9.7,\"count\":3000000},\"actors\":[{\"name\":\"蒂姆·罗宾斯\",\"latin_name\":\"Tim Robbins\",\"character\":\"Andy\"}]}";
            var meta = DoubanApi.ParseDoubanSubjectJson(sample, null, "tt0111161");
            Assert.Equal("1292052", meta.DoubanId);
            Assert.Equal(9.7f, meta.Rating);
            Assert.Single(meta.Credits);
            Assert.Equal("蒂姆·罗宾斯", meta.Credits[0].Name);
        }

        [Fact]
        public void UnifiedIntroDb_ParsesAllThreeApiFormats()
        {
            var r1 = IntroDbApi.ParseGenericIntroJson("{\"start_sec\":12.5,\"end_sec\":95.0}", "IntroDb");
            Assert.Equal(12.5, r1.IntroStartSeconds);
            Assert.Equal(95.0, r1.IntroEndSeconds);

            var r2 = IntroDbApi.ParseGenericIntroJson("{\"intro\":{\"start_ms\":10000,\"end_ms\":90000},\"credits\":{\"start_ms\":2400000}}", "Tidb");
            Assert.Equal(10.0, r2.IntroStartSeconds);
            Assert.Equal(90.0, r2.IntroEndSeconds);
            Assert.Equal(2400.0, r2.CreditsStartSeconds);

            var r3 = IntroDbApi.ParseGenericIntroJson("{\"segments\":[{\"type\":\"intro\",\"start\":5,\"end\":85},{\"type\":\"credits\",\"start\":2500}]}", "SkipDb");
            Assert.Equal(5.0, r3.IntroStartSeconds);
            Assert.Equal(2500.0, r3.CreditsStartSeconds);
        }

        [Fact]
        public void Metadata_SimpTradImageScoring_DefaultTmdb_And_PinyinSort_Work()
        {
            int simpMatch = MetadataApi.ScoreImageLanguageMatch("zh-CN", "zh-CN", true);
            int tradMismatch = MetadataApi.ScoreImageLanguageMatch("zh-TW", "zh-CN", true);
            Assert.True(simpMatch > tradMismatch);

            var libOpts = new LibraryOptions();
            MetadataEnhanceMod.ApplyDefaultTmdbPreference(libOpts);
            var seriesOpt = libOpts.TypeOptions.First(t => t.Type == nameof(Series));
            Assert.Equal("TheMovieDb", seriesOpt.MetadataFetchers[0]);
            Assert.DoesNotContain("TheTVDB", seriesOpt.MetadataFetchers);

            Assert.Equal("LLDQ", LanguageUtility.ConvertToPinyinInitials("流浪地球"));
            Assert.Null(LanguageUtility.ConvertToPinyinInitials("進撃の巨人")); // Japanese untouched
        }

        // --- 5. Multi-Version, Fingerprint Per-Library, Natural Sort, Notifications ---
        [Fact]
        public void MultiVersion_Beautify_And_QualitySort_Work()
        {
            var s1080 = new MediaSourceInfo
            {
                Name = "1080",
                Bitrate = 8_000_000,
                MediaStreams = new List<MediaStream> { new MediaStream { Type = MediaStreamType.Video, Width = 1920, Height = 1080, Codec = "h264" } }
            };
            var s4kDv = new MediaSourceInfo
            {
                Name = "4K",
                Bitrate = 45_000_000,
                MediaStreams = new List<MediaStream>
                {
                    new MediaStream { Type = MediaStreamType.Video, Width = 3840, Height = 2160, Codec = "hevc", ColorTransfer = "smpte2084", ExtendedVideoType = ExtendedVideoTypes.DolbyVision },
                    new MediaStream { Type = MediaStreamType.Audio, Codec = "truehd", Channels = 8, IsDefault = true }
                }
            };

            var label = MultiVersionMod.FormatMediaSourceDisplayName(s4kDv, MultiVersionDisplayMode.MediaInfo);
            Assert.Contains("4K", label);
            Assert.Contains("HEVC", label);
            Assert.Contains("TRUEHD 7.1", label);

            var sorted = MultiVersionMod.SortMediaSourcesByQuality(new[] { s1080, s4kDv });
            Assert.Equal("4K", sorted[0].Name);
        }

        [Fact]
        public void PerLibraryFingerprint_NaturalSort_And_LogSort_Work()
        {
            var map = OptionUtility.ParsePerLibraryMinutes("国产剧=5;日漫:4\n美剧=12");
            Assert.Equal(5, map["国产剧"]);
            Assert.Equal(4, map["日漫"]);
            Assert.Equal(12, map["美剧"]);

            Assert.True(CommonUtility.NaturalCompare("白蛇：缘起", "白蛇2：青蛇劫起") < 0);
            Assert.True(CommonUtility.NaturalCompare("第2集", "第10集") < 0);

            var logs = new[]
            {
                new LogFile { Name = "old.txt", DateModified = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero) },
                new LogFile { Name = "new.txt", DateModified = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero) }
            };
            var sortedLogs = ExperienceEnhanceMod.SortLogFilesNewestFirst(logs);
            Assert.Equal("new.txt", sortedLogs[0].Name);
        }

        // --- 6. Upgraded Chinese Search (Cache, Relevance Ranking, Hybrid, Multi-Word, Numerals, Fuzzy Pinyin) ---
        [Fact]
        public void ChineseSearch_Hybrid_Numerals_FuzzyPinyin_MultiWord_And_Relevance_Work()
        {
            var idx = new ChineseSearchIndex(null);
            idx.IndexRaw(1, nameof(Movie), "哈利·波特与魔法石", "Harry Potter", "2001", "奇幻 冒险");
            idx.IndexRaw(2, nameof(Movie), "蜘蛛侠", "Spider-Man", "2002", "科幻 动作");
            idx.IndexRaw(3, nameof(Movie), "蜘蛛侠3", "Spider-Man 3", "2007", "科幻 动作");
            idx.IndexRaw(4, nameof(Movie), "蜘蛛侠：英雄无归", "Spider-Man: No Way Home", "2021", "科幻 动作");
            idx.IndexRaw(5, nameof(Movie), "谍影重重五", "Jason Bourne", "2016", "动作 谍战");
            idx.IndexRaw(6, "Person", "成龙", "Jackie Chan");
            idx.IndexRaw(7, nameof(Movie), "警察故事", "Police Story", "1985", "动作 喜剧");
            idx.IndexRaw(8, nameof(Movie), "三国演义", "Romance of the Three Kingdoms", "1994", "历史");
            idx.IndexRaw(9, nameof(Movie), "我的老婆是大佬", "My Wife Is a Gangster", "2001", "喜剧");

            // 1) Hybrid CJK + Pinyin
            Assert.Contains(1L, idx.Search("哈利bt"));
            Assert.Contains(1L, idx.Search("hl波特"));
            Assert.Contains(2L, idx.Search("蜘蛛xia"));
            Assert.Contains(2L, idx.Search("zhizhu侠"));
            Assert.Contains(2L, idx.Search("蜘蛛xi"));

            // 2) Chinese <-> Arabic numeral equivalence
            Assert.Contains(3L, idx.Search("蜘蛛侠三"));
            Assert.Contains(5L, idx.Search("谍影重重5"));

            // 3) Fuzzy Pinyin (z/zh, c/ch, s/sh, n/l, in/ing, en/eng) + syllable boundary safety
            Assert.Contains(2L, idx.Search("zizuxia", enableFuzzyPinyin: true));
            Assert.Contains(6L, idx.Search("chenlong", enableFuzzyPinyin: true));
            Assert.Contains(7L, idx.Search("jinca", enableFuzzyPinyin: true));
            Assert.Contains(9L, idx.Search("naopo", enableFuzzyPinyin: true));
            Assert.Contains(8L, idx.Search("sanguo", enableFuzzyPinyin: true));

            // 4) Multi-word space AND search (title + year / genre / split initials)
            var sp2021 = idx.Search("蜘蛛侠 2021");
            Assert.Single(sp2021);
            Assert.Equal(4L, sp2021[0]);

            var zzxSciFi = idx.Search("zzx 科幻");
            Assert.Contains(2L, zzxSciFi);
            Assert.Contains(4L, zzxSciFi);
            Assert.DoesNotContain(5L, zzxSciFi);

            Assert.Contains(1L, idx.Search("hl bt"));

            // 5) Relevance ranking: exact match ("蜘蛛侠") MUST rank ahead of longer titles ("蜘蛛侠3", "蜘蛛侠：英雄无归")
            var ranked = idx.Search("zzx");
            Assert.Equal(2L, ranked[0]);
        }

        [Fact]
        public void ChineseSearch_ShortAsciiQuery_DoesNotMatchEnglishTagsOrMidWordOriginalTitle()
        {
            var idx = new ChineseSearchIndex(null);
            // Movies whose TMDB English tags contain "ai" (staircase/painter/traitor, failed/traitor, samurai/rain)
            idx.IndexRaw(1, nameof(Movie), "迷魂记", "Vertigo", "1958", "悬疑 staircase painter traitor");
            idx.IndexRaw(2, nameof(Movie), "落水狗", "Reservoir Dogs", "1992", "犯罪 failedrobbery traitor");
            idx.IndexRaw(3, nameof(Movie), "罗生门", "Rashomon", "1950", "剧情 samurai rain");
            idx.IndexRaw(4, nameof(Movie), "美国队长", "Captain America", "2011", "动作");
            // Genuine "ai" matches
            idx.IndexRaw(5, nameof(Movie), "人工智能", "A.I. Artificial Intelligence", "2001", "科幻");
            idx.IndexRaw(6, nameof(Movie), "爱乐之城", "La La Land", "2016", "爱情 音乐");
            idx.IndexRaw(7, nameof(Movie), "我爱你", "I Love You", "2023", "爱情");

            var results = idx.Search("ai");
            Assert.DoesNotContain(1L, results);
            Assert.DoesNotContain(2L, results);
            Assert.DoesNotContain(3L, results);
            Assert.DoesNotContain(4L, results);
            Assert.Contains(5L, results);
            Assert.Contains(6L, results);
            Assert.Contains(7L, results);
        }

        [Fact]
        public void ChineseSearch_DiskCache_Saves_And_FastLoads()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "ea_test_searchcache_" + Guid.NewGuid().ToString("N"));
            try
            {
                var idx1 = new ChineseSearchIndex(null, null, tempDir);
                idx1.IndexRaw(101, nameof(Movie), "流浪地球2", "The Wandering Earth II", "2023", "科幻");
                idx1.IndexRaw(102, nameof(Series), "庆余年", "Joy of Life", "2019", "古装");
                // Mark built via reflection-free path or SaveCacheSync check: use EnsureBuiltSync? No libraryManager is null,
                // so verify SaveCacheSync persists when entries exist!
                idx1.SaveCacheSync();

                var idx2 = new ChineseSearchIndex(null, null, tempDir);
                Assert.True(idx2.TryLoadFromCache(expectedIncludeEpisodes: false));
                Assert.Equal(2, idx2.IndexedCount);
                Assert.Contains(101L, idx2.Search("lldq2"));
                Assert.Contains(101L, idx2.Search("流浪地球二"));
                Assert.Contains(102L, idx2.Search("qyn 2019"));
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
        }
    }
}
