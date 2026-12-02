<h1 align="center">Jellyfin Plugin MetaTube</h1>

<p align="center">
<a href="https://github.com/DenzelVincent/jellyfin-plugin-metatube/actions/workflows/release.yml">
<img alt="Release" src="https://img.shields.io/github/actions/workflow/status/DenzelVincent/jellyfin-plugin-metatube/release.yml?branch=main">
</a>
<a href="https://github.com/DenzelVincent/jellyfin-plugin-metatube/releases">
<img alt="Releases" src="https://img.shields.io/github/v/release/DenzelVincent/jellyfin-plugin-metatube?include_prereleases">
</a>
<a href="https://github.com/DenzelVincent/jellyfin-plugin-metatube/releases">
<img alt="Downloads" src="https://img.shields.io/github/downloads/DenzelVincent/jellyfin-plugin-metatube/total">
</a>
<a href="https://github.com/DenzelVincent/jellyfin-plugin-metatube/blob/main/LICENSE">
<img alt="License" src="https://img.shields.io/github/license/DenzelVincent/jellyfin-plugin-metatube">
</a>
</p>

## 简介

Jellyfin/Emby 元数据插件，影片信息由 MetaTube 服务端提供。本仓库是个人分支，基于
[metatube-community/jellyfin-plugin-metatube](https://github.com/metatube-community/jellyfin-plugin-metatube)
重建，只保留自用能力，以便持续同步上游改动。

## 与社区上游的差异

- **演员合集**：以 Jellyfin 的演员条目（Person）为身份自动建合集，按演员逐片对齐成员；支持最小影片数、媒体库白名单、「多人共演」（去重 ≥3 人）与「无演员影片」合集。顺序按影片数排序通过合集评分实现。
- **翻译**：标题、简介、系列、类型四类可分别开关；主引擎为 OpenAI 兼容接口，辅引擎可选百度、谷歌免费或关闭；术语首次翻译后记入插件数据目录的 `metatube-terms.json`。演员名不翻译，优先采用服务端优选的艺名。取消中的请求不会回退到辅引擎。
- **全中文界面**：配置页、计划任务名称与插件简介均为中文；英文界面下同样以覆盖脚本显示中文。
- **不包含**：DMM 高清封面、字段级聚合、跨源合并演员身份。

## 平台

| 平台 | 版本 | 产物 |
| --- | --- | --- |
| Jellyfin | 12.x | `Jellyfin.MetaTube@v<版本>.zip` |
| Emby | 4.9.x | `Emby.MetaTube@v<版本>.zip` |

仅支持稳定版。

## 安装

Jellyfin：控制台 → 插件 → 存储库，添加

```text
https://raw.githubusercontent.com/DenzelVincent/jellyfin-plugin-metatube/dist/manifest.json
```

保存后在插件目录安装 MetaTube，重启 Jellyfin。

Emby：从 [Releases](https://github.com/DenzelVincent/jellyfin-plugin-metatube/releases)
下载 `Emby.MetaTube@v<版本>.zip`，解压到 Emby 插件目录（`config/plugins/MetaTube_<版本>`），重启 Emby。

## 服务端

插件需要能访问 MetaTube 服务端。本分支的服务端镜像发布在 GHCR：

```sh
docker run -d --name metatube -p 8080:8080 -v metatube-data:/data --restart unless-stopped ghcr.io/denzelvincent/metatube-server:latest
```

默认数据库为 `/data/metatube.db`（SQLite），容器重建后数据仍在。改用 PostgreSQL 时追加
`-dsn "postgres://user:pass@host/db"`，并自行准备持久化。仓库内的
[deploy/compose.yaml](https://github.com/DenzelVincent/metatube-sdk-go/blob/main/deploy/compose.yaml)
是等价的 Compose 写法。

## 配置要点

- 在插件设置中填写服务端地址。
- 演员合集：总开关、最小影片数、媒体库白名单、多人共演/无演员影片合集、按影片数排序。
- 翻译：四类元数据开关；主引擎填写 OpenAI 兼容地址与密钥（密钥留空则跳过翻译）；辅引擎百度需同时填写 id 与 key。

## 构建与测试

```sh
dotnet build -c Release
dotnet build -c Release.Emby
dotnet test Jellyfin.Plugin.MetaTube.Tests/Jellyfin.Plugin.MetaTube.Tests.csproj -c Release
```

测试工程不在 `jellyfin-plugin-metatube.slnx` 内，构建插件不会连带编译测试。

## 文档

- 本分支重建与能力范围：[docs/2026-12-02-基于社区上游重建改造计划.md](docs/2026-12-02-基于社区上游重建改造计划.md)
- 通用说明（文件命名、服务端部署、元数据提供者等）沿用社区 Wiki：<https://metatube-community.github.io/wiki/>

本分支非官方发行版，上游相关问题请前往社区仓库反馈。

## 许可

[MIT](LICENSE)。代码源自 metatube-community 上游，保留原许可与版权声明。