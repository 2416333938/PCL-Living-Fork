// SPDX-License-Identifier: MPL-2.0
using System;
using System.Threading;
using System.Threading.Tasks;

namespace PCLCS;

/// <summary>Return large transient page allocations once navigation has settled.</summary>
public sealed class PageMemoryScope
{
    private const long MiB = 1024 * 1024;
    private static int revision;
    private static int pending;
    private long? start;
    private bool postponed;

    public void Enter(bool preview = false)
    {
        if (start.HasValue) return;
        start = GC.GetTotalAllocatedBytes();
        // Returning to a lightweight parent page should postpone, not discard, the
        // preview's pending cleanup.
        postponed = preview && Interlocked.Exchange(ref pending, 0) != 0;
        if (!preview && Volatile.Read(ref pending) != 0) ScheduleTrim();
    }

    public void Leave(bool shellChange = false)
    {
        if (start is not long baseline) return;
        start = null;
        // Small lists and ordinary page switches should not induce a full collection.
        if (!shellChange && !postponed && GC.GetTotalAllocatedBytes() - baseline < 64 * MiB) return;
        ScheduleTrim();
    }

    public static void ScheduleTrim()
    {
        int ticket = Interlocked.Increment(ref revision);
        Volatile.Write(ref pending, ticket);
        _ = ReclaimAsync(ticket);
    }

    private static async Task ReclaimAsync(int ticket)
    {
        // No page or dispatcher reference. Coalesce rapid reopen/close sequences.
        await Task.Delay(2500).ConfigureAwait(false);
        if (Interlocked.CompareExchange(ref pending, 0, ticket) != ticket) return;
        if (Math.Max(GC.GetTotalMemory(false), GC.GetGCMemoryInfo().TotalCommittedBytes) < 80 * MiB) return;
        // Normal collections can leave the now empty large-object segments committed.
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }
}
