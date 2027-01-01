# 设备电量 (Battery Display)

一个 Windows 桌面小工具：自动显示「已连接设备」的实时电量（蓝牙设备、USB 接收器无线设备等），常驻系统托盘，采用苹果风格界面与动效。

## 功能

**设备电量读取**
- **蓝牙 LE 设备**：已连接且实现标准电池服务（Battery Service `0x180F` / Battery Level `0x2A19`）的设备
- **经典蓝牙设备（耳机 / 音箱 / 手柄 / 键鼠等）**：WinRT `BluetoothDevice` 获取名称/MAC/连接状态/类型，电量读取 Windows PnP 属性 `DEVPKEY_Bluetooth_Battery`（与「设置 → 蓝牙和设备」显示的电量同源，由 HFP 1.8 HF Indicator 采集）；连接后数秒空窗期使用在线缓存；取不到电量的耳机仍列出并显示 `—`
- **标准 USB HID 电池设备**：任意品牌，只要 HID 描述符声明了标准电池用法（Generic Device Controls `0x06/0x20`、Digitizer `0x0D/0x3B`、Battery System `0x85`：`0x66` RemainingCapacity（mAh 时用 `0x67`/`0x83` 换算）、`0x65`、`0x64`、`0x01`），并读取充电状态（`0x44/0x45/0x46/0x47/0xD0/0x1D`），不装驱动即可读取
- **罗技无线 / 有线设备**：通过接收器（Unifying / Lightspeed / Bolt 等）的 HID++ 2.0 协议读取电量与充电状态（特性 `0x1004` / `0x1000`）并读取设备名（特性 `0x0005`），**不需要 Logi Options+ / G HUB**
- **雷蛇无线设备**：① 接收器 HID 直读（90 字节 Feature 报文，不依赖 Synapse，实时）；② 解析雷蛇 Synapse 4 日志作为兜底与分类信息（两者都有时以 HID 直读电量为准）
- **华硕 ROG 无线鼠标**：通过接收器 HID 报文直读（普通接收器与 ROG OMNI / SpeedNova 8K 接收器鼠标通道），**不需要 Armoury Crate**
- **2.4G 私有协议规则表**：内置数据驱动规则 + `%APPDATA%\BatteryDisplay\Rules.json` 热加载；只读规则默认启用并做取值合理性校验，写操作仅 `verified=true` 规则允许（最小间隔 ≥60 秒）；电量按 BAS 规范做「只降不升，除非充电」滤波；新增品牌只需加规则数据

**界面与交互**
- 设备卡片：类型图标（🖱 ⌨ 🎧 🎮 🔌）+ 设备名 + 电池图标 + 电量百分比；点击卡片可展开详情（品牌 / 型号 / 类型 / 连接方式 / 蓝牙地址）
- 电量分色：>60% 绿、20~60% 橙、<20% 红、未知灰（颜色随数值与配色方案变化）；充电中显示 ⚡
- 分类筛选：全部 / 鼠标 / 键盘 / 耳机 / 手柄 / 其它，切换时卡片错峰滑入滑出；刷新时已有设备原地更新、新设备滑入
- 每 60 秒自动刷新（底部状态栏左侧第一行显示「上次更新」时间，第二行左对齐显示当前版本号 `vX.Y.Z` 及其右侧的「检查更新」文字链接），右下角为「↻ 刷新」按钮与设置齿轮（刷新点击旋转 + 状态栏短暂高亮），也支持托盘菜单刷新
- 低电量提醒：设置里可开关「低电量通知」并选择阈值（低于 5% / 10% / 15% / 20%）；低于阈值时弹出通知；**每次启动应用后的首次刷新**凡低于阈值的设备必定提醒一次（多台合并为一条），运行中首次跌破阈值时每台提醒一次

**自动更新**
- 基于 GitHub Releases：启动 30 秒后自动检查一次，之后每 6 小时（自动检查间隔 ≥ 4 小时），也可从托盘右键菜单手动「检查更新」；发现新版本弹出确认窗口（标题显示新版本与当前版本、可滚动更新说明、[立即更新] [以后再说] [忽略此版本]）；下载中显示进度并可取消，SHA256 校验通过后由独立 `Updater.exe` 原地替换自身并重启
- 设置面板可开关「自动检查更新」（默认开启）；「忽略此版本」只对该版本号生效，发布更高版本后自动恢复提示；「以后再说」同版本 24 小时内不再自动打扰
- **v1.0.0 没有更新客户端**：已分发 v1.0.0 的用户需手动下载一次 `v1.1.0`，从 v1.1.0 起才具备自动同步能力
- 更新日志：`%LOCALAPPDATA%\BatteryDisplay\update.log`；更新时注册表设置与 `%APPDATA%\BatteryDisplay\Rules.json` 不丢失，开机自启路径保持有效

**系统托盘**
- 数字徽章图标：单设备 = 实心胶囊（颜色随电量绿/橙/红/灰）；多设备 = 白底蓝框数量徽章；无设备 = 灰框 0
- 悬停提示列出所有设备及电量
- 左键单击：在托盘图标上方弹出电量列表（上滑 + 淡入 + 微缩放动效）
- 右键单击：Telegram 风格紧凑圆角菜单（显示主窗口 / 刷新 / 检查更新 / 退出，带图标，淡入淡出，跟随主题，从隐藏图标右下侧弹出；有新版本时「检查更新」显示为「发现新版本」）
- 双击：显示主窗口；关闭主窗口只隐藏到托盘，不退出；程序单实例运行

**设置面板（右下角 ⚙）**
- iOS 分组列表风格：开机自启动（开关，开启后开机静默进托盘，带 `--autostart`）
- 低电量通知（开关，开启后显示「提醒阈值」：低于 5% / 10% / 15% / 20%）
- 自动检查更新（开关，默认开启；关闭后不再自动访问网络，手动「检查更新」仍可用）
- 主题：浅色 / 深色 / 跟随系统
- 深色背景（仅主题为深色时显示）：纯黑 / 深灰
- 毛玻璃（开关）：打开设置时模糊主内容、托盘弹窗半透明表面
- 配色：深蓝（苹果系统色）/ 浅蓝（Material 色）
- 主题切换带平滑过渡；全部设置持久化到注册表 `HKCU\Software\BatteryDisplay`

**诊断**
- 命令行 `BatteryDisplay.exe --probe-hid`：枚举本机所有 HID 接口（VID/PID、产品名、用法页、标准 HID 电池/充电详情、Input 快照、罗技 HID++ / 雷蛇 / ROG 原始回复）；输出规则表与 `Rules.json` 加载状态；对未知厂商页接口做只读 Feature 快照候选分析（疑似电量/充电位偏移）；列出 BTHENUM/BTHHFENUM 经典蓝牙 PnP 节点（实例ID、电量属性、pid=7 采样时间、ContainerId）。报告写入程序目录 `hid-probe.txt` 并弹窗提示后退出；不影响正在运行的实例

## 技术栈

- C# + WPF（.NET 8，`net8.0-windows10.0.19041.0`）
- 蓝牙：Windows WinRT API（`Windows.Devices.Bluetooth` / `Windows.Devices.Enumeration`）
- USB HID：SetupAPI 枚举 + `hid.dll`（`HidP_*`、Feature/Input Report、Overlapped 读写），无第三方库
- 托盘：WinForms `NotifyIcon`（自绘数字图标、托盘菜单与弹窗为自绘 WPF 窗口）
- 打包：单文件自包含 exe

## 环境要求

- Windows 10 / 11
- 编译需 .NET 8 SDK
- 运行时无需安装任何厂商驱动或控制软件（雷蛇 Synapse 可选，作为日志兜底；罗技不依赖 Logi Options+/G HUB；ROG 不依赖 Armoury Crate）

## 构建

```bash
dotnet build -c Debug

# 发布顺序：先发布独立更新器 Updater，再发布主程序（主程序会把 Updater/bin/publish/Updater.exe 内嵌为资源）
dotnet publish Updater/Updater.csproj -c Release -o Updater/bin/publish

# 发布单文件自包含 exe（编译产物统一输出到项目目录下的 BatteryDisplay/，见 Directory.Build.props）
dotnet publish -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o BatteryDisplay/release
```

## 使用

- 直接运行 `BatteryDisplay.exe`；关闭主窗口后常驻托盘
- 开机自启动：在设置面板开启（写入 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`，带 `--autostart` 参数只进托盘）
- 排查新设备：运行 `BatteryDisplay.exe --probe-hid`，查看生成的 `hid-probe.txt`

## 自动更新

本程序通过 GitHub Releases 获取新版本：启动 30 秒后自动检查一次（之后每 6 小时、间隔 ≥ 4 小时），也可在托盘右键菜单或主界面状态栏的「检查更新」链接手动检查（GitHub 匿名 API 限流时会提示预计恢复时间）；确认后后台下载、校验 SHA256、由独立更新器原地替换自身并重启，注册表设置与用户规则不受影响。

**发布新版流程**（维护者）：

1. 同步修改 `BatteryDisplay.csproj` 的四处版本号：`Version` / `AssemblyVersion` / `FileVersion` / `InformationalVersion`（例如 `1.2.0`）
2. 更新根目录 `RELEASE_NOTES.md` 的更新说明
3. 提交并推送 tag：`git tag v1.2.0 && git push origin v1.2.0`
4. GitHub Actions（`.github/workflows/release.yml`）自动校验 tag 与 `<Version>` 一致（不一致会失败），按「先发布 Updater → 再发布主程序（内嵌 Updater）」顺序构建，生成 `BatteryDisplay.exe` 与 `BatteryDisplay.exe.sha256` 并创建 Release

**本地手动发布兜底**（Actions 不可用时）：

```powershell
dotnet publish Updater/Updater.csproj -c Release -o Updater/bin/publish
dotnet publish -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o BatteryDisplay/release
$hash = (Get-FileHash BatteryDisplay/release/BatteryDisplay.exe -Algorithm SHA256).Hash.ToLower()
"$hash  BatteryDisplay.exe" | Set-Content -Encoding ascii BatteryDisplay/release/BatteryDisplay.exe.sha256
gh release create v1.2.0 BatteryDisplay/release/BatteryDisplay.exe BatteryDisplay/release/BatteryDisplay.exe.sha256 -F RELEASE_NOTES.md
```

> `gh` 需先 `gh auth login` 登录仓库所有者账号；`v1.0.0` 已发布，不要重发或覆盖；tag 与版本号只增不复用。

**联网说明**：仅在本机读取设备电量信息；只有在自动检查更新（默认开启，可在设置中关闭）或手动点击「检查更新」时连接 GitHub（`api.github.com` / `github.com` / `objects.githubusercontent.com` / `release-assets.githubusercontent.com`）获取版本信息，不上传、不采集任何个人数据。

**SmartScreen**：本程序暂未购买代码签名证书，首次运行或更新后 Windows SmartScreen 可能提示「已保护你的电脑」，点击「更多信息」→「仍要运行」即可。

## 历史版本与回滚

- 所有历史版本永久保留在 https://github.com/Pppp321587/BatteryDisplay/releases ，不会自动清理
- 指定版本直链格式：`https://github.com/Pppp321587/BatteryDisplay/releases/download/v<版本号>/BatteryDisplay.exe`
- 客户端只通过 GitHub API `/releases/latest` 获取最新版，**不会自动降级**；旧版需用户自行到 Releases 页下载
- 手动装回旧版后会被提示升级到最新版：可在升级提示中点「忽略此版本」，或在设置中关闭「自动检查更新」
- 本地回滚：程序目录下的 `BatteryDisplay.exe.bak` 保存最近一次更新前的版本，退出程序后把 `.bak` 改名为 `BatteryDisplay.exe` 即可恢复
- draft / prerelease 不会被 `/releases/latest` 返回，可用于发布测试版
- tag 与版本号只增不复用，保证每个历史版本都能精确下载

## 项目结构

```
App.xaml.cs                      # 入口：单实例、主题加载、托盘图标/菜单/弹窗、通知、--probe-hid
MainWindow.xaml(.cs)             # 主界面：设备列表、分类动画、设置面板、主题过渡
TrayMenuWindow.xaml(.cs)         # 托盘右键菜单（Telegram 风格圆角菜单）
BatteryPopupWindow.xaml(.cs)     # 托盘左键电量弹窗（带弹出动效）
UpdateDialogWindow.xaml(.cs)     # 发现新版本的确认/下载进度弹窗（跟随主题）
Models/DeviceBattery.cs          # 设备数据模型、分类推断、颜色
Services/
  BluetoothBatteryService.cs     # 枚举已连接 BLE 设备并读取电量/类型/厂商型号
  RazerSynapseBatteryService.cs  # 解析雷蛇 Synapse 4 日志（兜底/分类）
  RazerHidBatteryService.cs      # 雷蛇 90 字节 Feature 报文直读
  LogitechHidppService.cs        # 罗技 HID++ 2.0 会话、电量与设备名
  AsusRogHidService.cs           # 华硕 ROG 接收器 Output 报文直读
  HidDeviceBatteryService.cs     # USB HID 汇总读取（标准电池 + 上述品牌）
  HidNative.cs                   # HID 底层 P/Invoke 封装
  HidOverlappedChannel.cs        # Overlapped 读写通道（带超时）
  HidProbeService.cs             # --probe-hid 诊断报告
  ThemeService.cs                # 主题/深色背景/毛玻璃/配色持久化与应用
  PaletteService.cs              # 电量颜色/强调色方案
  AutoStartService.cs            # 开机自启动注册表
  UpdateService.cs               # 更新检查（GitHub Releases API）/ 下载校验 / 释放并启动更新器
  UpdateSettings.cs              # 自动更新设置（AutoCheckUpdates / IgnoredUpdateVersion / Dismissed* / LastAutoCheckUtc）
Updater/
  Updater.csproj / Program.cs    # 独立更新器（控制台单文件：等待旧进程退出→备份→替换→重启）
Controls/                        # BatteryIcon 等自定义控件
Themes/                          # LightTheme / DarkTheme / DarkThemeApple 资源字典
docs/                            # 需求、技术方案、设计规范、执行步骤、开发日志规范
devlog/                          # 每日开发日志
```

## 支持范围与已知限制

- **蓝牙**：BLE 需已连接且实现标准电池服务；**经典蓝牙耳机电量取决于 Windows 是否采集（与设置页一致）**，仅整体电量、约 10% 一档；**不支持左/右耳与充电盒分体电量**（需品牌私有协议，不在范围）；Windows 未采集时仍列出设备并显示 `—`
- **2.4G 私有协议**：依赖内置规则表与可选 `%APPDATA%\BatteryDisplay\Rules.json`，**覆盖度随规则条目增长**，不能保证 100%；内置规则来自公开逆向资料，未经真机验证的写操作默认不执行（`verified=false`），可用 `--probe-hid` 查看候选偏移后自行在 `Rules.json` 补充与验证
- **罗技**：仅支持暴露 0x1004 / 0x1000 电池特性的 HID++ 2.0 设备；只有 0x1001 电压特性的旧设备与 HID++ 1.0 老设备暂不支持
- **ROG**：目前只接入鼠标通道（键盘通道未接入）；OMNI 接收器下多设备名称统一显示为「ROG 无线鼠标」；具体型号识别尚未接入
- 罗技 / 雷蛇 / ROG / 规则表中的第三方协议按公开资料（Linux `hid-logitech-hidpp`、Solaar、G-Helper、HaloBattery、OpenRazer、rivalcfg、vigil-watt 等）实现；如设备不识别，可用 `--probe-hid` 生成报告排查
- 设备仅在已连接时显示；断开后刷新即从列表移除

## 许可证

本项目采用 [MIT License](LICENSE) 开源，Copyright (c) 2026 Zeng WQ。
