using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PsiTun.Services;

/// <summary>
/// Job-объект с флагом <c>KILL_ON_JOB_CLOSE</c>: дочерний процесс живёт ровно
/// столько же, сколько клиент. Без этого mihomo переживает снятие задачи или
/// падение PsiTun, остаётся с поднятым TUN и пустым маршрутом по умолчанию —
/// машина теряет выход, а причина не видна: в диспетчере задач виноватого нет.
///
/// Закрытие последнего дескриптора job-объекта ядро выполняет само при любом
/// завершении процесса, включая <c>TerminateProcess</c> из диспетчера задач.
/// Обработчики выхода для этого не нужны.
/// </summary>
public static class ProcessJob
{
    private const int ExtendedLimitInformationClass = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x2000;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(
        IntPtr job, int infoClass, ref JobObjectExtendedLimitInformation info, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    /// <summary>
    /// Помещает процесс в новый job с запретом пережить владельца. Возвращает
    /// дескриптор job-объекта; <see cref="IntPtr.Zero"/>, если система отказала —
    /// тогда остаётся прежнее поведение, и вызывающий обязан это пережить.
    /// </summary>
    public static IntPtr Attach(Process process)
    {
        if (process.HasExited) return IntPtr.Zero;

        var job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero) return IntPtr.Zero;

        var info = new JobObjectExtendedLimitInformation();
        info.BasicLimitInformation.LimitFlags = JobObjectLimitKillOnJobClose;

        if (!SetInformationJobObject(job, ExtendedLimitInformationClass, ref info, Marshal.SizeOf<JobObjectExtendedLimitInformation>())
            || !AssignProcessToJobObject(job, process.Handle))
        {
            CloseHandle(job);
            return IntPtr.Zero;
        }

        return job;
    }

    /// <summary>Закрывает дескриптор. Если процесс ещё жив, он будет снят.</summary>
    public static void Release(IntPtr job)
    {
        if (job == IntPtr.Zero) return;
        CloseHandle(job);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }
}

