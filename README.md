# 设备电量 (Battery Display)

一个 Windows 桌面小工具：自动显示「已连接设备」的电量（鼠标、键盘、手柄、耳机等），常驻系统托盘。

## 功能

- 自动列出已连接的蓝牙(BLE)设备，显示设备名 + 电量百分比（带彩色电量条）
- 雷蛇(Razer)无线设备支持（读取 Razer Synapse 日志）
- 设备类型图标：鼠标 🖱 / 键盘 ⌨ / 耳机 🎧 / 手柄 🎮
- 分类筛选：全部 / 鼠标 / 键盘 / 耳机 / 手柄 / 其它
- 电量分色：>60% 绿、20~60% 橙、<20% 红
- 低电量提醒（低于 20% 弹通知）、充电状态显示、每 60 秒自动刷新
- 常驻系统托盘：单击弹窗、双击主窗口、右键菜单
- 白色简洁中文界面

## 技术栈

- C# + WPF（.NET 8，`net8.0-windows10.0.19041.0`）
- Windows WinRT 蓝牙 API（`Windows.Devices.Bluetooth`）
- 打包：单文件自包含 exe

## 环境要求

- Windows 10/11
- 编译需 .NET 8 SDK
- 雷蛇设备电量需安装并保持运行「雷蛇 Synapse」

## 构建

```
dotnet publish -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
```

## 项目结构

- `Services/` — 蓝牙电量读取、雷蛇 Synapse 日志解析
- `Models/` — 设备数据模型与分类
- `docs/` — 需求、技术方案、设计规范、执行步骤
- `devlog/` — 开发日志

## 已知限制

- 经典蓝牙耳机（如 AirPods 类）受 Windows 系统限制，读不到电量
- 蓝牙设备需处于已连接状态才会显示
- 通过 USB 接收器(2.4G)连接的其他品牌设备暂不支持（雷蛇除外）
