using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace PeakWebcam.Media
{
    // Every ffmpeg child belongs to a Windows Job. A PEAK crash closes the job handle
    // and Windows terminates its children, including a capture stuck in a driver.
    // The job also pins the children to BELOW_NORMAL priority so the game wins CPU contention.
    public sealed class OwnedProcess : IDisposable
    {
        const uint KillOnJobClose = 0x2000, LimitPriorityClass = 0x20, BelowNormalPriorityClass = 0x4000, Synchronize = 0x00100000, ThreadTerminate = 0x0001;
        // Mono's Process.Start (unlike .NET's) has no process-wide lock and keeps the child ends of
        // the redirected pipes inheritable until CreateProcess returns. Two starts on different threads
        // (decoder workers, capture supervisor, enumeration) could each inherit the other's pipe ends,
        // so a killed child's reader never saw EOF and its writer blocked. Every start in the plugin
        // goes through here.
        static readonly object StartLock = new object();
        readonly Process process;
        readonly LinuxBridgeProcess linux;
        readonly IntPtr job;
        readonly ExitWait exit;
        readonly Stream input, output;
        readonly StringBuilder errors = new StringBuilder();
        readonly Thread errorThread;
        readonly StreamReader errReader;
        // Native handles of the threads that block on this child's pipes (TrackIo). Guarded by ioThreads.
        readonly System.Collections.Generic.List<IoThread> ioThreads = new System.Collections.Generic.List<IoThread>(3);
        struct IoThread { public Thread Thread; public IntPtr Handle; }
        int stopped, disposed;
        public int Id { get; }
        public Stream Input => linux != null ? linux.Input : input;
        public Stream Output => linux != null ? linux.Output : output;
        // Mono's Process.HasExited allocates a finalizable wait handle per call; this is polled
        // several times per frame, so a single duplicated handle is waited on instead.
        public bool Alive { get { if (linux != null) return linux.Alive; try { return Volatile.Read(ref stopped) == 0 && !exit.WaitOne(0); } catch { return false; } } }
        public string Error { get { if (linux != null) return linux.Error; lock (errors) return errors.ToString(); } }
        public int ExitCode { get { if (linux != null) return linux.ExitCode; try { return exit.WaitOne(0) ? process.ExitCode : int.MinValue; } catch { return int.MinValue; } } }

        // captureErrors=false leaves stderr unredirected (no drain thread); use it only with
        // "-loglevel quiet" so nothing is written to the inherited handle. Ignored by the Linux bridge.
        public OwnedProcess(string executable, string args, bool captureErrors = true)
        {
            if (executable != null && executable.StartsWith(LinuxBridgeProcess.Prefix, StringComparison.Ordinal))
            {
                linux = new LinuxBridgeProcess(executable.Substring(LinuxBridgeProcess.Prefix.Length), args); Id = linux.Id; return;
            }
            if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable)) throw new FileNotFoundException("ffmpeg.exe not found", executable);
            job = CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
            var limits = new JobLimits(); limits.Basic.LimitFlags = KillOnJobClose | LimitPriorityClass; limits.Basic.Priority = BelowNormalPriorityClass;
            if (!SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf(typeof(JobLimits)))) { CloseHandle(job); throw new System.ComponentModel.Win32Exception(); }
            try
            {
                var info = new ProcessStartInfo(executable, args)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = captureErrors,
                    WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(executable))
                };
                // Only the start itself creates inheritable handles; job assignment and DuplicateHandle stay outside.
                lock (StartLock) process = Process.Start(info);
                if (process == null) throw new InvalidOperationException("ffmpeg did not start");
                Id = process.Id;
                if (!AssignProcessToJobObject(job, process.Handle)) throw new System.ComponentModel.Win32Exception();
                IntPtr self = GetCurrentProcess(), handle;
                if (!DuplicateHandle(self, process.Handle, self, out handle, Synchronize, false, 0)) throw new System.ComponentModel.Win32Exception();
                exit = new ExitWait(new SafeWaitHandle(handle, true));
                input = process.StandardInput.BaseStream; output = process.StandardOutput.BaseStream;
                if (captureErrors) { errReader = process.StandardError; errorThread = new Thread(DrainErrors) { IsBackground = true, Name = "PWC stderr", Priority = ThreadPriority.BelowNormal }; errorThread.Start(); }
            }
            catch
            {
                try { if (process != null && !process.HasExited) { process.Kill(); process.WaitForExit(2000); } } catch { }
                CloseStreams();
                exit?.Dispose(); process?.Dispose(); CloseHandle(job); throw;
            }
        }

        void DrainErrors()
        {
            TrackIo();
            try
            {
                string line; while ((line = errReader.ReadLine()) != null)
                {
                    lock (errors) { if (errors.Length > 65536) errors.Remove(0, errors.Length - 32768); errors.AppendLine(line.Length > 2048 ? line.Substring(0, 2048) : line); }
                }
            }
            catch (ObjectDisposedException) { }
            catch (IOException) { }
            catch (InvalidOperationException) { }
            catch (OperationCanceledException) { }
        }
        public void SignalStop()
        {
            if (linux != null) { linux.SignalStop(); return; }
            if (Interlocked.Exchange(ref stopped, 1) == 0) TerminateJobObject(job, 1);
        }
        public bool Reap(int timeout = 3000)
        {
            if (linux != null) return linux.Reap(timeout);
            SignalStop();
            try { return exit.WaitOne(timeout); } catch (ObjectDisposedException) { return true; }
        }
        // Called by a thread that is about to block on Input/Output/stderr of this child. If an
        // inherited copy of a pipe end (another process's spawn) keeps a pipe open after the child
        // died, Join cancels that thread's pending synchronous read/write instead of waiting forever.
        public void TrackIo()
        {
            if (linux != null) return;
            IntPtr handle = OpenThread(ThreadTerminate, false, GetCurrentThreadId());
            if (handle == IntPtr.Zero) return;
            lock (ioThreads) { if (Volatile.Read(ref disposed) != 0) { CloseHandle(handle); return; } ioThreads.Add(new IoThread { Thread = Thread.CurrentThread, Handle = handle }); }
        }
        // Cancels pending synchronous pipe I/O of the given tracked thread, or of every tracked thread
        // when thread is null (the cancelled call throws IOException/OperationCanceledException in that
        // thread). Only for teardown.
        public void CancelPendingIo(Thread thread = null)
        {
            lock (ioThreads) foreach (var io in ioThreads) if (thread == null || io.Thread == thread) CancelSynchronousIo(io.Handle);
        }
        // Teardown join for a thread that reads or writes this child's pipes: a short wait, then
        // cancel pending I/O, then the rest of the timeout.
        public bool Join(Thread thread, int timeout)
        {
            if (thread == null) return true;
            int first = Math.Min(200, timeout);
            if (thread.Join(first)) return true;
            CancelPendingIo(thread);
            return thread.Join(Math.Max(0, timeout - first));
        }
        // Mono's Process.Close skips standard streams once their getters were used (sync mode), so
        // the parent's pipe ends would stay open until the finalizer ran.
        void CloseStreams()
        {
            try { input?.Dispose(); } catch { }
            try { output?.Dispose(); } catch { }
            try { errReader?.Dispose(); } catch { }
        }
        public void FinishInput() { if (linux != null) { linux.FinishInput(); return; } try { process.StandardInput.Close(); } catch { } }
        public bool Wait(int milliseconds) { if (linux != null) return linux.Wait(milliseconds); try { return exit.WaitOne(milliseconds); } catch { return true; } }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            if (linux != null) { linux.Dispose(); return; }
            bool reaped = Reap();
            CloseHandle(job);
            if (!reaped) { try { reaped = exit.WaitOne(2000); } catch { } }
            Join(errorThread, 1000);
            CloseStreams();
            lock (ioThreads) { foreach (var io in ioThreads) CloseHandle(io.Handle); ioThreads.Clear(); }
            exit.Dispose();
            process.Dispose();
            if (!reaped) throw new InvalidOperationException("Owned ffmpeg process could not be reaped: " + Id);
        }
        public static string Quote(string value)
        {
            if (value == null) return "\"\"";
            var b = new StringBuilder("\""); int slashes = 0;
            foreach (char c in value)
            {
                if (c == '\\') { slashes++; continue; }
                if (c == '\"') { b.Append('\\', slashes * 2 + 1); b.Append(c); slashes = 0; continue; }
                b.Append('\\', slashes); slashes = 0; b.Append(c);
            }
            return b.Append('\\', slashes * 2).Append('"').ToString();
        }

        sealed class ExitWait : WaitHandle { public ExitWait(SafeWaitHandle handle) { SafeWaitHandle = handle; } }
        [StructLayout(LayoutKind.Sequential)] struct BasicLimits { public long PerProcess, PerJob; public uint LimitFlags; public UIntPtr Min, Max; public uint Active; public UIntPtr Affinity; public uint Priority, Scheduling; }
        [StructLayout(LayoutKind.Sequential)] struct Io { public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes; }
        [StructLayout(LayoutKind.Sequential)] struct JobLimits { public BasicLimits Basic; public Io Io; public UIntPtr ProcessMemory, JobMemory, PeakProcess, PeakJob; }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CreateJobObject(IntPtr attrs, string name);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetInformationJobObject(IntPtr job, int kind, ref JobLimits data, uint size);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool TerminateJobObject(IntPtr job, uint code);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool DuplicateHandle(IntPtr sourceProcess, IntPtr source, IntPtr targetProcess, out IntPtr target, uint access, bool inherit, uint options);
        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenThread(uint access, bool inherit, uint threadId);
        [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool CancelSynchronousIo(IntPtr thread);
    }
}
