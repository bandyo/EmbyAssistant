# Emby Assistant

参照 [StrmAssistant](https://github.com/sjtuross/StrmAssistant) Pro 完整功能体系独立设计并实现的 **Emby Media Server 增强插件**，原生兼容 **Emby 4.8 / 4.9 / 4.10+**（已在 Emby 4.10.1.0 实测适配数据库连接池、新 `usersettings` 接口与外挂音轨）。

## 核心功能清单

### 1. 中文搜索增强 (`Common/ChineseSearchIndex.cs`, `Mod/EnhanceChineseSearchMod.cs`)
- **零侵入纯内存引擎 + 磁盘持久化缓存**：**不修改 `library.db` 表结构与官方分词器**，无需部署任何 `libsimple.so` / `simple.dll` 动态库，支持**随时直接删除 DLL 无痛卸载**（绝不会引发 `no such tokenizer: simple` 数据库错误）。默认按需索引（可开关是否索引电视剧单集与季），索引持久化到 `/config/cache/`，重启秒级加载并后台增量同步；同时兼容 Emby 4.9/4.10 `PooledDatabaseConnectionManager` 与可选外部 `simple` 分词器。
- **拼音首字母 / 全拼 / 多音字 & 相关性重排**：内置影视/人名高频多音字支持，查询结果按 **精确匹配 > 首字母前缀 > 全拼前缀 > 拼汉混合 > 模糊拼音 > 包含匹配** 自动重排，避免精准结果被默认排序淹没。
- **自然输入增强**：
  - **拼汉混合搜索**：支持 `哈利bt`、`hl波特`、`蜘蛛xia`、`zhizhu侠`、`蜘蛛xi` 等混合输入。
  - **空格多词 AND 搜索**：支持标题 + 年份 / 类型 / 标签组合查询（如 `蜘蛛侠 2021`、`zzx 科幻`、`hl bt`）。
  - **中文数字 ↔ 阿拉伯数字互通**：如 `蜘蛛侠三` ↔ `蜘蛛侠3`、`谍影重重五` ↔ `谍影重重5`。
  - **模糊拼音容错**（可配置开关，默认开启）：兼容平翘舌（`z/zh`、`c/ch`、`s/sh`）、鼻边音（`n/l`）及前后鼻音（`in/ing`、`en/eng`、`an/ang`），提升遥控器与语音搜索容错率。
- **搜索词转换、特殊符号清理与外部 ID 直搜**：支持繁转简 / 简转繁（特别适配 Apple TV 语音搜索）、自动清除中间点/连字符等符号（如 `hlbt` 匹配“哈利·波特”）、简繁混搜以及外部 ID 直搜（`tt...` / `nm...` / `tmdb=` / `tvdb=` / `douban=` / `bgm=` / `bangumi=`）。
- **屏蔽搜索推荐列表** & **默认搜索范围控制**。

### 2. 网络与代理 (`Mod/NetworkProxyMod.cs`)
- **代理服务器**：支持账号密码验证（`http://user:pass@ip:port`），提供**刮削白名单**（默认仅代理 26 个刮削/商店/通知/IntroDb 域名 + 自定义域名）与**全局代理**（自动绕过本机与 RFC1918 私有网段）两种模式。
- **自定义本地发现地址**：覆写 Emby 系统信息与局域网 UDP 广播发现地址为本地反代入口；填入 `BLOCKED` 可彻底屏蔽 UDP 发现应答。

### 3. 媒体信息、ISO、黑名单与分布式提取
- **ISO / BDMV 媒体信息提取** (`Common/IsoMediaInfoApi.cs`, `Common/MplsParser.cs`)：支持本地、HTTP（`.iso` / `.iso.` / `.iso.strm`）、SMB 蓝光与 DVD ISO；内置 MPLS 二进制解析器，提取音轨/字幕语言、章节与双层杜比视界 P7 增强层信息；支持 HDR Vivid 文件名识别。
- **音乐持久化 JSON** (`Common/MediaInfoApi.cs`)：完整保存与恢复音频媒体流、专辑、艺术家、专辑艺术家、流派、年份、曲目号及 Base64 内嵌封面。
- **视频截图与缩略图后处理** (`Common/ImagePostProcessor.cs`, `Common/VideoThumbnailApi.cs`)：支持最佳图像比例（横屏 16:9 / 竖屏 2:3）、强制竖图 2:3、自动为电影/家庭视频生成 16:9 Fanart 背景图；支持自定义 `ffmpeg`（Vulkan + `libplacebo`）解决 DV P5 截图发绿，并支持 ISO 视频截图与章节图。
- **黑名单机制** (`Common/BlacklistHelper.cs`)：基于元数据标签（`mediainfo-exclude`、`fingerprint-exclude`、`videothumbnail-exclude`）、关键字及容器类型的黑名单，同时覆盖媒体信息、声纹与 BIF 提取。
- **分布式媒体信息提取** (`Web/Service/SyncMediaInfoService.cs`)：
  - 提供集中共享 REST API：`POST /Items/SyncMediaInfo?Id=...&Path=...`（本地优先、空体提取、JSON 体恢复、自动剔除外挂字幕与片头片尾）。
  - 支持通过自定义 `ffprobe` / `ffmpeg` 对接 `rffmpeg` 分布式节点负载均衡。
- **独占模式** (`Mod/ExclusiveExtractMod.cs`) 与 **追更队列** (`Common/QueueManager.cs`)。

### 4. 元数据与刮削增强
- **本地 TMDB 刮削源** (`Common/LocalTmdbApi.cs`)：支持 `Off` / `OverrideOnly` / `OnlineAndCache` / `CacheFirst` 四种模式，完整支持 `cache/`、`override/`、`patches/` 合并补丁、`images/` 覆盖、`tags.json`、`external_ids.json`、`episodegroup.json`（含扩展季简介与首播日）、`episodeorder.json` 特别篇插播、以及 US/JP 统一内容分级映射。
- **豆瓣辅助刮削** (`Common/DoubanApi.cs`, `ScheduledTask/BuildDoubanCacheTask.cs`)：单线程限流预构建豆瓣缓存与季表（`seasons.json`）、负面占位缓存（`0_<imdbid>`）、30 天 / 8 小时评分刷新冷却、烂番茄影评人评分同步、编辑 Douban ID 单项即刻构建、以及一键全库应用（`POST /EmbyAssistant/Douban/ApplyAll`）。
- **区分简繁海报与徽标**：按偏好严格区分 `zh-CN`/`zh-SG` 与 `zh-TW`/`zh-HK`。
- **新建媒体库默认首选 TMDB**：自动将 `TheMovieDb` 设为元数据与图像第一优先级（取代 `TheTVDB`）。
- **备选语言与优先繁中**：支持自定义 TMDB/TVDB 备选语言顺序、`PreferTraditionalChinese`（优先繁中并简转繁）、流派中文补全、替代 TMDB 反代与 GZip 压缩、拼音首字母排序。

### 5. 片头片尾探测与刮削
- **分库自定义声纹探测时长**（`国产剧=5;日漫=4`）与 **多核并行声纹计算** (`Common/FingerprintApi.cs`)。
- **片头片尾聚合刮削器 (Unified IntroDb)** (`Common/IntroDbApi.cs`, `Providers/UnifiedIntroDbProvider.cs`)：支持 `theintrodb.org` (`Tidb`)、`introdb.app` (`IntroDb`)、`skipdb.tv` (`SkipDb`) 按优先级顺序刮削（6 小时缓存、`#DB` 后缀）。
- **播放行为片头片尾探测** (`IntroSkip/PlaySessionMonitor.cs`, `Common/ChapterApi.cs`)。

### 6. 字幕与外挂音轨
- **OpenSubtitles STRM 优化** (`Mod/MultiVersionMod.cs`)：跳过对 `.strm` 文本文件的无效哈希，优化字幕匹配与下载。
- **独立外挂字幕与外挂音轨扫描** (`Common/SubtitleApi.cs`, `ScheduledTask/ScanExternalSubtitleTask.cs`)：支持 Emby 4.9 外挂音轨识别并同步更新持久化 JSON。

### 7. 多版本增强
- **跨库独立播放进度与收藏**：不同媒体库中的同片源独立记录观看进度与收藏。
- **多版本美化与画质排序**：支持按媒体信息（如 `4K · HEVC · DolbyVision · TRUEHD 7.1 · 45.0 Mbps`）或强制文件名显示，并按分辨率/HDR/码率从高到低排序。
- **解除同目录电影合并 8 个上限**：默认提升至 32（可配置 8–100）。

### 8. 通知系统与体验增强
- **新增自定义通知**：合集项目变更（`collection.items.added` / `collection.items.removed`）、媒体元数据更新（20 项可追踪字段差分 `metadata.update`）、媒体图像更新（`image.update`）、媒体深度删除（`deep.delete`）、最爱更新与片头更新。
- **体验增强** (`Mod/ExperienceEnhanceMod.cs`, `Common/PlaybackEnhanceMonitor.cs`)：
  - 电视节目显示总集数而非未观看数
  - 当前集播完后自动将之前有播放进度的集标记为已播放
  - 自然排序与倒序显示季集
  - 电视节目页显示合集时同时纳入季所属合集
  - 强制季集显示样式
  - 主屏幕媒体库项目数量角标
  - 服务器日志按从新到旧排序
- **媒体管理快捷 API 与计划任务** (`Web/Service/AssistantWebServices.cs`, `ScheduledTask/`)：提供复制媒体库、删除版本、锁定/解锁元数据、清除片头标记、**删除个别重复/分裂演员**、**清除章节图与 BIF**、**清除媒体信息**等后端管理接口与计划任务（不劫持 Emby 原生 `modules/shortcuts.js`，确保 Emby 4.10+ Web 界面 100% 稳定）。

## 编译、安装与卸载

```powershell
# 编译 Release 版本并通过 ILRepack 打包为单文件插件 DLL
dotnet build EmbyAssistant.sln --configuration Release

# 运行全部单元测试
dotnet test EmbyAssistant.Tests\EmbyAssistant.Tests.csproj --configuration Release
```

- **安装**：从 [Releases](https://github.com/bandyo/EmbyAssistant/releases) 下载（或取本地打包产物 `EmbyAssistant\bin\Release\net6.0\dist\EmbyAssistant.dll`），复制到 Emby Server 的 `programdata/plugins/` 目录后重启 Emby 即可启用。
- **无痛卸载**：由于中文搜索采用纯内存 + 独立缓存文件方案，**从未改动 Emby 的 `library.db` 结构或分词器**，卸载时可直接删除 `plugins/EmbyAssistant.dll`（可选清理 `plugins/configurations/EmbyAssistant.xml` 与 `cache/embyassistant_search_index_v2.json`）并重启 Emby，无任何数据库风险。

## 贡献 (Contribution)

- **bandyo** — 项目发起、测试验证与发布维护
- **Gemini Neon (`gemini-code-assist[bot]`)** — 插件架构设计、核心功能实现、Emby 4.10 适配与自动化测试
- **致谢**：功能设计参照开源项目 [StrmAssistant](https://github.com/sjtuross/StrmAssistant) 及其 Wiki 文档。

