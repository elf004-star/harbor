# Harbor · 热点管家

Harbor 是一款 Windows 移动热点管理工具。你可以让它在登录后自动开启系统热点，查看每台设备的网速和流量，限制带宽，分配上网名额，或为常用设备保留固定 IP。

## 下载和运行

在 [GitHub Releases](https://github.com/elf004-star/harbor/releases/latest) 下载 [Harbor.exe](https://github.com/elf004-star/harbor/releases/latest/download/Harbor.exe)，保存到固定目录。按下方[环境要求](#准备环境)准备好运行环境和驱动，双击程序后按[首次连接](#首次连接)开启热点。

程序未做代码签名。要核对下载内容，请同时下载同一版本的 `Harbor.exe.sha256`，在下载目录打开 PowerShell 运行以下命令。

```powershell
$expected = (Get-Content -LiteralPath .\Harbor.exe.sha256 -Raw).Split(' ')[0]
if ((Get-FileHash -LiteralPath .\Harbor.exe -Algorithm SHA256).Hash -ne $expected) {
    throw 'Harbor.exe SHA-256 校验失败'
}
```

### 准备环境

- Windows 11 x64、.NET Framework 4.8 和 Microsoft Edge WebView2 Runtime。
- 流量计量、限速和固定 IP 需要 [Windows Packet Filter x64](https://github.com/wiresock/ndisapi/releases/tag/v3.6.2) 驱动。项目使用的版本为 3.6.2.1，驱动需绑定到热点使用的 Microsoft Wi-Fi Direct 虚拟网卡。

## 设备管理

| 目标 | 操作 |
| --- | --- |
| 找出哪台设备占用带宽 | 在「在线」列表中按下载或上传速度排序，点击设备查看今日和累计流量。 |
| 给一台设备限速 | 点击设备，在「速度上限」中选择「自定义」。例如，填入 `5` 表示该设备上传和下载合计限速 5 Mbps。 |
| 自动设置陌生设备的速度上限 | 在「管理设置 → 陌生设备的速度上限」中选择「不限速」（初始设置）、「自定义」（预填 0.2 Mbps）或「暂停上网」。热点关闭时也可以保存。 |
| 让工作电脑优先上网 | 将它的「上网优先级」设为「高」，再到「管理设置」调整同时上网名额。保存前可预览等待名单。 |
| 让设备每次连接都用同一个 IP | 打开「固定 IP」，选择「用当前 IP」或输入空闲地址。设备需使用 DHCP，换地址后请重连或等待续租。 |

**上网名额和 Wi-Fi 连接位是分开的。** 例如，6 台设备已连接热点，名额设为 5 时，优先级高的先上网，同级按接入顺序排队。暂停其中一台正在上网的设备后，等待的设备就能上网。此时 6 台设备仍占用 6 个 Wi-Fi 连接位。

## 从源码运行

在 PowerShell 中运行以下命令。如果已经下载源码，直接在仓库根目录从第三行开始。

```powershell
git clone https://github.com/elf004-star/harbor.git
Set-Location -LiteralPath harbor
.\build.ps1 -Test
.\Harbor.exe
```

[构建脚本](build.ps1) 首次运行时会从 NuGet 下载并校验 [WebView2 SDK 1.0.4402.50](https://www.nuget.org/packages/Microsoft.Web.WebView2/1.0.4402.50)。加上 `-Test` 会先运行[自动化测试](tests/Checks.cs)，通过后在仓库根目录生成 `Harbor.exe`。重新编译前请先退出程序。

## 首次连接

1. 在 Windows「设置 → 网络和 Internet → 移动热点」中开启网络共享。
2. 让手机或其他设备连接该热点。面板每 2 秒刷新设备列表，每秒更新网速。
3. 确认面板底部显示「实时计量中」。如果显示「计量未启动」，请检查热点状态和驱动绑定。刚安装驱动后若共享中断，可关闭再开启移动热点。

### 登录后自动启动

在「管理设置」中分别选择以下选项，点击「保存设置」。热点关闭时也可以设置。

- **登录后自动开启移动热点**。登录 1 分钟后，Harbor 在后台尝试开启热点，之后每个整点检查一次。手动关闭热点后，下次检查会重新开启。上网网卡变化时，Harbor 会重启共享，连接的设备可能短暂断线。
- **登录后自动启动管理面板**。登录后 Harbor 在系统托盘静默运行并开始计量，不弹出窗口。双击托盘图标可打开面板。如果在 v0.1.1 或更早版本中开启过此项，请先关闭并保存，再重新开启并保存。只开启热点自启时，后台检查会独立运行，流量计量和设备规则要等管理面板启动后才生效。

如果检测到当前账户的旧任务 `MobileHotspotWatchdog`，热点开关会显示为开启。点击「改用 Harbor」并保存，按系统提示授权停用旧任务。也可以直接关闭热点自启并保存，停用旧任务。原脚本保留在 `%USERPROFILE%\hotspot`。

两个选项使用当前账户的 Windows 计划任务，指向保存设置时的 `Harbor.exe`。移动程序前请先关闭相应选项，在新位置重新开启。后台检查日志位于 `%LOCALAPPDATA%\HarborHotspot\hotspot.log`。

## 规则和数据

- **关闭窗口**后，Harbor 会在系统托盘继续运行。双击托盘图标可重新打开面板。选择「管理设置 → 退出程序」会停止计量并解除控制。
- Harbor 按 **MAC 地址**识别设备。首次记录某个 MAC 地址时，自动套用陌生设备的速度上限。之后可单独修改该设备的设置，重连时仍会保留。更换随机 MAC 地址会被视为陌生设备。
- **设备记录和规则**保存在当前账户的 `%LOCALAPPDATA%\HarborHotspot\devices.json`。下次启动时会自动加载，程序退出期间的流量无法补计。上一次保存的内容备份在同目录的 `devices.json.bak`，记录损坏时自动从中恢复，损坏的文件另存为 `devices.json.bad-<时间>`。

## 常见问题

### 固定 IP 显示「待续租」或「地址冲突」怎么办？

「待续租」表示设备仍在用旧地址。确认设备通过 DHCP 自动获取地址，重新连接热点或等待续租，直到状态变为「已匹配」。如果显示「地址冲突」，请换用热点网段内的其他空闲地址。手动设置了静态 IP 的离线设备可能无法被检测到。

### 为什么面板流量和运营商账单不同？

Harbor 在热点网卡上统计收发字节，包含帧头和局域网通信，跳过地址分配、邻居发现等管理帧。今日流量按电脑本地日期切换。驱动不可用或设备尚未被识别时的流量无法补计。

### 如何校验或卸载驱动？

用 PowerShell 的 `Get-FileHash -LiteralPath '安装包路径' -Algorithm SHA256` 校验下载的文件。项目使用的 Windows Packet Filter 3.6.2.1 x64 MSI 的 SHA-256 为 `9c388c0b7f189f7fa98720bae2caecf7d64f30910838b80b438ecf8956b8502c`。

卸载前先退出 Harbor，再到 Windows「设置 → 应用 → 已安装的应用」中卸载 Windows Packet Filter x64。

## 构建和发布

[GitHub Actions](https://github.com/elf004-star/harbor/actions/workflows/harbor.yml) 在拉取请求、推送到 `main` 和推送 `v*` 标签时执行 `.\build.ps1 -Test` 和 `.\tests\PanelChecks.ps1`。通过后可在运行记录下载 `Harbor-win-x64` 构建产物，保留 7 天。

发布正式版时，更新 [AssemblyVersion](src/AssemblyInfo.cs) 为 `X.Y.Z.0`，并添加 `docs/releases/vX.Y.Z.md` 作为发布说明。等目标提交在 `main` 上通过检查后，给该提交打上 `vX.Y.Z` 标签并推送。工作流会重新测试和构建，检查标签与程序版本一致，再校验并发布该次构建的 `Harbor.exe`、`Harbor.exe.sha256` 和 `LICENSE`。

## 许可证

Harbor 采用 [MIT 许可证](LICENSE)。第三方组件保留各自的许可证和版权声明。
