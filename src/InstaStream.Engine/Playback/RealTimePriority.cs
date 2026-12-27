using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace InstaStream.Engine.Playback;

/// <summary>
/// Keeps broadcast playout responsive when the window is minimized or occluded on Windows 10/11
/// by opting out of EcoQoS / timer-resolution power throttling, registering media threads with MMCSS,
/// and providing high-resolution waitable-timer sleeps independent of global timeBeginPeriod(1).
/// </summary>
public static class RealTimePriority
{
    private const int ProcessPowerThrottlingClass = 4;
    private const uint PROCESS_POWER_THROTTLING_CURRENT_VERSION = 1;
    private const uint PROCESS_POWER_THROTTLING_EXECUTION_SPEED = 0x1;
    private const uint PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION = 0x4;

    private const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x00000002;
    private const uint TIMER_ALL_ACCESS = 0x1F0003;
    private const uint WAIT_OBJECT_0 = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_POWER_THROTTLING_STATE
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessInformation(
        IntPtr hProcess,
        int processInformationClass,
        ref PROCESS_POWER_THROTTLING_STATE processInformation,
        uint processInformationSize);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("avrt.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr AvSetMmThreadCharacteristicsW(string taskName, ref uint taskIndex);

    [DllImport("avrt.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AvRevertMmThreadCharacteristics(IntPtr avrtHandle);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWaitableTimerExW(
        IntPtr lpTimerAttributes,
        string? lpTimerName,
        uint dwFlags,
        uint dwDesiredAccess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWaitableTimer(
        IntPtr hTimer,
        ref long pDueTime,
        int lPeriod,
        IntPtr pfnCompletionRoutine,
        IntPtr lpArgToCompletionRoutine,
        [MarshalAs(UnmanagedType.Bool)] bool fResume);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForMultipleObjects(
        uint nCount,
        IntPtr[] lpHandles,
        [MarshalAs(UnmanagedType.Bool)] bool bWaitAll,
        uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    /// <summary>
    /// Opts the current process out of Windows 10/11 EcoQoS and occluded-window timer throttling,
    /// and raises priority to AboveNormal so backgrounded playout stays real-time.
    /// </summary>
    public static void DisableProcessPowerThrottling()
    {
        try
        {
            var state = new PROCESS_POWER_THROTTLING_STATE
            {
                Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION,
                ControlMask = PROCESS_POWER_THROTTLING_EXECUTION_SPEED | PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION,
                StateMask = 0
            };
            SetProcessInformation(
                GetCurrentProcess(),
                ProcessPowerThrottlingClass,
                ref state,
                (uint)Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>());
        }
        catch { }

        try
        {
            using var proc = Process.GetCurrentProcess();
            if (proc.PriorityClass < ProcessPriorityClass.AboveNormal)
            {
                proc.PriorityClass = ProcessPriorityClass.AboveNormal;
            }
        }
        catch { }
    }

    /// <summary>
    /// Raises the current thread to AboveNormal and registers it with Windows MMCSS ("Pro Audio")
    /// until disposed. Safe on systems where avrt.dll is unavailable.
    /// </summary>
    public static IDisposable BoostCurrentThread(string mmcssTask = "Pro Audio", ThreadPriority priority = ThreadPriority.AboveNormal)
    {
        ThreadPriority previousPriority = ThreadPriority.Normal;
        bool priorityChanged = false;
        try
        {
            var current = Thread.CurrentThread;
            previousPriority = current.Priority;
            if (current.Priority < priority)
            {
                current.Priority = priority;
                priorityChanged = true;
            }
        }
        catch { }

        IntPtr avrtHandle = IntPtr.Zero;
        try
        {
            uint taskIndex = 0;
            avrtHandle = AvSetMmThreadCharacteristicsW(mmcssTask, ref taskIndex);
        }
        catch { }

        return new ThreadBoostScope(avrtHandle, priorityChanged, previousPriority);
    }

    /// <summary>
    /// Creates a per-loop high-resolution waitable timer (Windows 10 1803+), falling back safely if unsupported.
    /// </summary>
    public static HighResTimer CreateWaitTimer() => new();

    private sealed class ThreadBoostScope : IDisposable
    {
        private IntPtr _avrtHandle;
        private readonly bool _restorePriority;
        private readonly ThreadPriority _previousPriority;

        public ThreadBoostScope(IntPtr avrtHandle, bool restorePriority, ThreadPriority previousPriority)
        {
            _avrtHandle = avrtHandle;
            _restorePriority = restorePriority;
            _previousPriority = previousPriority;
        }

        public void Dispose()
        {
            var handle = Interlocked.Exchange(ref _avrtHandle, IntPtr.Zero);
            if (handle != IntPtr.Zero)
            {
                try { AvRevertMmThreadCharacteristics(handle); } catch { }
            }
            if (_restorePriority)
            {
                try { Thread.CurrentThread.Priority = _previousPriority; } catch { }
            }
        }
    }

    public sealed class HighResTimer : IDisposable
    {
        private IntPtr _timerHandle;
        private readonly IntPtr[] _waitHandles = new IntPtr[2];

        public HighResTimer()
        {
            try
            {
                _timerHandle = CreateWaitableTimerExW(
                    IntPtr.Zero,
                    null,
                    CREATE_WAITABLE_TIMER_HIGH_RESOLUTION,
                    TIMER_ALL_ACCESS);
                if (_timerHandle == IntPtr.Zero)
                {
                    _timerHandle = CreateWaitableTimerExW(IntPtr.Zero, null, 0, TIMER_ALL_ACCESS);
                }
            }
            catch
            {
                _timerHandle = IntPtr.Zero;
            }
        }

        public void Wait(TimeSpan duration, CancellationToken token)
        {
            if (duration <= TimeSpan.Zero || token.IsCancellationRequested) return;

            var timer = _timerHandle;
            if (timer != IntPtr.Zero)
            {
                // Relative due time in negative 100 ns intervals.
                long dueTime = -Math.Max(1L, duration.Ticks);
                if (SetWaitableTimer(timer, ref dueTime, 0, IntPtr.Zero, IntPtr.Zero, false))
                {
                    var cancelHandle = token.WaitHandle.SafeWaitHandle;
                    bool addRef = false;
                    try
                    {
                        cancelHandle.DangerousAddRef(ref addRef);
                        _waitHandles[0] = timer;
                        _waitHandles[1] = cancelHandle.DangerousGetHandle();
                        uint timeoutMs = (uint)Math.Clamp(duration.TotalMilliseconds + 50, 50, uint.MaxValue - 1);
                        uint res = WaitForMultipleObjects(2, _waitHandles, false, timeoutMs);
                        if (res == WAIT_OBJECT_0 || token.IsCancellationRequested)
                        {
                            return;
                        }
                    }
                    finally
                    {
                        if (addRef) cancelHandle.DangerousRelease();
                    }
                }
            }

            if (!token.IsCancellationRequested)
            {
                token.WaitHandle.WaitOne(duration);
            }
        }

        public void Dispose()
        {
            var handle = Interlocked.Exchange(ref _timerHandle, IntPtr.Zero);
            if (handle != IntPtr.Zero)
            {
                try { CloseHandle(handle); } catch { }
            }
        }
    }
}
