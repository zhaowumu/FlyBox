# FlyBox

Windows 桌面工具箱。启动 FlyBox.exe 后只显示桌宠和托盘图标。点击桌宠或托盘图标，即可截图、打开网络管理中心或更改偏好。拖动桌宠可调整位置。隐藏桌宠后可从托盘重新显示。

## 截图

优先注册 Ctrl + Alt + A。快捷键被占用时会尝试 Ctrl + Alt + S 和 Ctrl + Alt + Q，实际组合见工具箱。拖选区域后复制到剪贴板。松开鼠标时按住 Shift 可同时保存 PNG。在偏好设置里可开启自动保存到图片文件夹下的 FlyBox 目录。右键或 Esc 取消。

## 网络管理中心

从工具箱打开，或运行 `FlyBox.exe --network`。再次运行会唤起已有实例。关闭窗口后停止采样，桌宠和截图继续工作。

- **应用流向** 每约 3 秒更新。顶部显示 Clash Verge Rev 模式、TUN 开关和当前用户的 Windows 手动代理或 PAC。速率按 Verge 累计收发字节的差值估算，覆盖其内核处理的流量。
- **查看出口** 搜索应用名、入口、节点或规则。同一应用可以出现多行。策略链从策略组指向出口，DIRECT 代表 Verge 为该连接选择了直连。打开“显示域名”即可按内核提供的目标域名展开，默认不显示。
- **冲突诊断** 检查本机端口无人监听、代理端口归属、代理进程进入其他 TUN、多个疑似隧道网卡和 IPv4 路由抽样。多个客户端并存本身不代表冲突。环境变量只代表 FlyBox 启动时继承的设置，其他程序可能不同。
- **客户端设置** 优先使用手动指定的 clash-verge.exe，否则从运行进程、安装记录及常用目录查找。路径只影响打开客户端的操作。点击“恢复自动查找”可清空自选路径。已有安装时禁止重复安装。
- **一键安装** 在未识别到客户端时，点击按钮通过 WinGet 从 winget 源安装 ClashVergeRev.ClashVergeRev。安装可能要求 Windows 授权。若 WinGet 不可用，可从同页打开 [官方发布页](https://github.com/clash-verge-rev/clash-verge-rev/releases/latest)。

### 怎样理解数据

FlyBox 使用本机 verge-mihomo 命名管道，只读查询 /configs 和 /connections，无需开放网络控制端口。订阅、节点选择、TUN、DNS 与分流规则都在 Clash Verge Rev 中管理。FlyBox 不运行代理内核，不修改系统代理或路由，不自动停止客户端。

应用名来自内核记录或 Windows IPv4/IPv6 TCP、UDP 端口归属。匹配不上或存在歧义时会保留“进程未知”。内核自身的连接单独标出。短连接可能在两次采样之间结束。关闭窗口后不再保留连接名缓存。

对 Clash for Windows 等其他客户端，只能识别可核实的代理入口。仅凭本地端口无法确认最终节点。勾选“含未匹配 TCP”可查看其余可见的外部 TCP 连接，未匹配不等于直连。应用流向是当前可观测连接的快照，不能作为全机无遗漏的审计记录。

FlyBox 把桌宠、截图偏好和手动选择的程序路径存入 %LOCALAPPDATA%\FlyBox\preferences.json。不保存访问域名、应用连接历史或订阅。

## 构建与验证

需要 Windows x64 和 .NET 10 桌面运行时。使用支持 .NET 10 的 SDK 构建。

```powershell
dotnet publish -c Release -o dist\FlyBox
Start-Process .\dist\FlyBox\FlyBox.exe -ArgumentList '--check .check' -Wait
Get-Content .check\checks.txt
Start-Process .\dist\FlyBox\FlyBox.exe -ArgumentList '--check-network .check\snapshot.txt' -Wait
Get-Content .check\snapshot.txt
```

第一项测试使用模拟数据生成界面预览。第二项测试读取本机当前状态并写入汇总计数，无法读取 Verge 连接列表时返回 2。
