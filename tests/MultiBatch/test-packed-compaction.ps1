param([Parameter(Mandatory)][string]$KernelSource)

# Use the staged production arena, relocation, and exact-state pruning code.
$ErrorActionPreference = 'Stop'
$kernel = Join-Path $KernelSource 'src/CoopBots.Kernel/Vendor/ReferenceHotKernel'
$sources = @('State/PackedStateArena.cs', 'Search/HotPackedStateRelocation.cs', 'Search/HotTranspositionTable.cs')
$units = foreach ($path in $sources) {
    (Get-Content -Raw -LiteralPath (Join-Path $kernel $path)) -replace '(?m)^(using [^;]+;|namespace CoopBots\.Kernel\.ReferenceHot;)[ \t]*\r?\n', ''
}
$header = @'
#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
namespace CoopBots.Kernel.ReferenceHot;
internal static class HotLimits { internal const int ArenaSlabBytes = 256, MaxPackedStateBytes = 16; }
internal static class SearchPolicySnapshot { internal const int DefaultTranspositionEntryLimit = 2048; }
internal readonly record struct HotHash128(ulong Lo, ulong Hi);
internal sealed record HotColdSidecar(int Id);
internal static class HotHash
{
    internal static HotHash128 ComputeHash(ReadOnlySpan<byte> packed, HotColdSidecar? cold) => default;
    internal static bool PackedEquals(ReadOnlySpan<byte> left, HotColdSidecar? leftCold,
        ReadOnlySpan<byte> right, HotColdSidecar? rightCold) =>
        left.SequenceEqual(right) && leftCold == rightCold;
}
'@
$test = @'
public static class PackedCompactionTest
{
    private static void Require(bool condition, string failure)
    {
        if (!condition) throw new Exception(failure);
    }

    private static HotStateHandle Store(PackedStateArena arena, byte value)
    {
        arena.Reserve(64).Fill(value);
        return arena.CommitReserved(64);
    }

    public static void Check()
    {
        HotPackedStateRelocation.ThresholdBytes = 128 * 1024;
        using var arena = new PackedStateArena();
        using var tt = new HotTranspositionTable();
        var map = new HotPackedStateRelocation();
        var first = Store(arena, 7);
        var equal = Store(arena, 7);
        var different = Store(arena, 8);
        var elsewhere = Store(arena, 9);
        while (elsewhere.BlockIndex == first.BlockIndex) elsewhere = Store(arena, 9);

        int cursor = 0;
        Require(arena.TryNextClosedBlock(ref cursor, out int slab, out int bytes)
            && slab == first.BlockIndex, "locate a closed slab");
        var key = new HotTtProbeData(new(123, 456), 500, 0, 0, 1, 0, 0, 0);
        tt.InsertAdmitted(in key, first, new(1), arena);
        tt.InsertAdmitted(in key, equal, new(2), arena);
        tt.InsertAdmitted(in key, different, new(3), arena);
        tt.InsertAdmitted(in key, elsewhere, new(4), arena);
        map.Start(slab);
        map.Add(first);
        map.Add(first);
        tt.MarkPackedStates(map, static () => { }, CancellationToken.None);
        Require(!map.TryCopy(arena, bytes, 10_000, CancellationToken.None), "skip an unprofitable copy");
        // Start a fresh accounting slice after a failed attempt.
        map.Start(slab);
        map.Add(first);
        tt.MarkPackedStates(map, static () => { }, CancellationToken.None);
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            try
            {
                map.TryCopy(arena, bytes, 64, cancelled.Token);
                throw new Exception("cancelled copy completed");
            }
            catch (OperationCanceledException) { }
            Require(arena.GetSpan(first)[0] == 7, "cancelled copy damaged source");
        }
        long before = arena.TotalCommittedBytes;
        Require(map.TryCopy(arena, bytes, 64, CancellationToken.None), "copy the selected slab");
        Require(map.Remap(first) == map.Remap(equal), "identical images use one new handle");
        Require(map.Remap(first) != map.Remap(different), "hash collisions cannot alias different bytes");
        Require(map.Remap(elsewhere) == elsewhere, "other slabs keep their handles");
        tt.RelocatePackedStates(map);
        arena.ReleaseClosedBlock(slab);
        Require(arena.TotalCommittedBytes == before - bytes + 128, "one slab was returned");
        Require(arena.GetSpan(map.Remap(first))[0] == 7, "frontier bytes preserved");
        Require(arena.GetSpan(map.Remap(different))[0] == 8, "collision bytes preserved");
        Require(arena.GetSpan(elsewhere)[0] == 9, "other slab remained valid");

        var worse = key with { Score = 400 };
        Require(tt.CheckDominance(in worse, arena.GetSpan(map.Remap(first)), new(1), arena, out _)
            == HotTtResult.Dominated, "first sidecar retained");
        Require(tt.CheckDominance(in worse, arena.GetSpan(map.Remap(first)), new(2), arena, out _)
            == HotTtResult.Dominated, "second sidecar retained");
        Require(tt.CheckDominance(in worse, arena.GetSpan(map.Remap(first)), new(3), arena, out _)
            == HotTtResult.Admitted, "sidecars are never merged");

        for (int i = 0; i < 16; i++)
            Require(Store(arena, 12).BlockIndex != slab, "retired handle index was reused in the active arena");
        bool staleRejected = false;
        try { _ = arena.GetSpan(first); }
        catch (InvalidOperationException) { staleRejected = true; }
        Require(staleRejected && arena.GetSpan(elsewhere)[0] == 9, "retired handle cannot read other snapshots");
        arena.Reset();
        Require(arena.TotalCommittedBytes == 0 && Store(arena, 15).BlockIndex == 0, "reset after reclaim");
        Console.WriteLine("PASS: one-slab reclaim, unchanged handles, exact pruning, and cancellation");
    }
}
'@
Add-Type -TypeDefinition ($header + "`n" + ($units -join "`n") + "`n" + $test) -Language CSharp
[CoopBots.Kernel.ReferenceHot.PackedCompactionTest]::Check()
