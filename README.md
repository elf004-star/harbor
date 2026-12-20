# Harbor · 热点管家

Harbor 是一款 Windows 移动热点管理工具。在电脑上开启系统自带的移动热点后，你可以查看每台设备的网速和流量，限制带宽，分配上网名额，或为常用设备保留固定 IP。

## 设备管理

| 目标 | 操作 |
| --- | --- |
| 找出哪台设备占用带宽 | 在「在线」列表中按下载或上传速度排序，点击设备查看今日和累计流量。 |
| 给一台设备限速 | 点击设备，在「速度上限」中选择「自定义」。例如，填入 `5` 表示该设备上传和下载合计限速 5 Mbps。 |
| 让工作电脑优先上网 | 将它的「上网优先级」设为「高」，再到「管理设置」调整同时上网名额。保存前可预览等待名单。 |
| 让设备每次连接都用同一个 IP | 打开「固定 IP」，选择「用当前 IP」或输入空闲地址。设备需使用 DHCP，换地址后请重连或等待续租。 |

**上网名额和 Wi-Fi 连接位是分开的。** 例如，6 台设备已连接热点，名额设为 5 时，优先级高的先上网，同级按接入顺序排队。暂停其中一台正在上网的设备后，等待的设备就能上网。此时 6 台设备仍占用 6 个 Wi-Fi 连接位。

## 从源码运行

### 准备环境

- Windows 11 x64、.NET Framework 4.8 和 Microsoft Edge WebView2 Runtime。
- 流量计量、限速和固定 IP 需要 [Windows Packet Filter x64](https://github.com/wiresock/ndisapi/releases/tag/v3.6.2) 驱动。项目使用的版本为 3.6.2.1，驱动需绑定到热点使用的 Microsoft Wi-Fi Direct 虚拟网卡。

### 构建和启动

在 PowerShell 中运行以下命令。如果已经下载源码，直接在仓库根目录从第三行开始。

```powershell
git clone https://github.com/elf004-star/harbor.git
Set-Location -LiteralPath harbor
.\build.ps1 -Test
.\Harbor.exe
```

[构建脚本](build.ps1) 首次运行时会从 NuGet 下载并校验 [WebView2 SDK 1.0.4402.50](https://www.nuget.org/packages/Microsoft.Web.WebView2/1.0.4402.50)。加上 `-Test` 会先运行[自动化测试](tests/Checks.cs)，通过后在仓库根目录生成 `Harbor.exe`。重新编译前请先退出程序。

### 首次连接

1. 在 Windows「设置 → 网络和 Internet → 移动热点」中开启网络共享。
2. 让手机或其他设备连接该热点。面板每 2 秒刷新设备列表，每秒更新网速。
3. 确认面板底部显示「实时计量中」。如果显示「计量未启动」，请检查热点状态和驱动绑定。刚安装驱动后若共享中断，可关闭再开启移动热点。

## 规则和数据

- **关闭窗口**后，Harbor 会在系统托盘继续运行。双击托盘图标可重新打开面板。选择「管理设置 → 退出程序」会停止计量并解除控制。
- Harbor 按 **MAC 地址**识别设备。设备更换随机 MAC 后会产生新记录，需要重新设置规则。
- **设备记录和规则**保存在当前账户的 `%LOCALAPPDATA%\HarborHotspot\devices.json`。下次启动时会自动加载，程序退出期间的流量无法补计。

## 常见问题

### 固定 IP 显示「待续租」或「地址冲突」怎么办？

「待续租」表示设备仍在用旧地址。确认设备通过 DHCP 自动获取地址，重新连接热点或等待续租，直到状态变为「已匹配」。如果显示「地址冲突」，请换用热点网段内的其他空闲地址。手动设置了静态 IP 的离线设备可能无法被检测到。

### 为什么面板流量和运营商账单不同？

Harbor 在热点网卡上统计收发字节，包含帧头和局域网通信，跳过地址分配、邻居发现等管理帧。今日流量按电脑本地日期切换。驱动不可用或设备尚未被识别时的流量无法补计。

### 如何校验或卸载驱动？

用 PowerShell 的 `Get-FileHash -LiteralPath '安装包路径' -Algorithm SHA256` 校验下载的文件。项目使用的 Windows Packet Filter 3.6.2.1 x64 MSI 的 SHA-256 为 `9c388c0b7f189f7fa98720bae2caecf7d64f30910838b80b438ecf8956b8502c`。

卸载前先退出 Harbor，再到 Windows「设置 → 应用 → 已安装的应用」中卸载 Windows Packet Filter x64。
