# Battery Display 项目指引

一个 Windows 桌面应用：显示已配对蓝牙设备（BLE）的电量，白色中文简洁界面，常驻系统托盘。

## 标准文件路径
- 需求说明：`docs/01-需求.md`
- 技术方案：`docs/02-技术方案.md`
- 设计规范：`docs/03-设计规范.md`
- 执行步骤：`docs/04-执行步骤.md`（唯一执行依据）
- 开发日志规范：`docs/05-开发日志规范.md`
- 开发日志：`devlog/YYYY-MM-DD.md`（每天一个文件）

## 工作说明
1. 按 `docs/04-执行步骤.md` 分阶段小步推进；每完成一个阶段先验证，验证通过再进入下一阶段，不跨阶段一次性大改。
2. 每次开发会话结束 / 当天结束前，更新当天的 `devlog/YYYY-MM-DD.md`（已完成 / 待办 / 问题）。
3. 下次会话开始前，先读最近的 `devlog` 日志和 `docs/04-执行步骤.md` 了解进度。

## 环境（重要）
- .NET SDK 位于 `C:\Program Files\dotnet`（已从 D 盘合并回默认位置，版本 8.0.428）。
- 构建命令用 `dotnet`（已在 PATH 中）。
- NuGet 包缓存与编译产物统一放在项目目录下的 `BatteryDisplay` 子文件夹（见根目录 `Directory.Build.props`；此前因 C 盘满放在 D 盘，现已移回）。
