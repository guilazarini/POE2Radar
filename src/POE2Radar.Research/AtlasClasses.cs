using POE2Radar.Core;
using POE2Radar.Core.Game;

namespace POE2Radar.Research;

/// <summary>
/// Post-patch Atlas recovery: classify every element class (vtable) in the Atlas panel subtree by the
/// signals a real node class must have — per-instance distinct position, a plausible size, a visible
/// bit that is set, and per-instance distinct (int,int) pairs somewhere in the body (the grid
/// coordinate). Prints the top classes and, for the best candidate, every body offset whose
/// (int,int) pair is distinct per instance, so GridPos can be re-pinned without assuming the old offset.
/// Run with the Atlas OPEN: <c>--atlas-classes</c>.
/// </summary>
internal static class AtlasClasses
{
    private static nint Ptr(MemoryReader r, nint a)
        => r.TryReadStruct<nint>(a, out var p) && p >= 0x10000 && p < 0x7FFFFFFFFFFF ? p : 0;

    public static int Run(ProcessHandle process, MemoryReader reader)
    {
        nint gsSlot = 0;
        foreach (var pat in AobPatterns.GameStateRefs)
            foreach (var s in AobScanner.ScanForResolvedAddresses(process, reader, pat).Distinct())
                if (new Poe2Live(reader, s).TryResolve(out _, out _, out _)) { gsSlot = s; break; }
        if (gsSlot == 0) { Console.WriteLine("Chain not resolved."); return 1; }
        var live = new Poe2Live(reader, gsSlot);
        live.TryResolve(out var igs, out _, out _);
        var uiRoot = Ptr(reader, igs + Poe2.InGameState.UiRoot);
        var first = Ptr(reader, uiRoot + Poe2.UiElement.Children);
        var panel = Ptr(reader, first + Poe2.AtlasPanel.UiRootChildIndex * 8);
        Console.WriteLine($"UiRoot 0x{uiRoot:X}  Atlas panel (child {Poe2.AtlasPanel.UiRootChildIndex}) 0x{panel:X}\n");

        // BFS the panel subtree, grouping by vtable and remembering each element's parent.
        var byVt = new Dictionary<nint, List<nint>>();
        var queue = new Queue<nint>();
        var seen = new HashSet<nint>();
        queue.Enqueue(panel);
        while (queue.Count > 0 && seen.Count < 400000)
        {
            var el = queue.Dequeue();
            if (el == 0 || !seen.Add(el) || Ptr(reader, el + Poe2.UiElement.Self) != el) continue;
            var vt = Ptr(reader, el);
            if (vt != 0) (byVt.TryGetValue(vt, out var l) ? l : byVt[vt] = new()).Add(el);
            var f = Ptr(reader, el + Poe2.UiElement.Children);
            var e = Ptr(reader, el + Poe2.UiElement.ChildrenEnd);
            if (f == 0 || e <= f) continue;
            var n = (int)((e - f) / 8);
            if (n > 20000) continue;
            for (var i = 0; i < n; i++) queue.Enqueue(Ptr(reader, f + i * 8));
        }
        Console.WriteLine($"{seen.Count} elements in the panel subtree, {byVt.Count} distinct classes.\n");

        var rows = new List<(nint Vt, List<nint> L, int VisPct, int RelDistinct, string Size, int ParentCount)>();
        foreach (var (vt, list) in byVt)
        {
            if (list.Count < 30) continue;
            var rel = new HashSet<(int, int)>();
            var sizes = new Dictionary<(int, int), int>();
            var vis = 0;
            var parents = new HashSet<nint>();
            foreach (var el in list.Take(2000))
            {
                reader.TryReadStruct<float>(el + Poe2.UiElement.RelativePos, out var x);
                reader.TryReadStruct<float>(el + Poe2.UiElement.RelativePos + 4, out var y);
                rel.Add(((int)MathF.Round(x), (int)MathF.Round(y)));
                reader.TryReadStruct<float>(el + Poe2.UiElement.SizeW, out var w);
                reader.TryReadStruct<float>(el + Poe2.UiElement.SizeH, out var h);
                var k = ((int)MathF.Round(w), (int)MathF.Round(h));
                sizes[k] = sizes.GetValueOrDefault(k) + 1;
                reader.TryReadStruct<uint>(el + Poe2.UiElement.Flags, out var fl);
                if (((fl >> Poe2.UiElement.FlagVisibleBit) & 1) != 0) vis++;
                parents.Add(Ptr(reader, el + Poe2.UiElement.Parent));
            }
            var tot = Math.Min(list.Count, 2000);
            var sz = sizes.OrderByDescending(kv => kv.Value).First();
            rows.Add((vt, list, vis * 100 / tot, rel.Count, $"{sz.Key.Item1}x{sz.Key.Item2}", parents.Count));
        }

        Console.WriteLine("class vtable          count  vis%  relPosDistinct  modeSize     parents");
        foreach (var r in rows.OrderByDescending(r => r.RelDistinct).ThenByDescending(r => r.L.Count).Take(25))
            Console.WriteLine($"  0x{r.Vt:X}  {r.L.Count,6}  {r.VisPct,3}%  {r.RelDistinct,14}  {r.Size,-11}  {r.ParentCount}");

        // Best candidate = most distinct relative positions (a real node class places each node uniquely).
        var best = rows.OrderByDescending(r => r.RelDistinct).ThenByDescending(r => r.L.Count).FirstOrDefault();
        if (best.L is null) { Console.WriteLine("\nno class with >= 30 instances."); return 1; }
        Console.WriteLine($"\n=== body scan of best candidate 0x{best.Vt:X} ({best.L.Count} instances) ===");
        Console.WriteLine("(int,int) pairs whose distinct-count is high (a grid coordinate), offsets 0..0x500:");
        var sample = best.L.Take(1500).ToList();
        var results = new List<(int Off, int Distinct, int Min1, int Max1, int Min2, int Max2)>();
        for (var off = 0; off <= 0x500; off += 4)
        {
            var set = new HashSet<(int, int)>();
            int a0 = int.MaxValue, a1 = int.MinValue, b0 = int.MaxValue, b1 = int.MinValue;
            foreach (var el in sample)
            {
                if (!reader.TryReadStruct<int>(el + off, out var a) || !reader.TryReadStruct<int>(el + off + 4, out var b)) continue;
                if (a is < -200 or > 200 || b is < -200 or > 300) continue;
                set.Add((a, b));
                a0 = Math.Min(a0, a); a1 = Math.Max(a1, a); b0 = Math.Min(b0, b); b1 = Math.Max(b1, b);
            }
            if (set.Count >= 30) results.Add((off, set.Count, a0, a1, b0, b1));
        }
        foreach (var r in results.OrderByDescending(x => x.Distinct).Take(12))
            Console.WriteLine($"  +0x{r.Off:X3}  distinct={r.Distinct,5}  X[{r.Min1}..{r.Max1}] Y[{r.Min2}..{r.Max2}]{(r.Off == Poe2.AtlasNode.GridPos ? "   <= committed GridPos" : "")}");

        Console.WriteLine("\nfloat pairs per instance (position candidates), distinct counts, offsets 0..0x300:");
        var fres = new List<(int Off, int Distinct)>();
        for (var off = 0; off <= 0x300; off += 4)
        {
            var set = new HashSet<(int, int)>();
            foreach (var el in sample)
            {
                if (!reader.TryReadStruct<float>(el + off, out var a) || !reader.TryReadStruct<float>(el + off + 4, out var b)) continue;
                if (!float.IsFinite(a) || !float.IsFinite(b) || MathF.Abs(a) > 100000 || MathF.Abs(b) > 100000) continue;
                if (a == 0 && b == 0) continue;
                set.Add(((int)MathF.Round(a), (int)MathF.Round(b)));
            }
            if (set.Count >= 100) fres.Add((off, set.Count));
        }
        foreach (var r in fres.OrderByDescending(x => x.Distinct).Take(8))
            Console.WriteLine($"  +0x{r.Off:X3}  distinct={r.Distinct}{(r.Off == Poe2.UiElement.RelativePos ? "   <= committed RelativePos" : "")}");
        return 0;
    }
}
