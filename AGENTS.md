# 默认 PowerShell

除非用户明确要求，或确认目标模块/命令只支持 Windows PowerShell 5.1：

- 所有命令行操作默认使用 PowerShell 7（pwsh 7.7.1）。
- pwsh 完整路径：C:\Users\Administrator\AppData\Local\Programs\PowerShell\7\pwsh.exe
- 命令和脚本使用 PowerShell 语法，不要使用 powershell.exe（5.1）或 Bash 语法。
- 如果 `pwsh` 不在当前 PATH 中，使用上面的完整路径。
- 确实需要回退到 5.1 时，先说明原因。