# 设备电量 (Battery Display) 更新说明

## v1.0.0

### 重要说明
- **v1.0.0 不包含自动更新客户端**：已安装 v1.0.0 的用户需要手动下载一次 `v1.1.0`；从 `v1.1.0` 起才支持在程序内自动检查、下载并升级到新版本（此后即可自动同步）。
- 本程序暂未购买代码签名证书，首次运行或更新后 Windows SmartScreen 可能提示「已保护你的电脑」，点击「更多信息」→「仍要运行」即可。

### 功能摘要
- **设备电量读取**：蓝牙 LE（GATT `0x180F`/`0x2A19`）、经典蓝牙（WinRT + Windows PnP 属性，与系统设置同源）、标准 USB HID 电池用法、罗技 HID++ 2.0、雷蛇 90 字节 Feature 直读 / Synapse 日志兜底、华硕 ROG 接收器直读、2.4G 私有协议规则表（内置规则 + `%APPDATA%\BatteryDisplay\Rules.json` 热加载）
- **系统托盘**：数字徽章图标、左键电量弹窗、右键 Telegram 风格菜单、悬停提示、单实例
- **界面**：苹果风格浅色/深色主题、深色背景（纯黑/深灰）、毛玻璃、配色方案、分类筛选与动效、设备详情
- **低电量通知**：可开关并选择阈值（低于 5% / 10% / 15% / 20%），开机自启首次刷新必定提醒
- **设置**：开机自启动、低电量通知、主题、深色背景、毛玻璃、配色，全部保存在 `HKCU\Software\BatteryDisplay`
- **诊断**：`BatteryDisplay.exe --probe-hid` 生成 `hid-probe.txt`

### 下载
- `BatteryDisplay.exe`：单文件自包含，下载后双击运行
- `BatteryDisplay.exe.sha256`：SHA256 校验值（格式 `<hex>  BatteryDisplay.exe`）
- 历史版本：https://github.com/Pppp321587/BatteryDisplay/releases
