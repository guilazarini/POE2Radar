using POE2Radar.Core;
using POE2Radar.Core.Game;

namespace POE2Radar.Research;

/// <summary>
/// Post-patch Atlas recovery, stage 2: with the node class pinned by GridPos (<c>--atlas-classes</c>),
/// re-locate every other node field BY SHAPE instead of assuming a uniform shift:
/// <list type="bullet">
/// <item>the node-data struct (pointer hops from the node) that carries the rolled "MapXxx" id,</item>
/// <item>status/biome bytes (node-data bytes that equal a node-body byte for every node),</item>
/// <item>small-enum byte fields on the node body (state/flags/completion candidates),</item>
/// <item>the connection-edge vector on the canvas (endpoints land on known grid coordinates),</item>
/// <item>the current-location marker (non-node element whose qword points at a node).</item>
/// </list>
/// Run with the Atlas OPEN: <c>--atlas-fields [--grid 0x348]</c>.
/// </summary>
internal static class AtlasFields
{
    private static nint Ptr(MemoryReader r, nint a)
        => r.TryReadStruct<nint>(a, out var p) && p >= 0x10000 && p < 0x7FFFFFFFFFFF ? p : 0;

    public static int Run(ProcessHandle process, MemoryReader reader, int gridOff)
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

        // BFS the panel subtree.
        var all = new List<nint>();
        var byVt = new Dictionary<nint, List<nint>>();
        var queue = new Queue<nint>(); var seen = new HashSet<nint>();
        queue.Enqueue(panel);
        while (queue.Count > 0 && seen.Count < 400000)
        {
            var el = queue.Dequeue();
            if (el == 0 || !seen.Add(el) || Ptr(reader, el + Poe2.UiElement.Self) != el) continue;
            all.Add(el);
            var vt = Ptr(reader, el);
            if (vt != 0) (byVt.TryGetValue(vt, out var l) ? l : byVt[vt] = new()).Add(el);
            var f = Ptr(reader, el + Poe2.UiElement.Children);
            var e = Ptr(reader, el + Poe2.UiElement.ChildrenEnd);
            if (f == 0 || e <= f) continue;
            var n = (int)((e - f) / 8);
            if (n > 20000) continue;
            for (var i = 0; i < n; i++) queue.Enqueue(Ptr(reader, f + i * 8));
        }

        // Node class = most distinct (int,int) at gridOff.
        nint nodeVt = 0; var bestD = 0;
        foreach (var (vt, list) in byVt)
        {
            if (list.Count < 50) continue;
            var set = new HashSet<(int, int)>();
            foreach (var el in list.Take(1500))
                if (reader.TryReadStruct<int>(el + gridOff, out var gx) && reader.TryReadStruct<int>(el + gridOff + 4, out var gy)
                    && gx is >= -64 and <= 64 && gy is >= -64 and <= 192) set.Add((gx, gy));
            if (set.Count > bestD) { bestD = set.Count; nodeVt = vt; }
        }
        if (nodeVt == 0) { Console.WriteLine("no node class found at that GridPos."); return 1; }
        var nodes = byVt[nodeVt];
        var nodeSet = nodes.ToHashSet();
        var grid = new HashSet<(int, int)>();
        foreach (var el in nodes)
            if (reader.TryReadStruct<int>(el + gridOff, out var gx) && reader.TryReadStruct<int>(el + gridOff + 4, out var gy)) grid.Add((gx, gy));
        Console.WriteLine($"node class 0x{nodeVt:X}: {nodes.Count} nodes, {grid.Count} distinct grid coords (GridPos +0x{gridOff:X})\n");
        var sample = nodes.Take(24).ToList();

        // ── node-body BYTE fields with a small value set ──
        Console.WriteLine("--- node-body byte fields with a small value set (state/flags/biome candidates), 0x300..0x400 ---");
        for (var off = 0x300; off < 0x400; off++)
        {
            var hist = new Dictionary<byte, int>();
            foreach (var el in nodes)
                if (reader.TryReadStruct<byte>(el + off, out var b)) hist[b] = hist.GetValueOrDefault(b) + 1;
            if (hist.Count is >= 2 and <= 9)
                Console.WriteLine($"  +0x{off:X3}  {string.Join(" ", hist.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key:X2}x{kv.Value}"))}");
        }

        // ── node-data struct: node+o1 -> A, A+o2 -> B (nodeData), B+o3 -> "Map…" string chain ──
        Console.WriteLine("\n--- node-data struct hop search (node+o1 -> A ; A+o2 -> B ; B+o3 -> chain to UTF-16 'Map…') ---");
        var found = new List<(int O1, int O2, int O3, int Hits)>();
        for (var o1 = 0; o1 <= 0x400; o1 += 8)
        {
            var aOk = sample.Select(el => Ptr(reader, el + o1)).ToList();
            if (aOk.Count(a => a != 0) < sample.Count * 0.8) continue;
            for (var o2 = 0; o2 <= 0x60; o2 += 8)
            {
                var bs = aOk.Select(a => a == 0 ? 0 : Ptr(reader, a + o2)).ToList();
                if (bs.Count(b => b != 0) < sample.Count * 0.8) continue;
                for (var o3 = 0; o3 <= 0x400; o3 += 8)
                {
                    var hits = 0;
                    foreach (var b in bs)
                    {
                        if (b == 0) continue;
                        var cur = b + o3;
                        for (var hop = 0; hop < 4 && cur != 0; hop++)
                        {
                            var t = reader.ReadStringUtf16(cur, 40);
                            if (t.StartsWith("Map", StringComparison.Ordinal) && t.Length > 4 && t.All(c => c < 128)) { hits++; break; }
                            cur = Ptr(reader, cur);
                        }
                    }
                    if (hits >= sample.Count * 0.5) found.Add((o1, o2, o3, hits));
                }
            }
        }
        if (found.Count == 0) Console.WriteLine("  (none)");
        foreach (var f in found.Where(f => f.O1 == 0x10 && f.O2 == 0x20))
            Console.WriteLine($"  [canonical] node+0x10 -> +0x20 -> MapId @ +0x{f.O3:X}   hits {f.Hits}/{sample.Count}");
        foreach (var f in found.OrderByDescending(f => f.Hits).Take(10))
            Console.WriteLine($"  node+0x{f.O1:X} -> +0x{f.O2:X} -> MapId @ +0x{f.O3:X}   hits {f.Hits}/{sample.Count}");

        if (found.Count > 0)
        {
            foreach (var top in found.GroupBy(f => (f.O1, f.O2)).Select(g => g.First()).Take(8))
            {
            // Status/biome: node-data bytes that equal a node-body byte for ALL nodes (and vary).
            Console.WriteLine($"\n=== nodeData via node+0x{top.O1:X} -> +0x{top.O2:X}: bytes equal to a node-body byte ===");
            var datas = nodes.Take(80).Select(el => { var a = Ptr(reader, el + top.O1); return (el, b: a == 0 ? 0 : Ptr(reader, a + top.O2)); }).Where(x => x.b != 0).ToList();
            for (var dOff = 0x280; dOff < 0x330; dOff++)
            {
                var dh = new Dictionary<byte, int>();
                foreach (var (_, b) in datas) if (reader.TryReadStruct<byte>(b + dOff, out var v)) dh[v] = dh.GetValueOrDefault(v) + 1;
                if (dh.Count is < 2 or > 9) continue;
                for (var nOff = 0x340; nOff < 0x380; nOff++)
                {
                    var eq = 0;
                    foreach (var (el, b) in datas)
                        if (reader.TryReadStruct<byte>(b + dOff, out var dv) && reader.TryReadStruct<byte>(el + nOff, out var nv) && dv == nv) eq++;
                    if (eq >= datas.Count * 0.97)
                        Console.WriteLine($"  nodeData+0x{dOff:X3} == node+0x{nOff:X3}   hist: {string.Join(" ", dh.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key:X2}x{kv.Value}"))}");
                }
            }
            Console.WriteLine("\n--- node-data bytes with a small value set (status candidates), 0x200..0x340 ---");
            for (var dOff = 0x280; dOff < 0x330; dOff++)
            {
                var dh = new Dictionary<byte, int>();
                foreach (var (_, b) in datas) if (reader.TryReadStruct<byte>(b + dOff, out var v)) dh[v] = dh.GetValueOrDefault(v) + 1;
                if (dh.Count is >= 2 and <= 6)
                    Console.WriteLine($"  nodeData+0x{dOff:X3}  {string.Join(" ", dh.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key:X2}x{kv.Value}"))}");
            }
            }
        }

        // ── canvas connection-edge vector ──
        var parents = nodes.GroupBy(el => Ptr(reader, el + Poe2.UiElement.Parent)).OrderByDescending(g => g.Count()).First().Key;
        Console.WriteLine($"\n--- connection-edge vector on canvas 0x{parents:X} (edge stride 20 = {{int, src(x,y), dst(x,y)}}) ---");
        var any = false;
        for (var off = 0; off <= 0xA00; off += 8)
        {
            var b = Ptr(reader, parents + off); var e = Ptr(reader, parents + off + 8);
            if (b == 0 || e <= b) continue;
            var bytes = (long)(e - b);
            if (bytes % 20 != 0 || bytes < 20 * 20 || bytes > 20 * 20000) continue;
            var cnt = (int)(bytes / 20); var ok = 0; var chk = Math.Min(cnt, 200);
            for (var i = 0; i < chk; i++)
            {
                if (reader.TryReadStruct<int>(b + i * 20 + 4, out var sx) && reader.TryReadStruct<int>(b + i * 20 + 8, out var sy)
                    && reader.TryReadStruct<int>(b + i * 20 + 12, out var tx) && reader.TryReadStruct<int>(b + i * 20 + 16, out var ty)
                    && grid.Contains((sx, sy)) && grid.Contains((tx, ty))) ok++;
            }
            if (ok >= chk * 0.8) { any = true; Console.WriteLine($"  canvas+0x{off:X3}  {cnt} edges, endpoints on grid: {ok}/{chk}{(off == Poe2.AtlasGraph.ConnectionsVec ? "   <= committed" : "")}"); }
        }
        if (!any) Console.WriteLine("  (none)");

        // ── current-location marker ──
        Console.WriteLine("\n--- current-location marker (non-node element with a qword that points at a node) ---");
        var markers = new Dictionary<int, List<nint>>();
        foreach (var el in all)
        {
            if (nodeSet.Contains(el)) continue;
            for (var off = 0x200; off <= 0x420; off += 8)
            {
                var p = Ptr(reader, el + off);
                if (p != 0 && nodeSet.Contains(p)) { (markers.TryGetValue(off, out var l) ? l : markers[off] = new()).Add(el); }
            }
        }
        if (markers.Count == 0) Console.WriteLine("  (none)");
        foreach (var (off, l) in markers.OrderBy(kv => kv.Value.Count).Take(6))
            Console.WriteLine($"  +0x{off:X3}: {l.Count} element(s){(l.Count == 1 ? $" -> 0x{l[0]:X}  (lone = the marker)" : "")}{(off == Poe2.AtlasGraph.CurrentMarkerNodePtr ? "   <= committed" : "")}");
        return 0;
    }
}
