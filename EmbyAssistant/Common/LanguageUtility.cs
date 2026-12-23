using Microsoft.International.Converters.TraditionalChineseToSimplifiedConverter;
using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using TinyPinyin;

namespace EmbyAssistant.Common
{
    public static class LanguageUtility
    {
        private static readonly Regex EnglishRegex = new Regex(@"^[\x00-\x7F]+$", RegexOptions.Compiled);
        private static readonly Regex ChineseRegex = new Regex(@"[\u4E00-\u9FFF]", RegexOptions.Compiled);
        private static readonly Regex JapaneseRegex = new Regex(@"[\u3040-\u30FF]", RegexOptions.Compiled);
        private static readonly Regex KoreanRegex = new Regex(@"[\uAC00-\uD7A3]", RegexOptions.Compiled);
        private static readonly Regex DefaultEnglishEpisodeNameRegex = new Regex(@"^Episode\s*\d+$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex DefaultChineseEpisodeNameRegex = new Regex(@"^第\s*\d+\s*集$", RegexOptions.Compiled);
        private static readonly Regex DefaultJapaneseEpisodeNameRegex = new Regex(@"^第\s*\d+\s*話$", RegexOptions.Compiled);
        private static readonly Regex DefaultChineseCollectionNameRegex = new Regex(@"（系列）$", RegexOptions.Compiled);
        private static readonly Regex CleanPersonNameRegex = new Regex(@"\s+", RegexOptions.Compiled);
        private static readonly Regex CleanEpisodeNameRegex =
            new Regex(@"(\.)(?:S[0-9]+[eE][0-9]+|[sS][0-9]+[xX][0-9]+|[sS][0-9]+[-_][0-9]+|第[0-9一二三四五六七八九十百]+集)?",
                RegexOptions.Compiled);
        private static readonly Regex SearchSpecialSymbolRegex =
            new Regex(@"[·•・∙⋅‧\.\-_:/\\\|""'‘’“”《》〈〉「」『』【】\[\]\(\)（）,，。！!？?~～@#\$%\^&\*\+=;；:：]+",
                RegexOptions.Compiled);
        private static readonly Regex DoubanSeasonRegex =
            new Regex(@"第([0-9零〇一二两兩三四五六七八九十百]+)季", RegexOptions.Compiled);

        public static readonly string[] DefaultMovieDbFallbackLanguages = { "zh-CN", "zh-SG", "zh-HK", "zh-TW", "ja-JP" };
        public static readonly string[] DefaultTvdbFallbackLanguages = { "zho", "zhtw", "yue", "jpn" };

        private static readonly Dictionary<string, string> UntranslatedGenreMap =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Sci-Fi & Fantasy"] = "科幻奇幻",
                ["War & Politics"] = "战争政治",
                ["Action & Adventure"] = "动作冒险"
            };

        public static bool IsEnglish(string input) => !string.IsNullOrEmpty(input) && EnglishRegex.IsMatch(input);

        public static bool IsChinese(string input) =>
            !string.IsNullOrEmpty(input) &&
            ChineseRegex.IsMatch(input) &&
            !JapaneseRegex.IsMatch(input.Replace("\u30FB", string.Empty));

        public static bool IsJapanese(string input) =>
            !string.IsNullOrEmpty(input) &&
            JapaneseRegex.IsMatch(input.Replace("\u30FB", string.Empty));

        public static bool IsChineseJapanese(string input) =>
            !string.IsNullOrEmpty(input) &&
            (ChineseRegex.IsMatch(input) || JapaneseRegex.IsMatch(input.Replace("\u30FB", string.Empty)));

        public static bool IsKorean(string input) =>
            !string.IsNullOrEmpty(input) && KoreanRegex.IsMatch(input);

        public static bool IsDefaultEnglishEpisodeName(string input) =>
            !string.IsNullOrEmpty(input) && DefaultEnglishEpisodeNameRegex.IsMatch(input);

        public static bool IsDefaultChineseEpisodeName(string input) =>
            !string.IsNullOrEmpty(input) && DefaultChineseEpisodeNameRegex.IsMatch(input);

        public static bool IsDefaultJapaneseEpisodeName(string input) =>
            !string.IsNullOrEmpty(input) && DefaultJapaneseEpisodeNameRegex.IsMatch(input);

        public static string ConvertTraditionalToSimplified(string input)
        {
            if (string.IsNullOrEmpty(input)) return input;
            return ChineseConverter.Convert(input, ChineseConversionDirection.TraditionalToSimplified);
        }

        public static string ConvertSimplifiedToTraditional(string input)
        {
            if (string.IsNullOrEmpty(input)) return input;
            return ChineseConverter.Convert(input, ChineseConversionDirection.SimplifiedToTraditional);
        }

        public static string ApplyChineseVariantPreference(string input, bool preferTraditional)
        {
            if (string.IsNullOrEmpty(input) || !IsChinese(input)) return input;
            return preferTraditional
                ? ConvertSimplifiedToTraditional(input)
                : ConvertTraditionalToSimplified(input);
        }

        public static string TranslateGenreIfNeeded(string genre, bool preferTraditional = false)
        {
            if (string.IsNullOrEmpty(genre)) return genre;
            if (UntranslatedGenreMap.TryGetValue(genre.Trim(), out var mapped))
            {
                return preferTraditional ? ConvertSimplifiedToTraditional(mapped) : mapped;
            }
            return genre;
        }

        /// <summary>
        /// Converts a Chinese title to Pinyin initials for Emby SortName, avoiding Japanese titles.
        /// </summary>
        public static string ConvertToPinyinInitials(string input)
        {
            if (string.IsNullOrWhiteSpace(input) || !IsChinese(input)) return null;

            var sb = new StringBuilder(input.Length);
            foreach (var ch in input)
            {
                if (PinyinHelper.IsChinese(ch))
                {
                    var py = PinyinHelper.GetPinyin(ch);
                    if (!string.IsNullOrEmpty(py))
                    {
                        sb.Append(char.ToUpperInvariant(py[0]));
                    }
                }
                else if (char.IsLetterOrDigit(ch))
                {
                    sb.Append(char.ToUpperInvariant(ch));
                }
            }

            return sb.Length > 0 ? sb.ToString() : null;
        }

        /// <summary>
        /// Generates full Pinyin and Pinyin initials (stripping special symbols like '·' so hlbt matches "哈利·波特").
        /// </summary>
        public static (string FullPinyin, string Initials, string CleanedTitle) BuildSearchIndexTokens(string title)
        {
            if (string.IsNullOrWhiteSpace(title))
                return (string.Empty, string.Empty, string.Empty);

            var cleaned = SearchSpecialSymbolRegex.Replace(title, string.Empty);
            var simplified = IsChinese(cleaned) ? ConvertTraditionalToSimplified(cleaned) : cleaned;

            var fullSb = new StringBuilder();
            var initSb = new StringBuilder();

            foreach (var ch in simplified)
            {
                if (PinyinHelper.IsChinese(ch))
                {
                    var py = PinyinHelper.GetPinyin(ch)?.ToLowerInvariant();
                    if (!string.IsNullOrEmpty(py))
                    {
                        fullSb.Append(py);
                        initSb.Append(py[0]);
                    }
                }
                else if (char.IsLetterOrDigit(ch))
                {
                    var lower = char.ToLowerInvariant(ch);
                    fullSb.Append(lower);
                    initSb.Append(lower);
                }
            }

            return (fullSb.ToString(), initSb.ToString(), simplified);
        }

        /// <summary>
        /// Strips special punctuation for search normalization while preserving alphanumeric code patterns (e.g. ABC-123).
        /// </summary>
        public static string NormalizeSearchTerm(string term, Options.SearchTermConversionMode conversionMode)
        {
            if (string.IsNullOrWhiteSpace(term)) return term;
            var normalized = term.Trim();

            switch (conversionMode)
            {
                case Options.SearchTermConversionMode.TraditionalToSimplified:
                    normalized = ConvertTraditionalToSimplified(normalized);
                    break;
                case Options.SearchTermConversionMode.SimplifiedToTraditional:
                    normalized = ConvertSimplifiedToTraditional(normalized);
                    break;
            }

            return normalized;
        }

        public static int? ExtractDoubanSeasonNumber(string title)
        {
            if (string.IsNullOrWhiteSpace(title)) return null;
            var match = DoubanSeasonRegex.Match(title);
            if (!match.Success) return null;
            return CommonUtility.ParseChineseOrArabicNumber(match.Groups[1].Value);
        }

        public static string GetLanguageByTitle(string input)
        {
            if (string.IsNullOrEmpty(input)) return null;
            return IsJapanese(input) ? "ja" : IsKorean(input) ? "ko" : IsChinese(input) ? "zh" : "en";
        }

        public static string RemoveDefaultCollectionName(string input) =>
            string.IsNullOrEmpty(input) ? input : DefaultChineseCollectionNameRegex.Replace(input, string.Empty).Trim();

        public static string CleanPersonName(string input)
        {
            if (string.IsNullOrEmpty(input)) return input;
            return (IsChineseJapanese(input) || IsKorean(input))
                ? CleanPersonNameRegex.Replace(input, string.Empty)
                : input.Trim();
        }

        public static string CleanEpisodeName(string input) =>
            string.IsNullOrEmpty(input) ? input : CleanEpisodeNameRegex.Replace(input, string.Empty);

        public static bool IsSimplifiedLanguageCode(string lang)
        {
            if (string.IsNullOrWhiteSpace(lang)) return false;
            var l = lang.Trim().ToLowerInvariant();
            return l == "zh-cn" || l == "zh-sg" || l == "zh-hans" || l == "chs" || l == "sc";
        }

        public static bool IsTraditionalLanguageCode(string lang)
        {
            if (string.IsNullOrWhiteSpace(lang)) return false;
            var l = lang.Trim().ToLowerInvariant();
            return l == "zh-tw" || l == "zh-hk" || l == "zh-mo" || l == "zh-hant" || l == "cht" || l == "tc" || l == "zhtw";
        }
    }
}
