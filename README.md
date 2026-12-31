# 设备电量 (Battery Display)

一个 Windows 桌面小工具：自动显示「已连接设备」的实时电量（蓝牙设备、USB 接收器无线设备等），常驻系统托盘，采用苹果风格界面与动效。

## 功能

**设备电量读取**
- **蓝牙 LE 设备**：已连接且实现标准电池服务（Battery Service `0x180F` / Battery Level `0x2A19`）的设备
- **标准 USB HID 电池设备**：任意品牌，只要 HID 描述符声明了标准电池用法（Generic Device Controls `0x06/0x20`、Digitizer `0x0D/0x3B`、Battery System `0x85` 等），不装驱动即可读取
- **罗技无线 / 有线设备**：通过接收器（Unifying / Lightspeed / Bolt 等）的 HID++ 2.0 协议读取电量与充电状态（特性 `0x1004` / `0x1000`）并读取设备名（特性 `0x0005`），**不需要 Logi Options+ / G HUB**
- **雷蛇无线设备**：① 接收器 HID 直读（90 字节 Feature 报文，不依赖 Synapse，实时）；② 解析雷蛇 Synapse 4 日志作为兜底与分类信息（两者都有时以 HID 直读电量为准）
- **华硕 ROG 无线鼠标**：通过接收器 HID 报文直读（普通接收器与 ROG OMNI / SpeedNova 8K 接收器鼠标通道），**不需要 Armoury Crate**

**界面与交互**
- 设备卡片：类型图标（🖱 ⌨ 🎧 🎮 🔌）+ 设备名 + 电池图标 + 电量百分比；点击卡片可展开详情（品牌 / 型号 / 类型 / 连接方式 / 蓝牙地址）
- 电量分色：>60% 绿、20~60% 橙、<20% 红、未知灰（颜色随数值与配色方案变化）；充电中显示 ⚡
- 分类筛选：全部 / 鼠标 / 键盘 / 耳机 / 手柄 / 其它，切换时卡片错峰滑入滑出；刷新时已有设备原地更新、新设备滑入
- 每 60 秒自动刷新（底部显示「上次更新」时间），右下角「↻ 刷新」按钮（点击旋转 + 状态栏短暂高亮），也支持托盘菜单刷新
- 低电量提醒：低于 20% 时弹出通知；**每次启动应用后的首次刷新**凡低于 20% 的设备必定提醒一次（多台合并为一条），运行中首次跌破 20% 时每台提醒一次

**系统托盘**
- 数字徽章图标：单设备 = 实心胶囊（颜色随电量绿/橙/红/灰）；多设备 = 白底蓝框数量徽章；无设备 = 灰框 0
- 悬停提示列出所有设备及电量
- 左键单击：在托盘图标上方弹出电量列表（上滑 + 淡入 + 微缩放动效）
- 右键单击：Telegram 风格紧凑圆角菜单（显示主窗口 / 刷新 / 退出，带图标，淡入淡出，跟随主题，从隐藏图标右下侧弹出）
- 双击：显示主窗口；关闭主窗口只隐藏到托盘，不退出；程序单实例运行

**设置面板（右下角 ⚙）**
- iOS 分组列表风格：开机自启动（开关，开启后开机静默进托盘，带 `--autostart`）
- 主题：浅色 / 深色 / 跟随系统
- 深色背景（仅主题为深色时显示）：纯黑 / 深灰
- 毛玻璃（开关）：打开设置时模糊主内容、托盘弹窗半透明表面
- 配色：深蓝（苹果系统色）/ 浅蓝（Material 色）
- 主题切换带平滑过渡；全部设置持久化到注册表 `HKCU\Software\BatteryDisplay`

**诊断**
- 命令行 `BatteryDisplay.exe --probe-hid`：枚举本机所有 HID 接口（VID/PID、产品名、用法页、标准电池读取结果、罗技 HID++ 原始回复、雷蛇/ROG 报文尝试），报告写入程序目录 `hid-probe.txt` 并弹窗提示后退出；不影响正在运行的实例。用于判断新设备能否支持、属于哪类协议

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

# 发布单文件自包含 exe（编译产物统一输出到项目目录下的 BatteryDisplay/，见 Directory.Build.props）
dotnet publish -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o BatteryDisplay/release
```

## 使用

- 直接运行 `BatteryDisplay.exe`；关闭主窗口后常驻托盘
- 开机自启动：在设置面板开启（写入 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`，带 `--autostart` 参数只进托盘）
- 排查新设备：运行 `BatteryDisplay.exe --probe-hid`，查看生成的 `hid-probe.txt`

## 项目结构

```
App.xaml.cs                      # 入口：单实例、主题加载、托盘图标/菜单/弹窗、通知、--probe-hid
MainWindow.xaml(.cs)             # 主界面：设备列表、分类动画、设置面板、主题过渡
TrayMenuWindow.xaml(.cs)         # 托盘右键菜单（Telegram 风格圆角菜单）
BatteryPopupWindow.xaml(.cs)     # 托盘左键电量弹窗（带弹出动效）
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
Controls/                        # BatteryIcon 等自定义控件
Themes/                          # LightTheme / DarkTheme / DarkThemeApple 资源字典
docs/                            # 需求、技术方案、设计规范、执行步骤、开发日志规范
devlog/                          # 每日开发日志
```

## 支持范围与已知限制

- **蓝牙**：仅支持已连接且实现了标准电池服务的 BLE 设备；经典蓝牙设备（如部分耳机）Windows 无公开稳定接口，读不到电量
- **罗技**：仅支持暴露 0x1004 / 0x1000 电池特性的 HID++ 2.0 设备；只有 0x1001 电压特性的旧设备与 HID++ 1.0 老设备暂不支持
- **ROG**：目前只接入鼠标通道（键盘通道未接入）；OMNI 接收器下多设备名称统一显示为「ROG 无线鼠标」；具体型号识别尚未接入
- **其它品牌 2.4G 接收器**：除上述品牌外的私有协议暂不支持（或设备本身不通过接收器上报电量）
- 罗技 / 华硕 ROG 协议按公开资料（Linux `hid-logitech-hidpp`、Solaar、G-Helper、HaloBattery、OpenRazer 等）实现，开发时无对应硬件可实测；如设备不识别，可用 `--probe-hid` 生成报告排查
- 设备仅在已连接时显示；断开后刷新即从列表移除

## 许可证

本项目采用 [MIT License](LICENSE) 开源，Copyright (c) 2026 Zeng WQ。
