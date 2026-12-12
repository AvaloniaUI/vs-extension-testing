// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for more information.

namespace Xunit.Harness
{
    using System;
    using System.Collections.Concurrent;
    using System.Diagnostics;
    using System.Linq;
    using System.Runtime.InteropServices;
    using System.Threading;

    /// <summary>
    /// Tracks the Visual Studio instances the harness starts, so that none is left running after
    /// the test run.
    /// </summary>
    /// <remarks>
    /// <para>The harness closes each instance when its test collection finishes.
    /// <see cref="EndRemaining"/> runs at the end of the test run and ends any instance that is
    /// still running, for example because closing it failed.</para>
    /// <para>Neither runs when the test process is killed: a cancelled or aborted Test Explorer
    /// run, vstest's hang timeout, the build's execution timeout, or a crash. For that, each
    /// instance is also added to a Windows job. The job handle is never closed, so Windows closes
    /// it when the test process exits and ends every process in the job. Child processes that ask
    /// to break away from the job may do so, so that they still start.</para>
    /// </remarks>
    internal static class VisualStudioProcessJob
    {
        private const uint JobObjectLimitBreakawayOk = 0x00000800;
        private const uint JobObjectLimitKillOnJobClose = 0x00002000;
        private const int JobObjectExtendedLimitInformation = 9;

        private static readonly Lazy<IntPtr> Job = new Lazy<IntPtr>(CreateJob, LazyThreadSafetyMode.ExecutionAndPublication);

        private static readonly ConcurrentDictionary<int, Process> Processes = new ConcurrentDictionary<int, Process>();

        /// <summary>
        /// Tracks <paramref name="process"/> and adds it to the job. Failure to add it to the job
        /// is recorded and otherwise ignored.
        /// </summary>
        public static void Add(Process process)
        {
            Processes[process.Id] = process;

            try
            {
                var job = Job.Value;
                if (job == IntPtr.Zero)
                {
                    return;
                }

                if (!AssignProcessToJobObject(job, process.Handle))
                {
                    DataCollectionService.RecordHarnessPhase(
                        $"process-job: could not add devenv (PID {process.Id}) to the job (Win32 error {Marshal.GetLastWin32Error()})");
                }
            }
            catch (Exception e)
            {
                DataCollectionService.RecordHarnessPhase($"process-job: could not add a process to the job ({e.GetType().Name}: {e.Message})");
            }
        }

        /// <summary>
        /// Ends every tracked instance that is still running, and the processes it started.
        /// Call it once no test needs an instance any more.
        /// </summary>
        public static void EndRemaining()
        {
            var remaining = Processes.Values.Where(IsRunning).ToArray();
            Processes.Clear();

            if (remaining.Length > 0)
            {
                DataCollectionService.RecordHarnessPhase(
                    $"process-job: ending Visual Studio left running at the end of the run (PIDs {string.Join(", ", remaining.Select(process => process.Id))})");
            }

            // Ends the helper processes the instances started too, such as MSBuild nodes.
            if (Job.IsValueCreated && Job.Value != IntPtr.Zero && !TerminateJobObject(Job.Value, 1))
            {
                DataCollectionService.RecordHarnessPhase($"process-job: TerminateJobObject failed (Win32 error {Marshal.GetLastWin32Error()})");
            }

            // Covers instances that could not be added to the job.
            foreach (var process in remaining)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill();
                        process.WaitForExit(10000);
                    }
                }
                catch (Exception e)
                {
                    DataCollectionService.RecordHarnessPhase($"process-job: could not end devenv (PID {process.Id}) ({e.GetType().Name}: {e.Message})");
                }
            }
        }

        private static bool IsRunning(Process process)
        {
            try
            {
                return !process.HasExited;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static IntPtr CreateJob()
        {
            var job = CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero)
            {
                DataCollectionService.RecordHarnessPhase($"process-job: CreateJobObject failed (Win32 error {Marshal.GetLastWin32Error()})");
                return IntPtr.Zero;
            }

            var information = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                {
                    LimitFlags = JobObjectLimitKillOnJobClose | JobObjectLimitBreakawayOk,
                },
            };

            var length = Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION));
            var buffer = Marshal.AllocHGlobal(length);
            try
            {
                Marshal.StructureToPtr(information, buffer, fDeleteOld: false);
                if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, buffer, (uint)length))
                {
                    DataCollectionService.RecordHarnessPhase($"process-job: SetInformationJobObject failed (Win32 error {Marshal.GetLastWin32Error()})");
                    CloseHandle(job);
                    return IntPtr.Zero;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }

            return job;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateJobObject(IntPtr jobAttributes, string? name);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetInformationJobObject(IntPtr job, int jobObjectInformationClass, IntPtr jobObjectInformation, uint jobObjectInformationLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool TerminateJobObject(IntPtr job, uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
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
        private struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }
    }
}
