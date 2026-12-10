// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace AWLauncherWpf
{
    internal enum AwWarmKind
    {
        // numpy + soundfile + Pillow, no Matplotlib: Frequency analysis and PNG encoding.
        Light = 0,
        // Light + Matplotlib: the Real-Time spectrogram preview.
        Full = 1
    }

    // Keeps at most ONE idle, already-imported AW.exe per kind (AW.exe --warm-light /
    // --warm) and hands it to the next window, so a session no longer pays process
    // process startup and library imports.
    //
    // Hand-off contract (see "Warm worker" in AW.py):
    //  * The pooled process is started with stdin/stdout/stderr redirected and
    //    NOTHING read from any of them, so the caller can attach exactly what a cold
    //    start would use: BeginErrorReadLine() or StandardError.ReadToEndAsync(),
    //    StandardOutput.BaseStream for the binary protocols, StandardInput for control
    //    lines or raw pixels.
    //  * TryStartSession() writes one UTF-8 line "AWWARM1 <arguments>\n" (the same
    //    argument string a cold ProcessStartInfo would carry) and returns the Process.
    //    Everything written to stdin afterwards is the mode's normal stdin.
    //  * A worker serves exactly one command and exits. A replacement is started in
    //    the background shortly after every hand-off.
    //  * Idle workers are released by closing stdin (EOF = clean exit), after
    //    IdleTimeout, on memory pressure, when the pool is disabled and on Shutdown().
    //    If the launcher dies, the pipe closes and idle workers exit by themselves.
    //  * The pool is keyed by (exe path, temp-folder override): a worker started for
    //    another configuration is never handed out.
    //  * Every failure answers "false": the caller then starts AW.exe cold, exactly as
    //    it did before the pool existed.
    internal static class AwWarmPool
    {
        private const string CommandPrefix = "AWWARM1 ";

        private sealed class Slot
        {
            public Process Proc;
            public string Exe;
            public string Temp;
            public string Takc;   // AW_TAKC_PATH the worker was started with
            public DateTime IdleSince;
        }

        private static readonly object Gate = new object();
        private static readonly object LogGate = new object();
        private static readonly Slot[] Slots = new Slot[2];
        private static readonly bool[] Spawning = new bool[2];
        private static System.Threading.Timer sweepTimer;
        private static bool enabled = true;
        private static bool shutdown;

        // Self-protection: a worker that cannot be started or never reports ready (blocked by security
        // software, policy, a very slow disk ...) only wastes a background process. After this many
        // consecutive failures of one kind that kind stays off until the launcher is restarted; windows
        // then simply use the normal cold start. Declined spawns (low memory) are not failures.
        public const int MaxConsecutiveFailures = 3;
        private static readonly int[] SpawnFailures = new int[2];
        private static readonly bool[] KindDisabled = new bool[2];

        // ---- Tunables ----
        // An unused worker is released after this long (it costs ~40 MB light, ~100 MB full).
        public static TimeSpan IdleTimeout = TimeSpan.FromMinutes(10);
        public static TimeSpan SweepInterval = TimeSpan.FromSeconds(30);
        // Fixed production delay; no environment-variable override is exposed so startup timing
        // remains predictable and cannot be changed by undocumented external configuration.
        public const int ReplenishDelayMs = 400;
        // A new worker is started only while at least this much RAM is available.
        public static long MinAvailableMbToSpawnLight = 768;
        public static long MinAvailableMbToSpawnFull = 1536;
        // Under this much available RAM idle workers older than one minute are released.
        public static long ReleaseIdleBelowAvailableMb = 512;
        public static int WorkerReadyTimeoutMs = 30000;
        private static readonly byte[] ReadyPreamble = Encoding.ASCII.GetBytes("AWWARMREADY1\n");

        private static bool WaitWorkerReady(Process p)
        {
            Task<bool> read = null;
            try
            {
                Stream stream = p.StandardOutput.BaseStream;
                byte[] buffer = new byte[ReadyPreamble.Length];
                read = Task.Run(async () =>
                {
                    int offset = 0;
                    while (offset < buffer.Length)
                    {
                        int n = await stream.ReadAsync(buffer, offset, buffer.Length - offset).ConfigureAwait(false);
                        if (n <= 0) return false;
                        offset += n;
                    }
                    return true;
                });
                if (!read.Wait(WorkerReadyTimeoutMs) || !read.Result) return false;
                for (int i = 0; i < buffer.Length; i++)
                    if (buffer[i] != ReadyPreamble[i]) return false;
                return true;
            }
            catch { return false; }
            finally
            {
                if (read != null)
                    read.ContinueWith(t => { var ignored = t.Exception; },
                        TaskContinuationOptions.OnlyOnFaulted);
            }
        }

        // ---- Hooks (set by MainWindow; defaults keep the class self-contained) ----
        public static Action<ProcessStartInfo, string> ApplyTemp = DefaultApplyTemp;
        public static Action<Process> KillTree = DefaultKillTree;
        public static Action<string> Log;

        public static void WriteLog(string message)
        {
            lock (LogGate)
            {
                try
                {
                    Action<string> sink = Log;
                    if (sink != null) sink(message ?? string.Empty);
                }
                catch { }
            }
        }

        // Returns available physical memory in MB, or -1 when unknown.
        public static Func<long> AvailableMemoryMb = DefaultAvailableMemoryMb;

        public static bool Enabled
        {
            get { lock (Gate) return enabled; }
            set
            {
                lock (Gate) enabled = value;
                if (!value) ReleaseIdleWorkers();
            }
        }

        // Starts missing idle workers for this configuration (and replaces ones that
        // belong to another). Cheap when everything is already warm; safe to call often.
        public static void EnsureWarm(string exePath, string tempOverride)
        {
            if (string.IsNullOrEmpty(exePath)) return;
            string temp = tempOverride ?? "";
            var stale = new System.Collections.Generic.List<Process>();
            lock (Gate)
            {
                if (shutdown || !enabled) return;
                for (int k = 0; k < Slots.Length; k++)
                {
                    Slot s = Slots[k];
                    if (s != null && !(Matches(s, exePath, temp) && IsUsable(s.Proc)))
                    {
                        Slots[k] = null;
                        stale.Add(s.Proc);
                    }
                }
            }
            foreach (Process p in stale) Discard(p);
            SpawnAsync(AwWarmKind.Light, exePath, temp, 0);
            SpawnAsync(AwWarmKind.Full, exePath, temp, 0);
        }

        // Tries to run `arguments` (what a cold launch would receive on its command
        // line, e.g. "--spectro-preview \"C:\\a.flac\"") in an idle worker.
        // true: `process` is running that command; attach the usual handlers and
        //       protocol readers, do NOT call Start().
        // false: nothing was started; start AW.exe cold as before.
        public static bool TryStartSession(AwWarmKind kind, string exePath, string tempOverride,
                                           string arguments, out Process process)
        {
            process = null;
            if (string.IsNullOrEmpty(exePath) || string.IsNullOrEmpty(arguments)) return false;
            if (arguments.IndexOf('\n') >= 0 || arguments.IndexOf('\r') >= 0) return false;
            // AW.py accepts at most 64 KiB for the initial AWWARM1 line. Reject
            // longer commands before taking a slot or writing to its pipe; the
            // caller will use the normal cold ProcessStartInfo path.
            if (Encoding.UTF8.GetByteCount(CommandPrefix + arguments) > 65536) return false;
            string temp = tempOverride ?? "";
            Slot slot;
            Process stale = null;
            lock (Gate)
            {
                if (shutdown || !enabled) return false;
                slot = Slots[(int)kind];
                Slots[(int)kind] = null;
                if (slot != null && !(Matches(slot, exePath, temp) && IsUsable(slot.Proc)))
                {
                    stale = slot.Proc;
                    slot = null;
                }
            }
            if (stale != null) Discard(stale);
            if (slot == null)
            {
                SpawnAsync(kind, exePath, temp, 0);     // warm for the next window
                return false;
            }

            Process p = slot.Proc;
            try
            {
                try { p.PriorityClass = ProcessPriorityClass.Normal; } catch { }
                byte[] line = new UTF8Encoding(false).GetBytes(CommandPrefix + arguments + "\n");
                Stream stdin = p.StandardInput.BaseStream;
                stdin.Write(line, 0, line.Length);
                stdin.Flush();
            }
            catch
            {
                Discard(p);                              // pipe broken: worker died after the check
                SpawnAsync(kind, exePath, temp, 0);
                return false;
            }
            SpawnAsync(kind, exePath, temp, ReplenishDelayMs);
            process = p;
            WriteLog("[warm] handoff " + kind.ToString().ToLowerInvariant() + " pid=" + SafePid(p));
            return true;
        }

        // Releases every idle worker (the pool stays usable and refills on demand).
        public static void ReleaseIdleWorkers()
        {
            var taken = new System.Collections.Generic.List<Process>();
            lock (Gate)
            {
                for (int k = 0; k < Slots.Length; k++)
                {
                    if (Slots[k] != null) taken.Add(Slots[k].Proc);
                    Slots[k] = null;
                }
            }
            foreach (Process p in taken) Discard(p);
        }

        // Application exit: stop everything and refuse further requests.
        public static void Shutdown()
        {
            var taken = new System.Collections.Generic.List<Process>();
            lock (Gate)
            {
                shutdown = true;
                if (sweepTimer != null) { sweepTimer.Dispose(); sweepTimer = null; }
                for (int k = 0; k < Slots.Length; k++)
                {
                    if (Slots[k] != null) taken.Add(Slots[k].Proc);
                    Slots[k] = null;
                }
            }
            var tasks = new System.Collections.Generic.List<Task>();
            foreach (Process p in taken)
            {
                Process captured = p;
                try { captured.StandardInput.Close(); } catch { }
                tasks.Add(Task.Run(() =>
                {
                    try { KillTree(captured); } catch { }
                    try { captured.Dispose(); } catch { }
                }));
            }
            try { Task.WaitAll(tasks.ToArray(), 1500); } catch { }
        }


        private static string SafePid(Process p)
        {
            try { return p == null ? "?" : p.Id.ToString(CultureInfo.InvariantCulture); }
            catch { return "?"; }
        }

        private static bool Matches(Slot s, string exe, string temp)
        {
            // A worker reads AW_TAKC_PATH once, at start-up: after the user picks another Takc.exe
            // the old idle workers no longer match and are replaced.
            return string.Equals(s.Exe, exe, StringComparison.OrdinalIgnoreCase)
                && string.Equals(s.Temp, temp, StringComparison.OrdinalIgnoreCase)
                && string.Equals(s.Takc ?? "", TakcLocator.CurrentEnvironmentValue(), StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsUsable(Process p)
        {
            try { return p != null && !p.HasExited; } catch { return false; }
        }

        private static bool MemoryAllows(AwWarmKind kind)
        {
            long available;
            try { available = AvailableMemoryMb(); } catch { return true; }
            if (available < 0) return true;
            return available >= (kind == AwWarmKind.Full ? MinAvailableMbToSpawnFull : MinAvailableMbToSpawnLight);
        }

        private static void SpawnAsync(AwWarmKind kind, string exe, string temp, int delayMs)
        {
            int index = (int)kind;
            lock (Gate)
            {
                if (shutdown || !enabled || KindDisabled[index] || Spawning[index] || Slots[index] != null) return;
                Spawning[index] = true;
            }
            Task.Run(() =>
            {
                Process p = null;
                bool failed = false;
                bool readySeen = false;
                string takcAtSpawn = "";
                try
                {
                    if (delayMs > 0) Thread.Sleep(delayMs);
                    if (!MemoryAllows(kind)) return;
                    takcAtSpawn = TakcLocator.CurrentEnvironmentValue();   // before the process inherits it
                    p = StartWorker(kind, exe, temp);
                    if (p == null) { failed = true; return; }
                    if (!WaitWorkerReady(p)) { failed = true; return; }
                    readySeen = true;
                    lock (Gate) SpawnFailures[index] = 0;
                    int readyPid = p.Id;
                    bool registered = false;
                    lock (Gate)
                    {
                        if (!shutdown && enabled && Slots[index] == null)
                        {
                            Slots[index] = new Slot { Proc = p, Exe = exe, Temp = temp, Takc = takcAtSpawn, IdleSince = DateTime.UtcNow };
                            p = null;
                            EnsureSweepTimerLocked();
                            registered = true;
                        }
                    }
                    if (registered)
                        WriteLog("[warm] ready " + kind.ToString().ToLowerInvariant() + " pid=" + readyPid.ToString(CultureInfo.InvariantCulture));
                }
                catch { failed = !readySeen; }
                finally
                {
                    bool nowDisabled = false;
                    lock (Gate)
                    {
                        Spawning[index] = false;
                        if (failed && !shutdown && enabled && !KindDisabled[index]
                            && ++SpawnFailures[index] >= MaxConsecutiveFailures)
                        {
                            KindDisabled[index] = true;
                            nowDisabled = true;
                        }
                    }
                    if (p != null) Discard(p);          // lost the race / disabled meanwhile / not ready
                    if (nowDisabled)
                        WriteLog("[warm] disabled " + kind.ToString().ToLowerInvariant() + " after "
                                 + MaxConsecutiveFailures.ToString(CultureInfo.InvariantCulture)
                                 + " consecutive failures");
                }
            });
        }

        private static Process StartWorker(AwWarmKind kind, string exe, string temp)
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = kind == AwWarmKind.Full ? "--warm" : "--warm-light",
                WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardErrorEncoding = Encoding.UTF8
            };
            ApplyTemp(psi, temp);
            var p = new Process { StartInfo = psi };
            if (!p.Start()) { p.Dispose(); return null; }
            // Imports at idle must not steal CPU from the window the user is using;
            // the priority is restored to Normal when the worker is handed out.
            try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
            return p;
        }

        private static void EnsureSweepTimerLocked()
        {
            if (sweepTimer == null && !shutdown)
                sweepTimer = new System.Threading.Timer(_ => Sweep(), null, SweepInterval, SweepInterval);
        }

        private static void Sweep()
        {
            var drop = new System.Collections.Generic.List<Process>();
            long available = -1;
            try { available = AvailableMemoryMb(); } catch { }
            DateTime now = DateTime.UtcNow;
            lock (Gate)
            {
                if (shutdown) return;
                for (int k = 0; k < Slots.Length; k++)
                {
                    Slot s = Slots[k];
                    if (s == null) continue;
                    TimeSpan idle = now - s.IdleSince;
                    bool dead = !IsUsable(s.Proc);
                    bool expired = idle > IdleTimeout;
                    bool pressure = available >= 0 && available < ReleaseIdleBelowAvailableMb
                                    && idle > TimeSpan.FromMinutes(1);
                    if (dead || expired || pressure)
                    {
                        Slots[k] = null;
                        drop.Add(s.Proc);
                    }
                }
            }
            foreach (Process p in drop) Discard(p);
        }

        // EOF on stdin is the worker's normal "nobody needs me" signal; kill only if
        // it has not exited shortly afterwards.
        private static void Discard(Process p)
        {
            if (p == null) return;
            try { p.StandardInput.Close(); } catch { }
            Task.Run(() =>
            {
                try { if (!p.WaitForExit(1500)) KillTree(p); } catch { }
                try { p.Dispose(); } catch { }
            });
        }

        private static void DefaultApplyTemp(ProcessStartInfo psi, string customDirectory)
        {
            if (psi == null || string.IsNullOrWhiteSpace(customDirectory)) return;
            psi.EnvironmentVariables["TEMP"] = customDirectory;
            psi.EnvironmentVariables["TMP"] = customDirectory;
            psi.EnvironmentVariables["TMPDIR"] = customDirectory;
            try { psi.EnvironmentVariables["AW_SYSTEM_TEMP"] = Path.GetTempPath(); } catch { }
        }

        private static void DefaultKillTree(Process p)
        {
            try { if (p != null && !p.HasExited) p.Kill(); } catch { }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatusEx
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "GlobalMemoryStatusEx")]
        private static extern bool GlobalMemoryStatusExNative(ref MemoryStatusEx buffer);

        private static long DefaultAvailableMemoryMb()
        {
            try
            {
                var status = new MemoryStatusEx();
                status.dwLength = (uint)Marshal.SizeOf(typeof(MemoryStatusEx));
                if (!GlobalMemoryStatusExNative(ref status)) return -1;
                return (long)(status.ullAvailPhys / (1024UL * 1024UL));
            }
            catch { return -1; }     // not Windows / API unavailable: unknown, do not block
        }
    }
}
