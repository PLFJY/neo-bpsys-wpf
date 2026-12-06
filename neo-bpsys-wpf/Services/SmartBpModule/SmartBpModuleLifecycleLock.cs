using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace neo_bpsys_wpf.Services.SmartBpModule;

/// <summary>Serializes SmartBP module ownership across app sessions and installer processes.</summary>
internal sealed class SmartBpModuleLifecycleLock : IDisposable
{
    internal const string MutexName = @"Global\neo-bpsys-wpf.SmartBpModuleLifecycle.v1";
    private const string MutexSecuritySddl = "D:(A;;GA;;;AU)(A;;GA;;;SY)(A;;GA;;;BA)";
    private const uint SecurityDescriptorRevision = 1;
    private readonly SafeWaitHandle _mutex;
    private readonly int _ownerThreadId;
    private bool _ownsMutex;

    private SmartBpModuleLifecycleLock(SafeWaitHandle mutex)
    {
        _mutex = mutex;
        _ownerThreadId = Environment.CurrentManagedThreadId;
        _ownsMutex = true;
    }

    internal static SmartBpModuleLifecycleLock Acquire(TimeSpan timeout)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("The SmartBP lifecycle lock is available only on Windows.");
        if (timeout < TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
            throw new ArgumentOutOfRangeException(nameof(timeout));

        if (!ConvertStringSecurityDescriptorToSecurityDescriptor(
                MutexSecuritySddl, SecurityDescriptorRevision, out var descriptor, out _))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not create the SmartBP lifecycle lock security descriptor.");

        SafeWaitHandle safeHandle;
        try
        {
            var attributes = new SecurityAttributes
            {
                Length = Marshal.SizeOf<SecurityAttributes>(),
                SecurityDescriptor = descriptor,
                InheritHandle = false
            };
            safeHandle = CreateMutex(ref attributes, false, MutexName);
            if (safeHandle.IsInvalid)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not create the SmartBP lifecycle mutex.");
        }
        finally
        {
            _ = LocalFree(descriptor);
        }

        try
        {
            var milliseconds = timeout == Timeout.InfiniteTimeSpan
                ? uint.MaxValue
                : checked((uint)Math.Clamp(timeout.TotalMilliseconds, 0, uint.MaxValue - 1d));
            var waitResult = WaitForSingleObject(safeHandle, milliseconds);
            if (waitResult is 0 or 0x80)
                return new SmartBpModuleLifecycleLock(safeHandle);
            if (waitResult == 0x102)
                throw new TimeoutException($"Timed out after {timeout} waiting for SmartBP module ownership to become available.");
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not wait for the SmartBP lifecycle mutex.");
        }
        catch
        {
            safeHandle.Dispose();
            throw;
        }
    }

    /// <summary>Releases the cross-process mutex and its native handle.</summary>
    public void Dispose()
    {
        if (!_ownsMutex)
            return;
        if (Environment.CurrentManagedThreadId != _ownerThreadId)
            throw new InvalidOperationException("The SmartBP lifecycle mutex must be released by the thread that acquired it.");

        _ownsMutex = false;
        try
        {
            if (!ReleaseMutex(_mutex))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not release the SmartBP lifecycle mutex.");
        }
        finally
        {
            _mutex.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        internal int Length;
        internal IntPtr SecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)] internal bool InheritHandle;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true,
        EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(
        string stringSecurityDescriptor,
        uint stringSdRevision,
        out IntPtr securityDescriptor,
        out uint securityDescriptorSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateMutexW")]
    private static extern SafeWaitHandle CreateMutex(
        ref SecurityAttributes mutexAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool initialOwner,
        string name);

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "WaitForSingleObject")]
    private static extern uint WaitForSingleObject(SafeWaitHandle handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "ReleaseMutex")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReleaseMutex(SafeWaitHandle handle);

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "LocalFree")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
