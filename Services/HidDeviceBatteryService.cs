using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BatteryDisplay.Models;

namespace BatteryDisplay.Services;

/// <summary>
/// USB HID 设备电量读取：
/// 1) 罗技 HID++ 2.0（既有实现）；
/// 2) 雷蛇 90 字节 Feature 直读（既有实现）；
/// 3) 华硕 ROG 接收器直读（既有实现）；
/// 4) 内联品牌规则表 + %APPDATA%\BatteryDisplay\Rules.json 热加载（写操作仅 verified=true）；
/// 5) 标准 HID 电池用法（与品牌无关）。
/// 不依赖任何厂商驱动或 App。
/// </summary>
public static class HidDeviceBatteryService
{
    /// <summary>常见 USB 厂商 ID → 品牌名（仅用于显示）。</summary>
    private static readonly Dictionary<ushort, string> VendorNames = new()
    {
        [0x046D] = "罗技",
        [0x045E] = "Microsoft",
        [0x413C] = "Dell",
        [0x03F0] = "HP",
        [0x17EF] = "Lenovo",
        [0x0B05] = "ASUS",
        [0x3434] = "Keychron",
        [0x24AE] = "雷柏",
        [0x05AC] = "Apple",
        [0x0951] = "HyperX",
        [0x1038] = "SteelSeries",
        [0x1B1C] = "Corsair",
        [0x046A] = "Cherry",
        [0x0C45] = "Sonix",
        [0x04D9] = "Holtek",
    };

    // ==================== 内联品牌规则表 ====================

    /// <summary>
    /// 一条 2.4G / 有线 HID 私有协议规则（数据驱动，不走 C# 品牌分支）。
    /// 新增品牌只需在 ExtraRules 中加一行，或在 %APPDATA%\BatteryDisplay\Rules.json 中补充；
    /// 写操作（writeOutput）仅对 Verified=true 的规则开放。
    /// </summary>
    private sealed class VendorRule
    {
        public ushort VendorId { get; set; }
        /// <summary>0 = 任意 PID</summary>
        public ushort ProductId { get; set; }
        /// <summary>0 = 任意顶层 UsagePage</summary>
        public ushort UsagePage { get; set; }
        /// <summary>空 = 任意；匹配 HID 产品名字符串（不区分大小写）</summary>
        public string ProductRegex { get; set; } = "";
        /// <summary>getFeature | getInputReport | readInput | writeOutput</summary>
        public string Operation { get; set; } = "getFeature";
        /// <summary>含报告 ID 的请求字节；getFeature/getInputReport 只用 Command[0] 作为 ReportId</summary>
        public byte[] Command { get; set; } = Array.Empty<byte>();
        /// <summary>0 = 按设备报告长度</summary>
        public int ReportLength { get; set; }
        public int ResponseOffset { get; set; }
        /// <summary>8 或 16（小端）</summary>
        public int BitWidth { get; set; } = 8;
        /// <summary>百分比 = 原始值 * Scale（0~5 档位用 20，0~10 档位用 10）</summary>
        public double Scale { get; set; } = 1.0;
        /// <summary>-1 = 无充电位；否则为响应中的字节偏移</summary>
        public int ChargingOffset { get; set; } = -1;
        public byte ChargingMask { get; set; } = 0xFF;
        public byte ChargingExpected { get; set; } = 1;
        public string DeviceName { get; set; } = "";
        /// <summary>是否经过真机实测验证；false 时只允许只读操作</summary>
        public bool Verified { get; set; }
        public int MinIntervalMs { get; set; } = 60000;
    }

    /// <summary>
    /// 内联规则表（全部来自公开逆向资料，未在本项目真机验证，故 Verified=false）：
    /// 只读规则默认启用；写操作规则需 Verified=true 才会执行，当前不会向任何设备发写报文。
    /// </summary>
    private static readonly VendorRule[] ExtraRules =
    {
        // 雷柏 Rapoo 2.4G V2：接收器每约 3 秒被动推送 input report 0x07（FF00:0002），无需写设备，只读。
        // 电量在 byte[8]（0~100），byte[7] 0x01=放电 / 0x02=充电。
        // 来源：evren-oct/vigil-watt docs/hardware/brands/rapoo.md、sdparklab/Voltide #13、pedro3z0/rapoo-software-linux
        new()
        {
            VendorId = 0x24AE, ProductId = 0, UsagePage = 0xFF00,
            Operation = "getInputReport", Command = new byte[] { 0x07 },
            ResponseOffset = 8, BitWidth = 8, Scale = 1,
            ChargingOffset = 7, ChargingMask = 0x02, ChargingExpected = 0x02,
            DeviceName = "雷柏无线鼠标", Verified = false, MinIntervalMs = 60000,
        },
        // SteelSeries Rival 3 Wireless（1038:1830/1832/1834/1836）：写入 output 00 AA 01 → input [电量%, 0, 充电标志]
        // 来源：Linux hid-steelseries Rival 3 battery 补丁、rivalcfg、HaloBattery；写操作，未验证时不执行
        new()
        {
            VendorId = 0x1038, ProductId = 0, UsagePage = 0xFFC0,
            Operation = "writeOutput", Command = new byte[] { 0x00, 0xAA, 0x01 },
            ResponseOffset = 0, BitWidth = 8, Scale = 1,
            ChargingOffset = 2, ChargingMask = 0xFF, ChargingExpected = 1,
            DeviceName = "SteelSeries 无线鼠标", Verified = false, MinIntervalMs = 60000,
        },
        // HyperX Cloud II/III Wireless 接收器（HP 03F0）：52 字节 output report（0x06 FF BB 02 …）→ 回复 byte[7]=电量%
        // 来源：HaloBattery docs/protocols.md；写操作，未验证时不执行
        new()
        {
            VendorId = 0x03F0, ProductId = 0, UsagePage = 0xFF90,
            Operation = "writeOutput",
            Command = MakeCommand(52, 0x06, 0xFF, 0xBB, 0x02),
            ResponseOffset = 7, BitWidth = 8, Scale = 1,
            ChargingOffset = -1,
            DeviceName = "HyperX 无线耳机", Verified = false, MinIntervalMs = 60000,
        },
        // Keychron 1K 接收器：Feature report 0x51 → [0x52, 电量%, …]（只读；来源 HaloBattery / keychron-battery；未实测）
        new()
        {
            VendorId = 0x3434, ProductId = 0, UsagePage = 0,
            Operation = "getFeature", Command = new byte[] { 0x51 },
            ResponseOffset = 1, BitWidth = 8, Scale = 1,
            ChargingOffset = -1,
            DeviceName = "Keychron 无线键盘", Verified = false, MinIntervalMs = 60000,
        },
    };

    private static byte[] MakeCommand(int length, params byte[] prefix)
    {
        var buf = new byte[length];
        Array.Copy(prefix, 0, buf, 0, Math.Min(prefix.Length, length));
        return buf;
    }

    // 用户规则热加载（%APPDATA%\BatteryDisplay\Rules.json）
    private static readonly object RulesLock = new();
    private static List<VendorRule> _userRules = new();
    private static DateTime _userRulesStamp = DateTime.MinValue;
    private static string _userRulesError = "";

    private static string GetRulesFilePath()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(appData, "BatteryDisplay", "Rules.json");
    }

    private static void ReloadUserRulesIfChanged()
    {
        string path = GetRulesFilePath();
        DateTime stamp;
        try
        {
            stamp = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
        }
        catch
        {
            stamp = DateTime.MinValue;
        }

        lock (RulesLock)
        {
            if (stamp == _userRulesStamp) return;
            _userRulesStamp = stamp;
            _userRules = new List<VendorRule>();
            _userRulesError = "";
            if (stamp == DateTime.MinValue) return;

            try
            {
                string json = File.ReadAllText(path);
                var options = new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true,
                    ReadCommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true,
                };
                var parsed = JsonSerializer.Deserialize<List<VendorRule>>(json, options) ?? new List<VendorRule>();
                var valid = new List<VendorRule>();
                int invalid = 0;
                foreach (var r in parsed)
                {
                    if (IsValidRule(r)) valid.Add(r);
                    else invalid++;
                }
                _userRules = valid;
                if (invalid > 0) _userRulesError = $"有 {invalid} 条规则字段无效已忽略";
            }
            catch (Exception ex)
            {
                _userRulesError = "Rules.json 解析失败: " + ex.Message;
            }
        }
    }

    private static bool IsValidRule(VendorRule? r)
    {
        if (r == null || r.VendorId == 0) return false;
        string op = (r.Operation ?? "").Trim().ToLowerInvariant();
        if (op != "getfeature" && op != "getinputreport" && op != "readinput" && op != "writeoutput") return false;
        if (r.ResponseOffset < 0) return false;
        if (r.BitWidth != 8 && r.BitWidth != 16) return false;
        if (r.Scale <= 0 || double.IsNaN(r.Scale) || double.IsInfinity(r.Scale)) return false;
        if (r.ChargingOffset < -1) r.ChargingOffset = -1;
        if (r.MinIntervalMs <= 0) r.MinIntervalMs = 60000;
        r.Command ??= Array.Empty<byte>();
        r.ProductRegex ??= "";
        r.DeviceName ??= "";
        return true;
    }

    private static List<VendorRule> GetAllRules()
    {
        lock (RulesLock)
        {
            var list = new List<VendorRule>(ExtraRules);
            list.AddRange(_userRules);
            return list;
        }
    }

    private static readonly Dictionary<string, DateTime> _writeLastRun = new();
    private static readonly Dictionary<string, int> _ruleLastLevel = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object RuleStateLock = new();

    // ==================== 主流程 ====================

    /// <summary>读取所有 USB HID 设备电量。</summary>
    public static List<DeviceBattery> ReadAll()
    {
        var result = new List<DeviceBattery>();
        try
        {
            ReloadUserRulesIfChanged();
            List<HidInterfaceInfo> interfaces = HidNative.Enumerate();

            // 1) 罗技 HID++（接收器后面的无线设备、USB 有线设备）
            var logitech = LogitechHidppService.ReadAll(interfaces);
            bool logitechFound = logitech.Count > 0;
            result.AddRange(logitech);

            // 2) 雷蛇（90 字节 Feature 报文直读，不依赖 Synapse）
            var razerHid = RazerHidBatteryService.ReadAll(interfaces);
            result.AddRange(razerHid);

            // 3) 华硕 ROG 无线鼠标（Output 报文直读，不依赖 Armoury Crate）
            var rog = AsusRogHidService.ReadAll(interfaces);
            bool rogFound = rog.Count > 0;
            result.AddRange(rog);

            // 4) 内联规则表 + 用户 Rules.json（规则读数优先于标准 HID）
            var ruleConsumed = new HashSet<string>();
            foreach (var d in ProcessRules(interfaces, GetAllRules(), ruleConsumed))
                result.Add(d);

            // 5) 标准 HID 电池用法（与品牌无关）
            var seenNames = new HashSet<string>();
            foreach (var d in result)
                seenNames.Add(d.Name);

            var seenDevices = new HashSet<string>(ruleConsumed);
            foreach (var i in interfaces)
            {
                if (!i.Opened || !i.BatteryReadOk) continue;
                // BLE HOGP / HFP HID 接口由蓝牙通道负责，避免同一设备以 BLE 与 HID 出现两次
                if (i.DevicePath.Contains("bthle", StringComparison.OrdinalIgnoreCase)
                    || i.DevicePath.Contains("bthhfenum", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (i.VendorId == 0x1532) continue; // 雷蛇已由专用 HID 协议读取，避免重复
                if (logitechFound && i.VendorId == LogitechHidppService.LogitechVid) continue; // 罗技已由 HID++ 读出
                if (rogFound && i.VendorId == 0x0B05) continue; // ROG 已由专用 HID 协议读取
                if (!seenDevices.Add(i.Identity)) continue; // 同一物理设备只取一个顶层集合 / 已被规则读取

                string name = BuildName(i);
                if (!seenNames.Add(name)) continue;

                string brand = VendorNames.TryGetValue(i.VendorId, out var v) ? v : "USB";
                string model = string.IsNullOrWhiteSpace(i.Product) ? "HID 设备" : i.Product.Trim();
                result.Add(new DeviceBattery
                {
                    Name = name,
                    BatteryLevel = i.BatteryPercent,
                    IsCharging = i.BatteryCharging,
                    Category = DeviceBattery.InferCategory(name),
                    Brand = brand,
                    Model = model,
                    ConnectionType = "USB HID",
                    Address = "—",
                    Identity = "HID:" + i.Identity,
                });
            }
        }
        catch
        {
            // 忽略异常，保证其它设备来源正常工作
        }
        return result;
    }

    // ==================== 规则引擎 ====================

    private static bool RuleMatches(VendorRule rule, HidInterfaceInfo iface)
    {
        if (rule.VendorId != 0 && iface.VendorId != rule.VendorId) return false;
        if (rule.ProductId != 0 && iface.ProductId != rule.ProductId) return false;
        if (rule.UsagePage != 0 && iface.UsagePage != rule.UsagePage) return false;
        if (!string.IsNullOrEmpty(rule.ProductRegex))
        {
            try
            {
                if (!Regex.IsMatch(iface.Product ?? "", rule.ProductRegex, RegexOptions.IgnoreCase)) return false;
            }
            catch
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsWriteOperation(string? op)
    {
        string o = (op ?? "").Trim().ToLowerInvariant();
        return o == "writeoutput";
    }

    private static List<DeviceBattery> ProcessRules(List<HidInterfaceInfo> interfaces, List<VendorRule> rules, HashSet<string> consumed)
    {
        var result = new List<DeviceBattery>();
        var activeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rule in rules)
        {
            foreach (var iface in interfaces)
            {
                if (!iface.Opened) continue;
                if (!RuleMatches(rule, iface)) continue;
                if (consumed.Contains(iface.Identity)) continue;
                // 写操作仅允许 verified=true；未验证规则绝不向设备写报文
                if (IsWriteOperation(rule.Operation) && !rule.Verified) continue;

                string stateKey = MakeStateKey(rule, iface);
                var reading = ExecuteRule(rule, iface);
                if (reading == null) continue;

                int level = ApplyBasFilter(stateKey, reading.Value.Level, reading.Value.Charging);
                activeKeys.Add(stateKey);

                string name = string.IsNullOrWhiteSpace(rule.DeviceName) ? BuildName(iface) : rule.DeviceName;
                string brand = VendorNames.TryGetValue(iface.VendorId, out var v) ? v : "USB";
                string model = string.IsNullOrWhiteSpace(iface.Product) ? "无线设备" : iface.Product.Trim();
                consumed.Add(iface.Identity);
                result.Add(new DeviceBattery
                {
                    Name = name,
                    BatteryLevel = level,
                    IsCharging = reading.Value.Charging,
                    Category = DeviceBattery.InferCategory(name),
                    Brand = brand,
                    Model = model,
                    ConnectionType = "USB 接收器",
                    Address = "—",
                    Identity = "HID:" + iface.Identity,
                });
                break; // 一条规则只匹配一台设备
            }
        }

        // 清理已不在线设备的规则状态
        lock (RuleStateLock)
        {
            foreach (var k in _ruleLastLevel.Keys.Where(k => !activeKeys.Contains(k)).ToList())
                _ruleLastLevel.Remove(k);
        }
        return result;
    }

    private static string MakeStateKey(VendorRule rule, HidInterfaceInfo iface) =>
        "HID:" + iface.Identity + "|" + rule.VendorId.ToString("X4") + ":" + rule.ProductId.ToString("X4");

    /// <summary>按微软 BAS 规范滤波：电量只降不升，除非检测到充电（避免电压采样抖动导致读数乱跳）。</summary>
    private static int ApplyBasFilter(string stateKey, int level, bool? charging)
    {
        lock (RuleStateLock)
        {
            if (_ruleLastLevel.TryGetValue(stateKey, out int last) && charging != true && level > last)
                level = last;
            _ruleLastLevel[stateKey] = level;
            return level;
        }
    }

    private static (int Level, bool? Charging)? ExecuteRule(VendorRule rule, HidInterfaceInfo iface)
    {
        try
        {
            return (rule.Operation ?? "").Trim().ToLowerInvariant() switch
            {
                "getfeature" => ExecuteGetReport(rule, iface, feature: true),
                "getinputreport" => ExecuteGetReport(rule, iface, feature: false),
                "readinput" => ExecuteReadInput(rule, iface),
                "writeoutput" => ExecuteWriteOutput(rule, iface),
                _ => null,
            };
        }
        catch
        {
            return null;
        }
    }

    private static (int Level, bool? Charging)? ExecuteGetReport(VendorRule rule, HidInterfaceInfo iface, bool feature)
    {
        int len = rule.ReportLength > 0
            ? rule.ReportLength
            : (feature ? iface.FeatureReportByteLength : iface.InputReportByteLength);
        if (len <= 0) return null;

        IntPtr h = HidNative.Open(iface.DevicePath, readWrite: false);
        if (!HidNative.IsValidHandle(h)) return null;
        try
        {
            var buf = new byte[len];
            buf[0] = rule.Command.Length > 0 ? rule.Command[0] : (byte)0;
            bool ok = feature ? HidNative.HidD_GetFeature(h, buf, len) : HidNative.HidD_GetInputReport(h, buf, len);
            if (!ok) return null;
            return ParseRuleResponse(rule, buf);
        }
        finally
        {
            HidNative.CloseHandle(h);
        }
    }

    private static (int Level, bool? Charging)? ExecuteReadInput(VendorRule rule, HidInterfaceInfo iface)
    {
        using var ch = HidOverlappedChannel.Open(iface.DevicePath);
        if (ch == null) return null;

        long deadline = Environment.TickCount64 + 350;
        while (true)
        {
            int remain = (int)(deadline - Environment.TickCount64);
            if (remain <= 0) return null;
            var data = ch.Read(remain);
            if (data == null) return null;
            if (rule.Command.Length > 0 && data.Length > 0 && data[0] != rule.Command[0]) continue;
            var parsed = ParseRuleResponse(rule, data);
            if (parsed != null) return parsed;
            // 收到了错误报告 ID 之外的报告但电量无效：继续等剩余时间
        }
    }

    private static (int Level, bool? Charging)? ExecuteWriteOutput(VendorRule rule, HidInterfaceInfo iface)
    {
        if (!rule.Verified) return null; // 双保险：未验证规则禁止写操作

        string throttleKey = rule.VendorId.ToString("X4") + ":" + rule.ProductId.ToString("X4") + ":" + rule.DeviceName;
        int minInterval = Math.Max(rule.MinIntervalMs, 60000);
        lock (RuleStateLock)
        {
            if (_writeLastRun.TryGetValue(throttleKey, out var last) && (DateTime.UtcNow - last).TotalMilliseconds < minInterval)
                return null;
            _writeLastRun[throttleKey] = DateTime.UtcNow;
        }

        using var ch = HidOverlappedChannel.Open(iface.DevicePath);
        if (ch == null) return null;

        int outLen = rule.ReportLength > 0 ? rule.ReportLength : Math.Max(ch.OutputReportByteLength, rule.Command.Length);
        if (outLen <= 0 || rule.Command.Length == 0) return null;
        var send = new byte[outLen];
        Array.Copy(rule.Command, 0, send, 0, Math.Min(rule.Command.Length, outLen));
        if (!ch.Write(send, outLen, 300)) return null;

        // 超时 200~500ms，放弃不重试
        var data = ch.Read(350);
        if (data == null) return null;
        return ParseRuleResponse(rule, data);
    }

    private static (int Level, bool? Charging)? ParseRuleResponse(VendorRule rule, byte[] data)
    {
        if (data == null || rule.ResponseOffset < 0) return null;
        if (rule.BitWidth != 8 && rule.BitWidth != 16) return null;
        int byteLen = rule.BitWidth == 8 ? 1 : 2;
        if (rule.ResponseOffset + byteLen > data.Length) return null;

        uint raw = rule.BitWidth == 8
            ? data[rule.ResponseOffset]
            : (uint)BitConverter.ToUInt16(data, rule.ResponseOffset);
        double pct = raw * (rule.Scale <= 0 ? 1.0 : rule.Scale);
        if (pct < 0 || pct > 100) return null;
        int level = (int)Math.Round(pct);

        bool? charging = null;
        if (rule.ChargingOffset >= 0 && rule.ChargingOffset < data.Length)
        {
            byte cb = data[rule.ChargingOffset];
            byte mask = rule.ChargingMask == 0 ? (byte)0xFF : rule.ChargingMask;
            charging = (cb & mask) == rule.ChargingExpected;
        }
        return (level, charging);
    }

    /// <summary>供 --probe-hid 使用：规则表与 Rules.json 加载状态。</summary>
    public static string GetRulesDiagnostics()
    {
        ReloadUserRulesIfChanged();
        var sb = new StringBuilder();
        string path = GetRulesFilePath();
        sb.AppendLine($"  用户规则文件: {path}");
        lock (RulesLock)
        {
            string state = _userRulesStamp == DateTime.MinValue
                ? "文件不存在"
                : "修改时间 " + _userRulesStamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
            sb.AppendLine($"  用户规则: {_userRules.Count} 条（{state}）");
            if (!string.IsNullOrEmpty(_userRulesError))
                sb.AppendLine($"  用户规则问题: {_userRulesError}");
            sb.AppendLine($"  内联规则: {ExtraRules.Length} 条");
            foreach (var r in ExtraRules.Concat(_userRules))
            {
                sb.AppendLine($"    VID=0x{r.VendorId:X4} PID=0x{r.ProductId:X4} page=0x{r.UsagePage:X4} op={r.Operation} verified={r.Verified} name={r.DeviceName} offset={r.ResponseOffset} bits={r.BitWidth} scale={r.Scale} chargeOff={r.ChargingOffset}");
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// 供 --probe-hid 使用：对 UsagePage≥0xFF00 且标准 HID 未读到电量的未知接口做只读 Feature 快照候选分析。
    /// 仅输出到诊断报告，默认不写入 UI；绝不写入/修改设备。
    /// </summary>
    internal static string BuildProbeFeatureCandidates(List<HidInterfaceInfo> interfaces)
    {
        var sb = new StringBuilder();
        int analyzed = 0;
        foreach (var i in interfaces)
        {
            if (!i.Opened || i.UsagePage < 0xFF00 || i.FeatureReportByteLength <= 0 || i.BatteryReadOk) continue;
            // 已知专用协议的品牌已在各自探测段输出原始报文
            if (i.VendorId == LogitechHidppService.LogitechVid || i.VendorId == 0x1532 || i.VendorId == 0x0B05) continue;

            var rids = new List<byte>();
            foreach (var c in i.FeatureValueCaps)
                if (!rids.Contains(c.ReportId)) rids.Add(c.ReportId);
            foreach (var c in i.FeatureButtonCaps)
                if (!rids.Contains(c.ReportId)) rids.Add(c.ReportId);
            if (rids.Count == 0) rids.Add(0);
            else if (rids.Count > 4) rids = rids.Take(4).ToList();

            IntPtr h = HidNative.Open(i.DevicePath, readWrite: false);
            if (!HidNative.IsValidHandle(h)) continue;
            try
            {
                int len = i.FeatureReportByteLength;
                foreach (var rid in rids)
                {
                    var b1 = new byte[len];
                    b1[0] = rid;
                    if (!HidNative.HidD_GetFeature(h, b1, len)) continue;
                    var b2 = new byte[len];
                    b2[0] = rid;
                    if (!HidNative.HidD_GetFeature(h, b2, len)) continue;

                    var levelCandidates = new List<string>();
                    var chargeCandidates = new List<string>();
                    int startIdx = rid != 0 ? 1 : 0; // rid!=0 时 byte[0] 是报告 ID，不当数据
                    for (int idx = startIdx; idx < len; idx++)
                    {
                        if (b1[idx] != b2[idx]) continue;
                        byte v = b1[idx];
                        if (v >= 1 && v <= 100) levelCandidates.Add($"[{idx}]={v}");
                        if (v == 0 || v == 1) chargeCandidates.Add($"[{idx}]={v}");
                    }

                    analyzed++;
                    sb.AppendLine($"    [候选] VID=0x{i.VendorId:X4} PID=0x{i.ProductId:X4} Feature rid=0x{rid:X2} 快照: {BitConverter.ToString(b1, 0, Math.Min(len, 24)).Replace("-", " ")}");
                    sb.AppendLine($"      稳定 1~100 字节（疑似电量%）: {(levelCandidates.Count > 0 ? string.Join(", ", levelCandidates.Take(12)) : "(无)")}");
                    sb.AppendLine($"      0/1 字节（疑似充电位）: {(chargeCandidates.Count > 0 ? string.Join(", ", chargeCandidates.Take(12)) : "(无)")}");
                }
            }
            finally
            {
                HidNative.CloseHandle(h);
            }
        }
        if (analyzed == 0)
            sb.AppendLine("  (无未知厂商页 HID 接口可做 Feature 候选分析)");
        return sb.ToString();
    }

    private static string BuildName(HidInterfaceInfo i)
    {
        string product = i.Product.Trim();
        if (!string.IsNullOrWhiteSpace(product)) return product;
        string brand = VendorNames.TryGetValue(i.VendorId, out var v) ? v + " " : "";
        return $"{brand}USB 设备 ({i.VendorId:X4}:{i.ProductId:X4})";
    }
}
