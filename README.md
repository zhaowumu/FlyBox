# FlyBox

Windows 桌面工具箱。启动 FlyBox.exe 后只显示桌宠和托盘图标。点击桌宠或托盘图标，即可截图、录屏、下载媒体、打开网络管理中心或更改偏好。拖动桌宠可调整位置。隐藏桌宠后可从托盘重新显示。

## 安装与自动更新

### 本地 MSI 安装包

双击 Windows x64 安装包，输入完整安装路径（例如 `D:\Apps\FlyBox`）或点击“浏览”选择文件夹。点击“下一步”核对目录，再点击“安装”。安装包内含 .NET 运行时，仅为当前用户安装。更改安装目录不影响个人偏好和截图的保存位置。

本地 MSI 版请使用新版 MSI 升级。同版本安装包可用于修复或卸载。下文的自动安装和回退功能需要正式绿色版的签名清单。

### GitHub 正式绿色版

从 [GitHub 正式版](https://github.com/zhaowumu/FlyBox/releases/latest) 下载 **FlyBox-win-x64.zip**，完整解压到当前用户可写的独立目录，运行 FlyBox.exe。需要 Windows x64 和 [.NET 10 桌面运行时](https://dotnet.microsoft.com/download/dotnet/10.0)。v1.1.0 是首个支持更新的版本。更早的版本请先退出，再手动解压新版。不要单独移动 EXE 或修改签名清单和程序文件。

进入“偏好设置 → 软件更新”，可以查看当前版本、上次检查时间、更新日志并手动检查。默认启动约 30 秒后检查，成功后间隔 24 小时，网络异常时稍后静默重试。自动检查、自动下载、空闲安装可分别关闭。更新使用系统网络代理，无需登录 GitHub。

安装时关闭工具窗口，结束录屏、回放、媒体队列（含暂停任务）和全机流量统计。自动安装还要等待键鼠空闲 90 秒。重启会重置本次会话流量计数。偏好、下载历史和工具引擎存放在用户目录中，升级时保留。关闭自动安装后，可在更新页点击“重启并安装”。

客户端从正式版读取签名的 FlyBox-release.json，验证版本、大小及下载包 SHA-256。解压时限制路径和大小，安装前再次核对 FlyBox.update.json 的签名和各文件哈希。程序目录下的 .flybox-update 保存待安装文件和版本备份，请勿手动修改。替换失败或新进程未发出启动确认时尝试自动恢复。升级成功后可在设置中回退一次，已回退的版本不会再次自动安装。若遇断电或磁盘故障，可重新解压官方包恢复。

## 外观和快捷键

点击工具盒右上角的滑杆图标，或运行 `FlyBox.exe --settings`。默认深色，切换深浅色会立即更新已打开的窗口并记住选择。桌宠、复制链接提示、关闭窗口后继续监测和截图自动保存也可在这里开关。各工具的设置页都能打开偏好设置。

点击快捷键输入框后按下组合，或手动输入键名。使用 Ctrl 或 Alt，可加 Shift，搭配字母、数字或 F1–F24。Delete 清空，点击“保存快捷键”应用。重复组合和新键被占用时会提示，并保留当前键位。“恢复默认键位”只改输入框，确认保存后生效。

| 功能 | 默认快捷键 |
| --- | --- |
| 区域截图 | Alt+A |
| 打开录屏面板或结束普通录制 | Ctrl+Alt+F8 |
| 暂停或继续录制 | Ctrl+Alt+F9 |
| 保存即时回放 | Ctrl+Alt+F10 |
| 媒体下载、网络管理中心 | 默认不占用快捷键，可分别指定 |

## 媒体下载

点击桌宠或托盘里的“媒体下载”，也可以运行 `FlyBox.exe --media`。把公开作品的分享文案或链接粘进输入框，点击“开始解析”或按 Ctrl + Enter。一次最多接受 20 条去重后的链接。确认作品、勾选项目、选择格式后点击“下载所选”。仅下载有权保存的公开内容。

默认开启复制链接提示。复制支持的平台作品链接、分享文案或常见视频直链后，当前屏幕右下角会显示一张小卡片。点击“立即下载”后，单个视频按最佳可用画质导出 MP4，单张图片保存为 JPG。点击“选择格式”可先查看结果。一次复制多条链接或作品含多个项目时，需手动勾选确认。主站首页、搜索页和普通网页不触发提示。短链和帖子是否含有媒体，需联网解析后才能确认。

提示不会抢占输入焦点，点击“忽略”或 10 秒不操作即关闭，鼠标悬停时暂停倒计时。连续复制以最新内容为准。截图、录屏或即时回放期间不提示。可在“媒体下载 → 引擎与设置”关闭“复制作品链接后提示下载”，立即停止监听，仍可手动粘贴。

点击“更多站点”查看额外支持的平台。实际可用性取决于网页是否公开、网络和本机引擎版本。

- **推特（X）** 支持 x.com、twitter.com 和移动版帖子链接。同帖多个视频按序号显示，可单独勾选。带 /video/2 的链接只解析第二个视频。引擎提供视频 ID 时，整帖和单条链接按同一个视频去重，下载后再次核对 ID。无声视频可导出 MP4 或 GIF。
- **Telegram（电报）** 右键公开频道中的视频，选择“复制消息链接”。支持 `t.me/频道名/消息编号`、网页版 `/s/` 分享链接和 `telegram.me`。同一组的公开视频可分别勾选，带 `?single` 时只取指定视频。下载时按频道和消息编号去重并校验视频编号。画质上限在导出时处理。只解析无需登录即可在网页播放的视频，不读取本机 Telegram 账号。私密群、邀请链接和评论链接不触发提示。公开文字消息也可能提示，确认后才能判断是否含有视频。
- **其他站点** 支持识别 Pornhub 单个视频的播放页、分享链接和嵌入页，以及 XVideos、XNXX、xHamster、TikTok、Instagram、Reddit 和 Vimeo 的常见作品链接。复制提示和诊断摘要对上述四个成人站点隐藏站名。解析窗口、文件名及下载历史仍可能显示作品信息。请遵守网站访问条件，仅处理有权保存的内容。遇到登录、年龄验证、地区限制或 DRM 时，FlyBox 不提供绕过功能。

- **平台** 抖音、快手、小红书优先尝试公开分享页，按作品结构提取视频或图集。快手建议使用原始分享短链。小红书请保留完整分享参数。X、哔哩哔哩、YouTube、媒体直链等通过 [yt-dlp](https://github.com/yt-dlp/yt-dlp) 处理。支持情况随网页变化、链接时效、地区和登录要求而变化。仅识别到网站名称不代表作品可下载。暂不支持直播、私密作品和 DRM 内容。
- **引擎** 在“引擎与设置”中按需安装稳定版。稳定版和预览版均从官方 GitHub 发布页下载，匹配 SHA2-256SUMS 后替换，可回退一次。引擎保存在 %LOCALAPPDATA%\FlyBox\Engines。FFmpeg 与录屏共用，每次导出均会用它处理和检查成品。下载包不含这两个工具。部分 YouTube 链接还需要在 PATH 中安装 Node.js。空闲时不会常驻下载或转码进程。
- **导出** 支持 MP4、MP3、GIF 前 15 秒、JPG 封面。图集按图片分列，可逐张勾选，选择默认格式时保存为 JPG。画质上限仅用于 MP4，通用引擎选取符合条件的可用流，内置直链超出上限时缩放。默认保存到用户目录下的 Downloads\FlyBox，可更换目录。
- **队列** 同时最多运行两个任务。关闭窗口会保留队列并继续下载，退出 FlyBox 会取消未完成任务。暂停时尽量保留通用引擎的部分下载，直链和不支持断点续传的来源继续时从头下载。历史最多 200 条，只存任务标识、成品路径、格式和时间。相同链接、序号、格式和画质在同一目录中已有成品时跳过。清空历史不删除文件。
- **网络与隐私** 默认跟随系统代理，也可指定本机 HTTP 代理或直连。直连仍受 TUN 影响。复制提示开启时，仅响应 Windows 剪贴板变更通知，在本机筛选新复制的文本，跳过标记为禁止记录的内容。不会读取已有剪贴板历史、保存复制记录或抓取浏览器 Cookie。点击下载或解析前不会为链接联网。确认后只把识别到的链接交给对应网站和本机下载进程。遇到失败，可在设置页复制本次诊断摘要给维护者。摘要不含链接、标题、文件路径或登录信息。

## 截图

截图默认使用 Alt+A。这个默认组合可与微信沿用原来的使用习惯，先注册到它的程序负责截图。微信已占用时，FlyBox 显示“未接管”，仍可点击“区域截图”。启动时截图键被占用，或恢复默认 Alt+A 后键位被占用时，FlyBox 每 3 秒重试一次，成功后停止。清空截图键并保存即可停止接管。

拖选区域后复制到剪贴板。松开鼠标时按住 Shift 可同时保存 PNG。在偏好设置里可开启自动保存到图片文件夹下的 FlyBox 目录。右键或 Esc 取消。

## 屏幕录制

在工具箱选择“屏幕录制”，或运行 `FlyBox.exe --record`。默认快捷键 Ctrl + Alt + F8 打开录制面板，普通录制中再次按下结束并保存。Ctrl + Alt + F9 暂停或继续，Ctrl + Alt + F10 保存最近的回放。快捷键页可以更改组合并检测占用，留空表示禁用。若被其他程序占用，请使用面板和悬浮控制条。

- **选择目标** 支持单屏全屏、在一块屏幕内拖选区域、指定窗口。请在窗口列表中选择可见的目标。录制时隐藏桌宠，控制条可拖动，Windows 支持时排除控制条。关闭或最小化目标窗口会结束录制。受保护窗口可能无法捕获。拖选时按 Esc 取消。
- **画质** 设定 720p、1080p、1440p 或 2160p 上限，保持比例并按偶数像素输出。支持 24、30、60 FPS，实际效果取决于设备和画面。MP4 使用 H.264，优先 NVENC、QSV、AMF，普通录制支持 CPU 回退。GIF 无声，导出为 12 FPS、最大宽度 960 像素，建议只录短片。
- **声音** 默认静音，可以选择默认播放设备的系统声音、默认麦克风或混音。录制窗口时系统声音仍包括其他应用的声音。暂停会停止当前编码和音频输入，继续时重新开启。录制过程中切换系统设备可能中断录制。
- **即时回放** 每次需主动开启，不随 FlyBox 启动。开启时持续捕获和编码，占用显卡、内存和磁盘写入。最高 1080p / 30 FPS，可选最近 30 或 60 秒。以约 2 秒的压缩片段循环覆盖，另留三个分段轮换。保存时取已写完的部分，最近约 2 秒可能尚未进入回放。关闭回放会清除未保存的缓存。为避免意外增加 CPU 负担，硬件回放失败后只有手动勾选软件编码才会使用 CPU。
- **文件** 默认保存到系统“视频”目录下的 FlyBox 文件夹，可更改目录。录制历史从当前目录读取，支持双击播放。临时片段位于 `%LOCALAPPDATA%\FlyBox\Recorder`。导出失败或程序异常退出后可能有未合并片段，普通录制可尝试用播放器打开 part 文件。请确保系统盘和保存目录有足够空间。

录屏需要支持 Windows Graphics Capture 的 Windows 环境、带 `gfxcapture` 滤镜和 H.264 编码器的 FFmpeg 完整版。测试使用 Gyan FFmpeg 8.1.1。优先查找应用目录、PATH 和本机 WinGet 安装位置。缺失时可以点击录屏页面的安装按钮，或将可信的 ffmpeg.exe 放在 FlyBox.exe 旁。FFmpeg 独立安装，未打入应用压缩包。

## 网络管理中心

从工具箱打开，或运行 `FlyBox.exe --network`。再次运行会唤起已有实例。打开窗口时每 2 秒采样，关闭后默认每 10 秒采样。可在“监测与设置”取消后台监测。桌宠右下角的状态点可以显示异常和提醒，悬停查看速率、系统代理和最近一次采样时间。

- **网络总览** 展示活动的带网关以太网和 WLAN 接口的合计速率、最近 60 次采样趋势及应用排行。存在多个网关、虚拟网卡或转发时，接口计数可能重叠。颜色反映已知冲突或数据可见性，不代表互联网一定可用。
- **应用流量** 支持搜索和按上传、下载、总速率或累计流量排序。从总览或流量列表双击应用可查看该应用的流向。点击返回按钮或按 Esc 回到原列表，点击“查看全部流向”可取消应用筛选。累计数据只在内存中保存，启动监测、恢复监测或切换统计来源后重新计算。“—”表示未取得该应用的计数。
- **应用流向** 选择一行查看应用、入口、策略组与最终出口。DIRECT 表示这条连接由内核选择直连。可选按域名展开，默认不显示。入口和出口可以分别确认，不能通过本机端口推断最终节点。
- **网站连通性诊断** 选择 YouTube、ChatGPT、GitHub、Google 或输入一个公网域名，点击“开始诊断”。自定义链接只取域名并检测 HTTPS 首页，忽略路径、查询参数和片段。请求不带浏览器 Cookie，不跟随网页重定向。YouTube 分开测试首页、缩略图和视频分发入口。分发入口返回 404 也说明 HTTPS 可达，无法保证具体视频可播放。
- **冲突诊断** 检查本地代理端口、客户端并存、其他代理进入 TUN、多个隧道网卡和 IPv4 路由抽样。其他代理自身的连接进入 TUN 时，单独列出直连和选择代理节点的数量。无法确定上下游对应关系时，仅提示可能串联。环境变量只代表 FlyBox 启动时继承的设置。
- **异常记录** 连续两次采样出现或消失的异常与提醒会记录在本机，最多 100 条，支持清空。
- **监测与设置** 可调整后台监测、启停全机统计以及指定 clash-verge.exe 的启动路径。未指定时自动查找。未安装时可通过 WinGet 安装 ClashVergeRev.ClashVergeRev，或访问[官方发布页](https://github.com/clash-verge-rev/clash-verge-rev/releases/latest)。

### 统计范围与隐私

普通模式优先使用本机 verge-mihomo 命名管道。未接入时尝试当前用户的 Clash for Windows 本地接口。仅使用配置中指向 127.0.0.1 或 localhost 的控制端口，并核实本地连接的服务端进程。控制密钥只用于本机请求。只读查询 /configs 和 /connections，不修改系统代理、DNS 或路由。

网站诊断仅在手动启动时联网，关闭网络窗口会取消。结果来自 FlyBox 按 Windows 代理设置发起的本次请求，浏览器扩展或应用独立代理可能走其他路线。按源地址、端口、目标域名及连接类型匹配内核记录。若失败连接消失过快，可从 /rules 提取域名规则线索，明确标为推测。GeoSite、IP 和进程规则可能改变实际结果。

默认勾选“启用对照测试”。开启时将域名发往 Google 公共 DNS 查询 IPv4 地址，并在未检测到隧道时尝试不经应用代理访问网站，目标站可能看到本机网络出口 IP。若直连失败且公共解析结果不同，会保留原域名和 TLS 校验，用公共地址复测。仅地址不同不足以判断 DNS 故障。启用时预设网站还可使用 /proxies 和节点延迟接口复核当前节点，出现故障时尝试同组其他节点，不主动切换策略。自定义域名不发送给其他候选节点。取消勾选后仅测试当前系统路径并查看本机 DNS 及规则。复制摘要只包含域名、响应、结论和建议，不含节点名称或网址参数。

使用 FlyBox.exe --check-sites .check\site-live 可以执行 YouTube 联网诊断，在对应目录生成 sites.txt 和 live.png。该本地测试报告包含解析地址和节点名称，对外分享建议使用界面里的“复制摘要”。

普通模式按代理连接 ID 的收发字节增量估算，结合 Windows TCP、UDP 端口归属识别应用。首次看到已有连接时建立基线。两次采样间结束的短连接可能漏计，无法唯一匹配时会显示“进程未知”。未匹配的 TCP 不代表直连。两个客户端并存时只取一个控制接口的计数。

可选全机统计使用 Microsoft TraceEvent 读取 Windows ETW 网络事件。点击“开启全机统计”后仅采集器申请管理员权限，按进程汇总非回环 TCP / UDP 收发字节，不记录通信内容。代理转发也可能计入代理进程，应用累计值不能相加作为网卡总量。取消授权或采集失败时回到普通模式。此开关不跨进程重启保留，退出 FlyBox 或停止监测时关闭采集器。

偏好在 %LOCALAPPDATA%\FlyBox\preferences.json，事件在同目录的 network-events.json。事件只保存时间、级别与简要标题，不保存域名、应用连接明细或订阅。

## 抠图、高清超分与序列帧工坊

从工具箱打开“智能抠图”，提供纯本地离线的图片抠图、高清超分、视频抠图、2D 游戏序列帧工坊、模型管理与运行环境管理。

- **图片抠图**：支持拖入、选图或 `Ctrl+V` 粘贴截图，支持棋盘格 / 纯黑 / 纯白 / 绿幕预览底色、滚轮缩放（`100% ~ 2000%`）与拖动平移、`1:1` 原始像素查看、原图对比、复制透明 PNG、另存为 PNG，并可一键“送去超分”。
- **高清超分**：内置 4 款免登录开源 ONNX 极速超分模型（**RealPLKSR 4×**、**RealPLKSR 2×**、**SPAN 4×**、**UltraSharp V2 4×**），支持透明 PNG 保 Alpha 通道放大（前景 RGB 外扩消除半透明黑边）、`4× → 2×` 超采样锐利输出、左右滑动实时对比、滚轮缩放与平移、`1:1` 像素检视、一键“送去抠图”，并附带 RunningHub 云端超分工作流（VOSR2 / Kandinsky2 / SeedVR2 三合一）快捷跳转入口。
- **视频抠图**：支持导入 MP4 / WebM / MOV / MKV / GIF，导出透明 WebM（VP9+Alpha）、绿幕 MP4、透明 WebP 动图或透明 GIF，并可一键“送入序列帧工坊”。
- **2D 序列帧工坊（三步向导流）**：
  - **① 选片段与区域**：原视频即时播放预览，支持鼠标拖选人物区域（ROI）与“自动框选”，支持可拖拽双把手区间轨道、首尾叠影对照与“找循环点”。
  - **② 抠图精修与删帧**：抠图后自动进入左右滑动对比，支持单帧勾选剔除、隔帧抽半与“往返回收”，提供保持相对位移（长武器/跳跃/非人形）与脚底居中两种对齐方式、脚底落点标定（`footX, footY`）、边缘绿幕溢色抑制（不伤内部绿色）及边缘收缩去边（`0~3px`）。
  - **③ 拼图预览与导出**：实时预览整张雪碧图网格与循环动画小窗，支持非正方形自动紧裁（`≤768px` / `≤512px` / 原尺寸或宽幅预设）与 `4096×4096` 纹理安全检测，可一键导出 DollGame 图集 + `combat-actions.json`（含初始 `rig` 并自动合并多动作）、Phaser 3 Atlas、PNG 序列帧及 Phaser 加载代码。
- **模型管理**：精选 5 款高精度开源 ONNX 抠图模型 + 4 款高清超分 ONNX 模型按需下载，支持按功能标签（`图片抠图`、`视频抠图`、`序列帧`、`超分放大`、`精细发丝`、`已就绪`）筛选：
  - **BEN3 · DINOv3 旗舰**（约 414 MB）：适合动漫/2D 游戏角色、复杂前景与序列帧，建议启用 NVIDIA CUDA。
  - **BEN2 · 高精发丝**（约 213 MB）：体积小速度快，CUDA 与 DirectML 均原生流畅，适合视频批量抠图。
  - **RMBG-2.0 · 商业级通用**（约 977 MB）：主体前景分离稳健，适合真人照片、2.5D 立绘与商品。
  - **BiRefNet Matting · 发丝薄纱**（约 897 MB）：连续 Alpha Matting 专精，适合细发丝、薄纱蕾丝与半透明飘带。
  - **BiRefNet Massive · 全能顶配**（约 928 MB）：海量数据集顶配版，适合非人形怪物、长武器与复杂背景。
  - **RealPLKSR 4× / 2×**、**SPAN 4×**、**UltraSharp V2 4×**：轻量级极速本地 ONNX 超分模型，支持分块推理与透明图无黑边放大。
- **运行环境与不占 C 盘存储**：便携绿色版默认将模型与 CUDA 运行库存放在软件根目录下的 `Data` 文件夹（升级时不删除），也可在“运行环境”页自定义目录或指定复用电脑中已有的 CUDA/cuDNN 目录。NVIDIA 显卡支持一键下载精简 CUDA 12 + cuDNN 9 + ONNX CUDA 运行库；无 CUDA 时自动走 Windows DirectML；关窗 60 秒自动卸载释放显存。

## Civitai 画廊与桌宠角色互动卡

- **Civitai.red 画廊**：支持拉取并缓存关注列表、API Key 验活，在图库目录维护单文件 SQLite 数据库（`flybox.db`），支持画师极速追更与全量补齐并发下载。
- **桌宠角色互动卡**：右键桌宠弹出悬浮互动卡，支持本地图库随机逛、移入回收站并标记忽略、星级评分与标签管理、创建虚拟角色档案与切换桌宠形象。

## 工程结构

用 .NET 10 SDK 打开 [FlyBox.slnx](FlyBox.slnx)。解决方案包含 Windows 桌面应用、独立解析器类库和离线测试程序。桌面应用和测试程序都引用解析器库，解析器库不依赖 WPF。

| 目录 | 维护内容 |
| --- | --- |
| [src/FlyBox](src/FlyBox/) | 应用入口、托盘和功能调度 |
| [Shell](src/FlyBox/Shell/) · [Settings](src/FlyBox/Settings/) · [Themes](src/FlyBox/Themes/) | 桌宠和工具箱、偏好和快捷键、深浅主题 |
| [Features/Network](src/FlyBox/Features/Network/) | 网络管理窗口、数据来源 `Providers`、流量统计 `Traffic` 和网站诊断 `Diagnostics` |
| [Features/Screenshot](src/FlyBox/Features/Screenshot/) · [Features/Recording](src/FlyBox/Features/Recording/) | 截图、录屏和即时回放 |
| [Features/Media](src/FlyBox/Features/Media/) | 下载窗口、剪贴板提示、网络请求、引擎管理、队列和导出 |
| [Features/Cutout](src/FlyBox/Features/Cutout/) | 抠图、高清超分与 2D 序列帧工坊、ONNX/CUDA/DirectML 推理引擎、雪碧图拼合与运行环境管理 |
| [Features/Civitai](src/FlyBox/Features/Civitai/) · [Features/Companion](src/FlyBox/Features/Companion/) | Civitai 画廊与 SQLite 图库同步、桌宠右键角色互动卡 |
| [src/Parsers](src/Parsers/) | 按平台分目录维护链接规则、分享页和媒体信息解析，详见[维护说明](src/Parsers/README.md) |
| [Platform/Windows](src/FlyBox/Platform/Windows/) · [Assets](src/FlyBox/Assets/) | Windows 窗口操作、FFmpeg 定位、图标和应用清单 |
| [Updates](src/FlyBox/Updates/) | 检查版本、验签、安装及回退 |
| [tests/Parsers](tests/Parsers/) · [tests/SelfTests](tests/SelfTests/) | 独立解析器测试和桌面应用自检 |
| [tools](tools/) · [.github/workflows](.github/workflows/) · [releases](releases/) | 签名打包、自动发布流程和版本说明 |

开发时从仓库根目录执行下方命令。`bin` 和 `obj` 是编译输出，`.check` 存放自检结果，`dist` 留给正式打包。请勿将本地构建覆盖到正在使用的绿色版目录。

## 构建与验证

在 Windows x64 上使用 .NET 10 SDK 运行 `.\installer\Build.ps1`，可以生成支持选择安装目录的自包含 MSI，输出到 `dist` 目录。首次构建会将 WiX 下载到项目的 `.check\tools` 目录。

正式发布使用 [release.yml](.github/workflows/release.yml)。推送形如 v1.1.0 的三段式版本标签后，GitHub Actions 在 Windows 构建、自检、签名并发布 ZIP 和版本清单。普通分支提交不发布。可在 releases/ 下添加与标签同名的 Markdown 更新说明。签名使用仓库 Actions Secret `FLYBOX_RELEASE_KEY`（ECDSA P-256，PKCS#8 Base64），私钥不可提交。只允许受信任的维护者修改发布流程和推送正式标签。更换公钥需先用旧密钥发布过渡版本。普通本地构建不带签名，不能直接安装更新。

在程序目录运行 `FlyBox.exe --verify-package` 可验证本地签名包，退出码 0 表示通过。运行 `FlyBox.exe --check-release .check\release` 会下载正式版到独立目录并验签，结果见 release.txt，不替换当前程序。

需要 Windows x64 和 .NET 10 桌面运行时。使用支持 .NET 10 的 SDK 构建，首次还原需从 NuGet 获取 Microsoft.Diagnostics.Tracing.TraceEvent、NAudio.Wasapi 及依赖。分发时请保留整个发布目录。

```powershell
dotnet build FlyBox.slnx -c Release
dotnet publish src/FlyBox/FlyBox.csproj -c Release -o obj\Preview\FlyBox
Start-Process .\obj\Preview\FlyBox\FlyBox.exe -WindowStyle Hidden -ArgumentList '--check .check' -Wait
Get-Content .check\checks.txt
Start-Process .\obj\Preview\FlyBox\FlyBox.exe -WindowStyle Hidden -ArgumentList '--check-network .check\snapshot.txt' -Wait
Get-Content .check\snapshot.txt
```

第一项测试使用模拟数据生成界面预览。第二项测试读取本机当前状态并写入汇总计数，无法读取任一代理连接列表时返回 2。

录屏自检可运行 `FlyBox.exe --check-recorder .check\capture`。该测试会创建一个独立的动态窗口，按窗口句柄录制并使用合成音频，在指定目录生成测试 MP4、GIF 和回放文件，不录桌面或麦克风。

### 解析器回归测试

只修改解析器时，可单独编译和运行[离线样例](tests/Parsers/Cases/)。省略组名时运行全部，传入 `--list` 可列出组名。`Links` 覆盖通用链接规则。

```powershell
dotnet build src/Parsers/FlyBox.Parsers.csproj -c Release
dotnet run --project tests/Parsers -c Release
dotnet run --project tests/Parsers -c Release -- Douyin Twitter
```

`FlyBox.Parsers.dll` 随主程序发布，纳入同一份签名清单。内置平台规则变更随 FlyBox 升级生效。外部 yt-dlp 引擎仍可单独更新、回退。应用本身不调用云端 AI，也不会自动修改或运行新的解析脚本。

普通自检包含离线页面样例和媒体界面渲染。以下额外测试使用本机安装的 yt-dlp 和 FFmpeg，测试输出保存在指定目录中。

```powershell
Start-Process .\obj\Preview\FlyBox\FlyBox.exe -WindowStyle Hidden -ArgumentList '--check-media .check\media local' -Wait
Get-Content .check\media\local.txt
Start-Process .\obj\Preview\FlyBox\FlyBox.exe -WindowStyle Hidden -ArgumentList '--check-media .check\media providers' -Wait
Get-Content .check\media\providers.txt
Start-Process .\obj\Preview\FlyBox\FlyBox.exe -WindowStyle Hidden -ArgumentList '--check-media .check\media public' -Wait
Get-Content .check\media\public.txt
```

local 使用本机回环端口和合成音视频，检查 HLS 分段合并、无声视频、视频 ID、导出格式、队列操作、历史、取消和清理。providers 使用本机引擎离线匹配成人站点的虚构样例，并联网对比公开 X 多视频帖子和单条链接的元数据。public 会访问官方发布页，在隔离目录验证引擎更新与回退，下载 W3C 的 Sintel 测试片段和 Blender 开放影片封面，并对多平台公开样例只做元数据检查。LIVE 表示读到了作品字段，LIMIT 表示外部样例受限或失效，两者都不代表完成了视频下载。
