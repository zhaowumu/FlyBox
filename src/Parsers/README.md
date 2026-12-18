# FlyBox 解析器维护说明

[FlyBox.Parsers.csproj](FlyBox.Parsers.csproj) 只依赖 .NET 10。解析器接收链接、网页文本或 yt-dlp 元数据，返回请求说明或 [MediaItem](MediaItem.cs)。HTTP、代理、超时、子进程和磁盘写入由[桌面应用](../FlyBox/Features/Media/)负责。

## 按问题找文件

| 现象 | 先检查 |
| --- | --- |
| 复制链接没有提示 | [VideoClipboard.cs](VideoClipboard.cs) 过滤和数量限制、[MediaLinks.cs](MediaLinks.cs) 提取、[ParserRegistry.cs](ParserRegistry.cs) 匹配域名、对应平台的 `Normalize` 和 `IsPost` |
| 页面提供了视频或图集，但作品编号、字段或顺序不对 | [抖音](Douyin/DouyinParser.cs)、[快手](Kuaishou/KuaishouParser.cs)、[小红书](Xiaohongshu/XiaohongshuParser.cs) 的 `Request` 和 `Read`，以及 [Shared](Shared/) 中的页面遍历与回退逻辑 |
| X 多视频选错或 Telegram 消息不匹配 | [Twitter](Twitter/TwitterParser.cs) 和 [Telegram](Telegram/TelegramParser.cs) 的 `ReadMetadata`，以及 [YtDlpMetadata](Shared/YtDlpMetadata.cs) 的通用字段读取 |
| 引擎无法启动、下载中断或导出失败 | [MediaEngine.cs](../FlyBox/Features/Media/MediaEngine.cs)、[MediaDownload.cs](../FlyBox/Features/Media/MediaDownload.cs) |

目前有 15 个平台目录。抖音、快手和小红书包含内置页面解析，其余平台由 yt-dlp 提取媒体。平台目录保存 FlyBox 负责的规则。更新 yt-dlp 不会改动这些源码。

## 增加或修改平台

1. 在平台子目录中实现 [SiteParser](SiteParser.cs)，声明域名和单条作品链接规则。需要读取公开分享页时可继承 [NativeParser](Shared/NativeParser.cs)，参照抖音的请求和字段解析。避免把平台专用判断写进窗口。
2. 新平台在 [ParserRegistry.cs](ParserRegistry.cs) 的 `Providers` 注册一次。列出主域名即可匹配其子域名。检查相似域名、非作品链接和重定向，确保不会误识别。
3. 在 [Cases](../../tests/Parsers/Cases/) 添加脱敏样例。通用链接可直接扩展 `Links.cs`。新增测试组时同步登记到 [ParserChecks.cs](../../tests/Parsers/Cases/ParserChecks.cs)。测试只使用本地数据。
4. 从仓库根目录运行目标组，再运行全部测试。桌面程序的 `--check` 也会执行这些样例。

```powershell
dotnet run --project tests/Parsers -c Release -- --list
dotnet run --project tests/Parsers -c Release -- Links Douyin
dotnet run --project tests/Parsers -c Release
```

发布时保留 `FlyBox.Parsers.dll`。各平台共用这个库，跟随主程序一起验签和更新。独立编译不涉及下载或加载第三方脚本。
