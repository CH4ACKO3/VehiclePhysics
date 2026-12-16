using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace CH4AcKO3.ImmersionCore.Profiling
{
    public enum ProfileDomain : byte
    {
        MainThread = 0,
        RenderThread = 1,
        WorkerThread = 2,
        EffectPack = 3,
        RenderPack = 4
    }

    public struct ScopeSnapshot
    {
        public string Id;
        public string DisplayName;
        public ProfileDomain Domain;
        public double LastMs;
        public double AvgMs;
        public double PeakMs;
        public int CallsPerSec;
        public int FaultCount;
        public bool Active;
    }

    /// <summary>
    /// Zero-GC, thread-safe fixed-slot performance profiler built into ImmersionCore.
    /// Safe for concurrent updates from MainThread, Waylith RenderThread, and VFX WorkerThread.
    /// </summary>
    public static class ImmersionProfiler
    {
        public const int MaxScopes = 64;

        private struct Slot
        {
            public bool Used;
            public string Id;
            public string DisplayName;
            public ProfileDomain Domain;
            public long LastElapsedTicks;
            public double AvgMs;
            public double PeakMs;
            public int WindowCalls;
            public int LastWindowCalls;
            public long WindowStartTimestamp;
            public int FaultCount;
        }

        private static readonly Slot[] Slots = new Slot[MaxScopes];
        private static readonly ConcurrentDictionary<string, int> HandleById = new(StringComparer.OrdinalIgnoreCase);
        private static readonly object RegLock = new();
        private static int slotCount;

        private static readonly double TicksToMs = 1000.0 / Math.Max(1L, Stopwatch.Frequency);
        private static readonly long OneSecTicks = Math.Max(1L, Stopwatch.Frequency);

        public static int RegisterScope(string id, string displayName, ProfileDomain domain)
        {
            if (string.IsNullOrEmpty(id))
            {
                return -1;
            }
            if (HandleById.TryGetValue(id, out int existing))
            {
                return existing;
            }

            lock (RegLock)
            {
                if (HandleById.TryGetValue(id, out existing))
                {
                    return existing;
                }
                if (slotCount >= MaxScopes)
                {
                    return -1;
                }
                int idx = slotCount++;
                Slots[idx] = new Slot
                {
                    Used = true,
                    Id = id,
                    DisplayName = string.IsNullOrEmpty(displayName) ? id : displayName,
                    Domain = domain,
                    WindowStartTimestamp = Stopwatch.GetTimestamp()
                };
                HandleById[id] = idx;
                return idx;
            }
        }

        public static long Begin()
        {
            return Stopwatch.GetTimestamp();
        }

        public static void End(int handle, long startTimestamp)
        {
            if ((uint)handle >= (uint)MaxScopes || startTimestamp <= 0)
            {
                return;
            }
            long now = Stopwatch.GetTimestamp();
            long elapsed = now - startTimestamp;
            if (elapsed < 0)
            {
                elapsed = 0;
            }

            ref Slot s = ref Slots[handle];
            double ms = elapsed * TicksToMs;
            s.LastElapsedTicks = elapsed;
            double prevAvg = s.AvgMs;
            s.AvgMs = prevAvg <= 0.000001 ? ms : prevAvg * 0.92 + ms * 0.08;
            if (ms > s.PeakMs)
            {
                s.PeakMs = ms;
            }

            int wc = Interlocked.Increment(ref s.WindowCalls);
            long wStart = Volatile.Read(ref s.WindowStartTimestamp);
            if (now - wStart >= OneSecTicks)
            {
                s.LastWindowCalls = wc;
                Interlocked.Exchange(ref s.WindowCalls, 0);
                Volatile.Write(ref s.WindowStartTimestamp, now);
            }
        }

        public static void RecordFault(int handle)
        {
            if ((uint)handle < (uint)MaxScopes)
            {
                Interlocked.Increment(ref Slots[handle].FaultCount);
            }
        }

        public static void ResetPeaks()
        {
            int n = slotCount;
            for (int i = 0; i < n; i++)
            {
                Slots[i].PeakMs = 0.0;
                Slots[i].AvgMs = 0.0;
                Slots[i].LastElapsedTicks = 0;
                Slots[i].LastWindowCalls = 0;
                Interlocked.Exchange(ref Slots[i].WindowCalls, 0);
            }
        }

        public static void CopySnapshots(
            List<ScopeSnapshot> dest,
            out double mainAvgMs,
            out double renderAvgMs,
            out double workerAvgMs)
        {
            dest.Clear();
            mainAvgMs = 0.0;
            renderAvgMs = 0.0;
            workerAvgMs = 0.0;

            long now = Stopwatch.GetTimestamp();
            int n = slotCount;
            for (int i = 0; i < n; i++)
            {
                ref Slot s = ref Slots[i];
                if (!s.Used)
                {
                    continue;
                }

                long wStart = Volatile.Read(ref s.WindowStartTimestamp);
                if (now - wStart > OneSecTicks * 2L && s.WindowCalls == 0)
                {
                    s.LastWindowCalls = 0;
                }

                bool active = s.LastWindowCalls > 0 || Volatile.Read(ref s.WindowCalls) > 0 || (now - wStart < OneSecTicks * 2L && s.LastElapsedTicks > 0);
                double lastMs = s.LastElapsedTicks * TicksToMs;
                int cps = s.LastWindowCalls > 0 ? s.LastWindowCalls : Volatile.Read(ref s.WindowCalls);

                if (s.Domain == ProfileDomain.MainThread || s.Domain == ProfileDomain.EffectPack)
                {
                    if (active) mainAvgMs += s.AvgMs;
                }
                else if (s.Domain == ProfileDomain.RenderThread || s.Domain == ProfileDomain.RenderPack)
                {
                    if (active) renderAvgMs += s.AvgMs;
                }
                else if (s.Domain == ProfileDomain.WorkerThread)
                {
                    if (active) workerAvgMs += s.AvgMs;
                }

                dest.Add(new ScopeSnapshot
                {
                    Id = s.Id,
                    DisplayName = s.DisplayName,
                    Domain = s.Domain,
                    LastMs = lastMs,
                    AvgMs = s.AvgMs,
                    PeakMs = s.PeakMs,
                    CallsPerSec = cps,
                    FaultCount = s.FaultCount,
                    Active = active
                });
            }
        }
    }
}
