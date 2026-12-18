using System.IO;
using System.Runtime.InteropServices;

namespace neo_bpsys_wpf.Services.Spout2;

/// <summary>
/// SpoutBridge 原生 DLL 的 P/Invoke 与状态结构。
/// </summary>
internal static class NativeMethods
{
    private const string BridgeDll = "SpoutBridge.dll";

    static NativeMethods()
    {
        NativeLibrary.SetDllImportResolver(typeof(NativeMethods).Assembly,
            (libraryName, assembly, _) =>
            {
                if (!string.Equals(libraryName, BridgeDll, StringComparison.OrdinalIgnoreCase))
                {
                    return IntPtr.Zero;
                }

                var directory = Path.GetDirectoryName(assembly.Location);
                if (string.IsNullOrEmpty(directory))
                {
                    return IntPtr.Zero;
                }

                var path = Path.Combine(directory, BridgeDll);
                return File.Exists(path) ? NativeLibrary.Load(path) : IntPtr.Zero;
            });
    }

    /// <summary>
    /// 原生会话状态快照。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct SpoutBridgeStatus
    {
        /// <summary>状态值。</summary>
        public int State;

        /// <summary>错误码。</summary>
        public int ErrorCode;

        /// <summary>当前帧宽。</summary>
        public uint Width;

        /// <summary>当前帧高。</summary>
        public uint Height;

        /// <summary>实测发送帧率。</summary>
        public double Fps;

        /// <summary>发送者名称（UTF-8）。</summary>
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)]
        public byte[] SenderName;

        /// <summary>输出适配器名称（UTF-8）。</summary>
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)]
        public byte[] AdapterName;

        /// <summary>错误/状态消息（UTF-8）。</summary>
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 512)]
        public byte[] Message;
    }

    /// <summary>创建发送会话；返回原生句柄，失败返回 <see cref="IntPtr.Zero"/>。</summary>
    [DllImport(BridgeDll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern IntPtr SpoutBridge_Create(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string senderName,
        IntPtr hwnd,
        int targetFps,
        int targetWidth,
        int targetHeight);

    /// <summary>停止并等待会话线程退出。</summary>
    [DllImport(BridgeDll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern void SpoutBridge_Stop(IntPtr session);

    /// <summary>停止并销毁会话。</summary>
    [DllImport(BridgeDll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern void SpoutBridge_Destroy(IntPtr session);

    /// <summary>读取状态快照；成功返回非零。</summary>
    [DllImport(BridgeDll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int SpoutBridge_GetStatus(IntPtr session, ref SpoutBridgeStatus status);

    /// <summary>读取状态快照，自动初始化变长数组字段。</summary>
    public static bool TryGetStatus(IntPtr session, out SpoutBridgeStatus status)
    {
        status = NewStatus();
        if (session == IntPtr.Zero)
        {
            return false;
        }

        return SpoutBridge_GetStatus(session, ref status) != 0;
    }

    /// <summary>创建已初始化数组字段的状态结构。</summary>
    public static SpoutBridgeStatus NewStatus() => new()
    {
        SenderName = new byte[256],
        AdapterName = new byte[256],
        Message = new byte[512]
    };

    /// <summary>将固定长度 UTF-8 缓冲区解码为字符串。</summary>
    public static string DecodeUtf8(byte[]? buffer)
    {
        if (buffer is null || buffer.Length == 0)
        {
            return string.Empty;
        }

        var length = Array.IndexOf(buffer, (byte)0);
        if (length < 0)
        {
            length = buffer.Length;
        }

        return System.Text.Encoding.UTF8.GetString(buffer, 0, length).Trim();
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool IsWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool IsIconic(IntPtr hwnd);
}
