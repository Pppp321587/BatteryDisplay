using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace BatteryDisplay.Services;

/// <summary>以 Overlapped 方式读写 HID 输出/输入报告的简单通道（带超时），供厂商私有协议使用。</summary>
internal sealed class HidOverlappedChannel : IDisposable
{
    private IntPtr _handle;
    private IntPtr _readEvent;
    private IntPtr _writeEvent;
    private readonly int _inputLen;
    private bool _disposed;

    public int InputReportByteLength { get; }
    public int OutputReportByteLength { get; }
    public int FeatureReportByteLength { get; }

    private HidOverlappedChannel(IntPtr h, HidNative.HidpCaps caps, IntPtr readEvent, IntPtr writeEvent)
    {
        _handle = h;
        InputReportByteLength = caps.InputReportByteLength;
        OutputReportByteLength = caps.OutputReportByteLength;
        FeatureReportByteLength = caps.FeatureReportByteLength;
        _inputLen = Math.Max((int)caps.InputReportByteLength, 64);
        _readEvent = readEvent;
        _writeEvent = writeEvent;
    }

    /// <summary>以读写方式 + Overlapped 打开（需要发送 Output 报告的厂商协议）。</summary>
    public static HidOverlappedChannel? Open(string path)
    {
        IntPtr h = HidNative.CreateFile(path, HidNative.GenericRead | HidNative.GenericWrite, HidNative.FileShareReadWrite,
            IntPtr.Zero, HidNative.OpenExisting, HidNative.FileFlagOverlapped, IntPtr.Zero);
        if (!HidNative.IsValidHandle(h)) return null;

        if (!HidNative.HidD_GetPreparsedData(h, out IntPtr pp))
        {
            HidNative.CloseHandle(h);
            return null;
        }
        try
        {
            if (HidNative.HidP_GetCaps(pp, out var caps) != HidNative.HidpStatusSuccess)
            {
                HidNative.CloseHandle(h);
                return null;
            }
            IntPtr re = HidNative.CreateEvent(IntPtr.Zero, true, false, null);
            IntPtr we = HidNative.CreateEvent(IntPtr.Zero, true, false, null);
            if (re == IntPtr.Zero || we == IntPtr.Zero)
            {
                if (re != IntPtr.Zero) HidNative.CloseHandle(re);
                if (we != IntPtr.Zero) HidNative.CloseHandle(we);
                HidNative.CloseHandle(h);
                return null;
            }
            return new HidOverlappedChannel(h, caps, re, we);
        }
        finally
        {
            HidNative.HidD_FreePreparsedData(pp);
        }
    }

    public bool Write(byte[] data, int length, int timeoutMs)
    {
        if (_disposed) return false;
        try
        {
            HidNative.ResetEvent(_writeEvent);
            var ov = new NativeOverlapped { EventHandle = _writeEvent };
            if (HidNative.WriteFile(_handle, data, length, out _, ref ov)) return true;
            if (Marshal.GetLastWin32Error() != HidNative.LastErrorIoPending) return false;
            uint w = HidNative.WaitForSingleObject(_writeEvent, (uint)Math.Max(1, timeoutMs));
            if (w != HidNative.WaitObject0)
            {
                HidNative.CancelIo(_handle);
                HidNative.GetOverlappedResult(_handle, ref ov, out _, true);
                return false;
            }
            return HidNative.GetOverlappedResult(_handle, ref ov, out _, false);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>读取一条输入报告；超时返回 null。</summary>
    public byte[]? Read(int timeoutMs)
    {
        if (_disposed) return null;
        try
        {
            var buf = new byte[_inputLen];
            HidNative.ResetEvent(_readEvent);
            var ov = new NativeOverlapped { EventHandle = _readEvent };
            int read;
            if (!HidNative.ReadFile(_handle, buf, buf.Length, out read, ref ov))
            {
                if (Marshal.GetLastWin32Error() != HidNative.LastErrorIoPending) return null;
                uint w = HidNative.WaitForSingleObject(_readEvent, (uint)Math.Max(1, timeoutMs));
                if (w != HidNative.WaitObject0)
                {
                    HidNative.CancelIo(_handle);
                    HidNative.GetOverlappedResult(_handle, ref ov, out read, true);
                    return null;
                }
                if (!HidNative.GetOverlappedResult(_handle, ref ov, out read, false)) return null;
            }
            if (read <= 0) return null;
            var data = new byte[read];
            Array.Copy(buf, data, read);
            return data;
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_readEvent != IntPtr.Zero) { HidNative.CloseHandle(_readEvent); _readEvent = IntPtr.Zero; }
        if (_writeEvent != IntPtr.Zero) { HidNative.CloseHandle(_writeEvent); _writeEvent = IntPtr.Zero; }
        if (_handle != IntPtr.Zero) { HidNative.CloseHandle(_handle); _handle = IntPtr.Zero; }
    }
}
