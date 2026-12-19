using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;
using ExileCore2.PoEMemory;
using ExileMaps.Classes;
using GameOffsets2.Native;
using ImGuiNET;

namespace ExileMaps;

// Atlas Progress: plans the fastest chain of routes to maps that award atlas points.
// Greedy by "maps to run per atlas point", starting from everything already done
// (and from every path already planned, so the plan branches like a tree).
public partial class ExileMapsCore
{
    #region Plan model

    private sealed class ProgressStep
    {
        public Node Target;
        public List<Node> Path;      // first = already-done / already-planned node, last = Target
        public int Fresh;            // maps that still have to be run on this leg (incl. Target)
        public int Points;           // atlas points granted by Target (0 = prerequisite only)
        public int CumMaps;
        public int CumPoints;
        public string Note;
        public string Goal;          // priority order only: why this map is in the plan
    }

    private List<ProgressStep> progressPlan = new();
    private int progressSig = int.MinValue;
    private int progressCandidates;
    private bool progressForce;

    // Nodes that cannot be entered before another one is completed (tooltip: "Complete the X to access").
    private static readonly Dictionary<string, string> ProgressPrereq = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Precursor Tower"] = "Western Gateway",
    };

    // Atlas-point maps carry a stat like MapSpawnAtlasPointDoodadAfterBossKill = 1 on the node itself.
    private readonly Dictionary<Vector2i, int> progressStatCache = new();

    // Nodes the game will not let you enter (tooltip says "Complete the X to access").
    // Learned from tooltips you hover (key "x,y"); unknown Precursor Towers are excluded unless enabled.
    private static string LockKey(Node n) => $"{n.Coordinates.X},{n.Coordinates.Y}";

    private Dictionary<string, Node> progressByName = new(StringComparer.OrdinalIgnoreCase);

    private bool IsHardLocked(Node n)
    {
        if (n == null || n.IsCompleted) return false;
        var s = Settings.Progress;
        // Prerequisite node (e.g. Western Gateway) already completed -> the gate is open, whatever was learned before.
        if (!string.IsNullOrEmpty(n.Name) && ProgressPrereqFor(n.Name) is { } pre
            && progressByName.TryGetValue(pre, out var pn) && pn.IsCompleted) return false;
        if (s.LockState.Count > 0 && s.LockState.TryGetValue(LockKey(n), out bool l)) return l;
        return string.Equals(n.Name, "Precursor Tower", StringComparison.OrdinalIgnoreCase) && !s.IncludeUnknownTowers;
    }

    // Quest barrier (e.g. The Burning Monolith, Enigma Chambers): MapIsQuestArea and not completed yet.
    private readonly Dictionary<Vector2i, bool> progressQuestCache = new();

    private bool IsQuestGate(Node n)
    {
        if (n == null || n.IsCompleted) return false;
        if (progressQuestCache.TryGetValue(n.Coordinates, out bool q)) return q;
        var el = n.MapNode?.Element;
        if (el == null) return false;
        try
        {
            var stats = el.Stats;
            if (stats == null || stats.Count == 0) return false;
            bool gate = false;
            foreach (var kv in stats)
                if (kv.Key.ToString().Contains("IsQuestArea", StringComparison.OrdinalIgnoreCase)) { gate = true; break; }
            progressQuestCache[n.Coordinates] = gate;
            return gate;
        }
        catch { return false; }
    }

    private int PointStat(Node n)
    {
        if (progressStatCache.TryGetValue(n.Coordinates, out int cached)) return cached;
        var el = n.MapNode?.Element;
        if (el == null) return 0;
        try
        {
            var stats = el.Stats;
            if (stats == null || stats.Count == 0) return 0;   // not loaded yet: do not cache
            // Point map = has the point-doodad stat AND at least one bonus stat.
            // (Only the doodad = plain map, only a bonus = another mechanic such as Breach/Ritual.)
            bool doodad = false, bonus = false;
            foreach (var kv in stats)
            {
                string k = kv.Key.ToString();
                if (k.Contains("AtlasPointDoodad", StringComparison.OrdinalIgnoreCase)) { doodad = true; continue; }
                if (k.Contains("Biome", StringComparison.OrdinalIgnoreCase)) continue;
                if (k.Contains("VisualOnly", StringComparison.OrdinalIgnoreCase)) continue;
                if (k.Contains("PowerfulMapBoss", StringComparison.OrdinalIgnoreCase)) continue;
                bonus = true;
            }
            int val = doodad && bonus ? 1 : 0;
            progressStatCache[n.Coordinates] = val;
            return val;
        }
        catch { return 0; }
    }

    // Fortress maps carry this mark, the ones without a point too.
    private static bool HasPointMark(Node n)
    {
        try
        {
            var stats = n.MapNode?.Element?.Stats;
            return stats != null && stats.Any(kv => kv.Key.ToString().Contains("AtlasPointDoodad", StringComparison.OrdinalIgnoreCase));
        }
        catch { return false; }
    }

    private int ProgressPointValue(Node n)
    {
        var s = Settings.Progress;
        if (!string.IsNullOrEmpty(n.Name) && s.PointOverrides.TryGetValue(n.Name, out int o)) return o;
        if (s.DetectBonusMaps)
        {
            int stat = PointStat(n);
            if (stat > 0) return stat;
        }
        if (string.Equals(n.Name, "Precursor Tower", StringComparison.OrdinalIgnoreCase)) return 2;
        return (n.GivesAtlasPoint || (s.IncludeQuests && n.HasAtlasQuest)) ? 1 : 0;
    }

    private string ProgressPrereqFor(string name)
    {
        if (Settings.Progress.Learned.TryGetValue(name, out var ln) && !string.IsNullOrEmpty(ln.Prereq)) return ln.Prereq;
        return ProgressPrereq.TryGetValue(name, out var p) ? p : null;
    }

    private bool IsProgressTarget(Node n)
        => n != null && !n.IsCompleted && n.IsNavigable && !IsHardLocked(n)
           && (Settings.Progress.IncludeVisited ? !n.IsCompleted : !n.IsDone)
           && ProgressPointValue(n) > 0;

    #endregion

    #region Planner

    private int ProgressSignature()
    {
        var s = Settings.Progress;
        var h = new HashCode();
        h.Add(mapCacheVersion); h.Add(s.MaxTargets); h.Add(s.IncludeQuests); h.Add(s.PointOverrides.Count);
        h.Add(s.PointOverrides.Values.Sum()); h.Add(s.MultiPointBonus); h.Add(s.StartFromUnlocked); h.Add(s.IncludeVisited); h.Add(s.DetectBonusMaps); h.Add(s.BlockQuestGates); h.Add(s.IncludeUnknownTowers); h.Add(s.LockState.Count); h.Add(s.LockState.Values.Count(v => v));
        h.Add(GoalSignature());
        return h.ToHashCode();
    }

    private void EnsureProgressPlan()
    {
        if (!Settings.Progress.Enabled) return;
        int sig = ProgressSignature();
        if (!progressForce && sig == progressSig) return;
        progressForce = false;
        progressSig = sig;
        try { if (Settings.Progress.UsePriorities) BuildPriorityPlan(); else BuildProgressPlan(); }
        catch (Exception e) { LogError("Atlas Progress: " + e.Message); progressPlan = new(); }
    }

    private void BuildProgressPlan()
    {
        List<Node> all;
        lock (mapCacheLock) all = mapCache.Values.ToList();

        var byName = new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in all)
            if (!string.IsNullOrEmpty(n.Name) && !byName.ContainsKey(n.Name)) byName[n.Name] = n;
        progressByName = byName;

        var candidates = all.Where(IsProgressTarget).ToList();
        progressCandidates = candidates.Count;
        var plan = new List<ProgressStep>();
        var planned = new HashSet<Vector2i>();

        int cumMaps = 0, cumPts = 0;
        int max = Math.Max(1, Settings.Progress.MaxTargets);
        int guard = max * 3 + 6;

        while (plan.Count < max && guard-- > 0)
        {
            Dijkstra(all, planned, Settings.Progress.StartFromUnlocked, Settings.Progress.BlockQuestGates, out var dist, out var parent);

            Node best = null; float bestRatio = float.MaxValue; int bestPts = 0;
            Node bestPrereq = null;
            foreach (var c in candidates)
            {
                if (planned.Contains(c.Coordinates)) continue;
                if (!dist.TryGetValue(c.Coordinates, out int d)) continue;
                float cost = d;
                Node pre = null;
                if (!string.IsNullOrEmpty(c.Name) && ProgressPrereqFor(c.Name) is { } preName
                    && byName.TryGetValue(preName, out var pn) && !pn.IsDone && !planned.Contains(pn.Coordinates))
                {
                    if (!dist.TryGetValue(pn.Coordinates, out int dp)) continue;
                    cost = dp + Math.Max(1, d - 1);
                    pre = pn;
                }
                int pts = PathPoints(c, parent, planned) + (pre != null ? PathPoints(pre, parent, planned) : 0);
                if (pts < 1) pts = ProgressPointValue(c);
                float effPts = 1f + (pts - 1) * Settings.Progress.MultiPointBonus / 100f;
                float ratio = Math.Max(1f, cost) / effPts;
                if (ratio < bestRatio - 0.0001f || (Math.Abs(ratio - bestRatio) < 0.0001f && pts > bestPts))
                {
                    best = c; bestRatio = ratio; bestPts = pts; bestPrereq = pre;
                }
            }
            if (best == null) break;

            Node target = bestPrereq ?? best;
            int points = PathPoints(target, parent, planned);
            if (points == 0 && bestPrereq == null) points = ProgressPointValue(target);

            var path = new List<Node>();
            for (Node n = target; n != null; parent.TryGetValue(n.Coordinates, out n)) path.Add(n);
            path.Reverse();
            if (path.Count == 0) break;

            int fresh = Math.Max(1, path.Count(n => !n.IsDone && !planned.Contains(n.Coordinates)));
            // Do not draw from a distant completed node: the route starts at the first map you actually have to run.
            while (path.Count > 0 && path[0].IsDone) path.RemoveAt(0);
            if (path.Count == 0) path.Add(target);
            foreach (var n in path) planned.Add(n.Coordinates);

            cumMaps += fresh; cumPts += points;
            plan.Add(new ProgressStep
            {
                Target = target, Path = path, Fresh = fresh, Points = points,
                CumMaps = cumMaps, CumPoints = cumPts,
                Note = bestPrereq != null ? $"unlocks {best.Name}" : null,
            });
        }
        progressPlan = plan;
        progressPointNodes = candidates;
    }

    private List<Node> progressPointNodes = new();

    // Atlas points granted by every fresh (not done / not yet planned) node on the way to `target`, target included.
    private int PathPoints(Node target, Dictionary<Vector2i, Node> parent, HashSet<Vector2i> planned)
    {
        int sum = 0;
        for (Node n = target; n != null; parent.TryGetValue(n.Coordinates, out n))
        {
            if (n.IsDone || planned.Contains(n.Coordinates)) break;
            sum += ProgressPointValue(n);
        }
        return sum;
    }

    // Unit cost per fresh (not done / not planned) node; done & planned nodes are free multi-sources.
    private void Dijkstra(List<Node> all, HashSet<Vector2i> planned, bool seedUnlocked, bool blockGates,
        out Dictionary<Vector2i, int> dist, out Dictionary<Vector2i, Node> parent)
    {
        var d = new Dictionary<Vector2i, int>();
        var p = new Dictionary<Vector2i, Node>();
        var pq = new PriorityQueue<Node, int>();
        foreach (var n in all)
            if ((n.IsDone || planned.Contains(n.Coordinates)) && !(blockGates && IsQuestGate(n)) && !IsHardLocked(n))
            {
                d[n.Coordinates] = 0;
                p[n.Coordinates] = null;
                pq.Enqueue(n, 0);
            }

        // Maps you can enter right now: running one costs 1 map and needs no route from any completed node.
        if (seedUnlocked)
            foreach (var n in all)
                if (!n.IsDone && !planned.Contains(n.Coordinates) && n.IsUnlocked && n.IsNavigable
                    && (!d.TryGetValue(n.Coordinates, out int dd) || dd > 1))
                {
                    d[n.Coordinates] = 1;
                    p[n.Coordinates] = null;
                    pq.Enqueue(n, 1);
                }

        while (pq.TryDequeue(out var cur, out int cd))
        {
            if (d.TryGetValue(cur.Coordinates, out int known) && cd > known) continue;
            foreach (var nb in cur.Neighbors.Values)
            {
                if (nb == null || !nb.IsNavigable) continue;
                bool free = nb.IsDone || planned.Contains(nb.Coordinates);
                int nd = cd + (free ? 0 : 1);
                if (d.TryGetValue(nb.Coordinates, out int old) && old <= nd) continue;
                d[nb.Coordinates] = nd;
                p[nb.Coordinates] = cur;
                // An unfinished quest gate may be an endpoint but never a way through.
                if (!((blockGates && IsQuestGate(nb)) || IsHardLocked(nb))) pq.Enqueue(nb, nd);
            }
        }
        dist = d; parent = p;
    }

    #endregion

    #region Tooltip learning

    private long progressLearnStamp;
    private readonly List<string> progressLastTip = new();
    private string progressLastTipNode = "";

    private static void CollectTipText(Element e, List<string> into, int depth)
    {
        if (e == null || depth > 7 || into.Count > 80) return;
        string t = null;
        try { t = e.TextNoTags; } catch { }
        if (!string.IsNullOrWhiteSpace(t)) into.Add(t.Trim());
        IList<Element> kids = null;
        try { kids = e.Children; } catch { }
        if (kids == null) return;
        foreach (var k in kids) CollectTipText(k, into, depth + 1);
    }

    // Reads star count, Waystone tier and "Complete the X to access" from the node tooltip you hover.
    private void LearnHoveredTooltip()
    {
        long stamp = Environment.TickCount64 / 150;
        if (stamp == progressLearnStamp) return;
        progressLearnStamp = stamp;
        try
        {
            var tip = GameController?.IngameState?.UIHoverTooltip;
            if (tip == null || tip.Address == 0 || !tip.IsVisible) return;
            var node = HoveredAtlasNode();
            if (node == null || string.IsNullOrEmpty(node.Name)) return;

            var lines = new List<string>();
            CollectTipText(tip, lines, 0);
            if (lines.Count == 0) return;
            string all = Regex.Replace(string.Join(" ", lines), @"\s+", " ");
            if (all.IndexOf(node.Name, StringComparison.OrdinalIgnoreCase) < 0) return;
            if (all.IndexOf("Requires", StringComparison.OrdinalIgnoreCase) < 0
                && all.IndexOf("Biome", StringComparison.OrdinalIgnoreCase) < 0) return;

            progressLastTip.Clear();
            progressLastTip.AddRange(lines);
            progressLastTipNode = node.Name;

            int points = 0;
            foreach (var l in lines)
                if (Regex.IsMatch(l, @"^\d{1,2}$") && int.TryParse(l, out int v) && v > 0) points = v;

            int tier = 0;
            var tm = Regex.Match(all, @"Tier\s*(\d+)", RegexOptions.IgnoreCase);
            if (tm.Success) int.TryParse(tm.Groups[1].Value, out tier);

            string prereq = null;
            var pm = Regex.Match(all, @"Complete the (.+?) to access", RegexOptions.IgnoreCase);
            if (pm.Success) prereq = pm.Groups[1].Value.Trim();

            string lk = LockKey(node);
            bool locked = prereq != null;
            if (!Settings.Progress.LockState.TryGetValue(lk, out bool oldLock) || oldLock != locked)
            {
                Settings.Progress.LockState[lk] = locked;
                progressForce = true;
            }

            var map = Settings.Progress.Learned;
            if (!map.TryGetValue(node.Name, out var old)
                || old.Points != points || old.Tier != tier || old.Prereq != prereq)
            {
                map[node.Name] = new LearnedNode { Points = points, Tier = tier, Prereq = prereq };
                progressForce = true;
            }
        }
        catch (Exception e) { DebugSwallow("LearnHoveredTooltip", e); }
    }

    #endregion

    #region Drawing

    private static Color ArgbColor(int argb) => Color.FromArgb(argb);

    // Screen position of a node, also when it is scrolled out of view (projected from world position).
    private string progressArrowDbg = "(no arrow target yet)";

    private bool NodeScreenPos(Node n, out Vector2 pos)
    {
        pos = default;
        if (n == null) return false;
        if (n.MapNode?.Element != null)
        {
            var r = GetNodeRect(n);
            if (r.Width > 0 && cachedScreenRect.Contains(r.Center)) { pos = r.Center; return true; }
        }
        if (n.HasWorldPos && frameWorldToScreen != null) { pos = frameWorldToScreen(n.WorldPos); return true; }
        if (n.MapNode?.Element != null)
        {
            var r = GetNodeRect(n);
            if (r.Width > 0) { pos = r.Center; return true; }
        }
        return false;
    }

    // Far away: pulsing arrow at the screen edge. Close / visible: bobbing arrow above the node.
    private void DrawOffscreenArrow(Node node, Color color, string label, float baseSize = 64f, float inset = 80f, bool pulseOn = true, bool showNear = true, string nearLabel = null)
    {
        try
        {
            if (!NodeScreenPos(node, out var target)) return;
            float pulse = pulseOn ? 0.5f + 0.5f * MathF.Sin(Environment.TickCount64 / 170f) : 1f;
            var col = Color.FromArgb((int)(150 + 105 * pulse), color.R, color.G, color.B);

            progressArrowDbg = $"{node.Name} at ({target.X:0},{target.Y:0}) {(IsOnScreen(target) ? "on screen" : "off screen")}";
            if (IsOnScreen(target))
            {
                if (!showNear) return;
                Vector2 sz = new(baseSize * 0.75f, baseSize * 0.75f);
                var pos = new Vector2(target.X - sz.X / 2f, target.Y - 120f - 10f * pulse);
                DrawRotatedImage(arrowId, pos, sz, MathF.PI, col);
                DrawCenteredTextWithBackground(nearLabel ?? label, new Vector2(target.X, pos.Y - 12f), color, OverlayBg, true, 10, 4);
                return;
            }

            var win = GameController.Window.GetWindowRectangleTimeCache.Size;
            Vector2 dir = target - screenCenter;
            float len = dir.Length();
            if (len < 1f) return;
            float tx = dir.X > 0 ? (win.X - inset - screenCenter.X) / dir.X
                     : dir.X < 0 ? (screenCenter.X - inset) / -dir.X : float.MaxValue;
            float ty = dir.Y > 0 ? (win.Y - inset - screenCenter.Y) / dir.Y
                     : dir.Y < 0 ? (screenCenter.Y - inset) / -dir.Y : float.MaxValue;
            float t = Math.Min(1f, Math.Min(tx, ty));
            Vector2 edge = screenCenter + dir * t;

            float size = baseSize + baseSize * 0.19f * pulse;
            Vector2 arrowSize = new(size, size);
            float phi = (float)Math.Atan2(dir.Y, dir.X) + (float)(Math.PI / 2);
            DrawRotatedImage(arrowId, edge - arrowSize / 2f, arrowSize, phi, col);

            Vector2 textPos = edge - dir / len * 58f;
            DrawCenteredTextWithBackground(label, textPos, color, OverlayBg, true, 10, 4);
        }
        catch (Exception e) { DebugSwallow("DrawOffscreenArrow", e); }
    }

    // Star over every unfinished atlas-point map that is currently on screen.
    private void DrawPointMarkers()
    {
        if (!Settings.Progress.ShowMarkers) return;
        var planned = new HashSet<Vector2i>();
        foreach (var st in progressPlan)
            foreach (var n in st.Path) planned.Add(n.Coordinates);
        var inPlan = ArgbColor(Settings.Progress.NextColorArgb);
        var other = Color.FromArgb(210, 255, 215, 0);

        foreach (var n in progressPointNodes)
        {
            if (n == null || n.IsCompleted || n.MapNode?.Element == null) continue;
            var r = GetNodeRect(n);
            if (r.Width <= 0 || !IsOnScreen(r.Center)) continue;
            var c = planned.Contains(n.Coordinates) ? inPlan : other;
            float ms = Settings.Progress.MarkerSize;
            var mp = new Vector2(r.Center.X, r.Top - ms * 0.4f);
            DrawNodeSprite(mp, ms + 8f, ms + 8f, SpriteIcon.Star5, Color.FromArgb(230, 0, 0, 0), false);
            DrawNodeSprite(mp, ms, ms, SpriteIcon.Star5, c, false);
            int pts = ProgressPointValue(n);
            if (pts > 1)
                DrawCenteredTextWithBackground($"x{pts}", new Vector2(r.Center.X + ms * 0.8f, r.Top - ms * 0.4f), c, OverlayBg, true, 4, 1);
        }
    }

    private void DrawProgressPlan()
    {
        if (!Settings.Progress.Enabled) return;
        LearnHoveredTooltip();
        EnsureProgressPlan();
        try { DrawPointMarkers(); } catch (Exception e) { DebugSwallow("DrawPointMarkers", e); }
        if (progressPlan.Count == 0) { progressArrowDbg = "(plan is empty - no atlas-point maps found)"; return; }

        var first = ArgbColor(Settings.Progress.FirstColorArgb);
        var next = ArgbColor(Settings.Progress.NextColorArgb);

        if (Settings.Progress.ShowArrow)
        {
            try
            {
                var ps = Settings.Progress;
                var st = progressPlan[0];
                Node start = st.Path.Count > 0 ? st.Path[0] : st.Target;
                string where = st.Target != null && !ReferenceEquals(start, st.Target) ? $" > {st.Target.Name}" : "";
                DrawOffscreenArrow(start, ArgbColor(ps.ArrowColorArgb), $"Start: {start?.Name}{where} ({st.Fresh} maps)",
                    ps.ArrowSize, ps.ArrowInset, ps.ArrowPulse, ps.ShowStartMarker, $"START: {start?.Name}");
            }
            catch (Exception e) { DebugSwallow("ProgressArrow", e); }
        }

        try
        {
            for (int i = 0; i < progressPlan.Count; i++)
                DrawPath(progressPlan[i].Path, i == 0 ? first : next);

            if (!Settings.Progress.ShowLabels) return;
            for (int i = 0; i < progressPlan.Count; i++)
            {
                var s = progressPlan[i];
                if (s.Target?.MapNode?.Element == null) continue;
                var rect = GetNodeRect(s.Target);
                if (rect.Width <= 0) continue;
                string total = $"total {s.CumMaps} {(s.CumMaps == 1 ? "map" : "maps")} > {s.CumPoints} pts";
                string txt = s.Goal != null
                    ? $"#{i + 1}  {s.Goal}{(s.Points > 0 ? $"  |  +{s.Points} {(s.Points == 1 ? "pt" : "pts")}" : "")}  |  +{s.Fresh} {(s.Fresh == 1 ? "map" : "maps")}  |  {total}"
                    : s.Points > 0
                    ? $"#{i + 1}  +{s.Points} {(s.Points == 1 ? "pt" : "pts")}  |  +{s.Fresh} {(s.Fresh == 1 ? "map" : "maps")}  |  {total}"
                    : $"#{i + 1}  unlock  |  +{s.Fresh} {(s.Fresh == 1 ? "map" : "maps")}  |  {total}";
                float lift = Settings.Progress.ShowMarkers && s.Points > 0 ? Settings.Progress.MarkerSize * 1.1f : 0f;
                var pos = new Vector2(rect.Center.X, rect.Top - 14f - lift);
                DrawCenteredTextWithBackground(txt, pos, i == 0 ? first : next, OverlayBg, true, 10, 4);
            }
        }
        catch (Exception e) { DebugSwallow("DrawProgressPlan", e); }
    }

    #endregion

    #region Panel

    private static readonly (string name, int argb)[] ProgressSwatches =
    {
        ("Blue",   unchecked((int)0xFF3C9BFF)),
        ("Pink",   unchecked((int)0xFFFF5FC8)),
        ("Green",  unchecked((int)0xFF50FF78)),
        ("Gold",   unchecked((int)0xFFFFCD3C)),
        ("Red",    unchecked((int)0xFFFF4B4B)),
        ("Purple", unchecked((int)0xFFB070FF)),
        ("White",  unchecked((int)0xFFFFFFFF)),
    };

    private int DrawProgressColorPicker(string label, int argb)
    {
        var c = ArgbColor(argb);
        var v = new Vector4(c.R / 255f, c.G / 255f, c.B / 255f, c.A / 255f);
        if (ImGui.ColorEdit4(label, ref v, ImGuiColorEditFlags.NoInputs))
            argb = Color.FromArgb((int)(v.W * 255f + 0.5f), (int)(v.X * 255f + 0.5f),
                                  (int)(v.Y * 255f + 0.5f), (int)(v.Z * 255f + 0.5f)).ToArgb();
        foreach (var (name, sw) in ProgressSwatches)
        {
            ImGui.SameLine();
            var sc = ArgbColor(sw);
            if (ImGui.ColorButton($"##{label}_{name}", new Vector4(sc.R / 255f, sc.G / 255f, sc.B / 255f, 1f),
                    ImGuiColorEditFlags.NoTooltip, new Vector2(16, 16)))
                argb = sw;
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(name);
        }
        return argb;
    }

    private void DrawProgressBody()
    {
        var s = Settings.Progress;

        bool en = s.Enabled;
        if (ImGui.Checkbox("Draw route on atlas", ref en)) { s.Enabled = en; progressForce = true; }
        ImGui.SameLine();
        bool lbl = s.ShowLabels;
        if (ImGui.Checkbox("Labels", ref lbl)) s.ShowLabels = lbl;
        ImGui.SameLine();
        bool q = s.IncludeQuests;
        if (ImGui.Checkbox("Count Atlas Quests", ref q)) s.IncludeQuests = q;

        DrawProgressGoals(s);

        bool su = s.StartFromUnlocked;
        if (ImGui.Checkbox("Start from unlocked maps", ref su)) s.StartFromUnlocked = su;
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("On: routes begin at maps you can enter right now.\nOff: routes begin at the nearest completed map.");
        bool mk = s.ShowMarkers;
        if (ImGui.Checkbox("Mark point maps with a star", ref mk)) s.ShowMarkers = mk;
        bool arrow = s.ShowArrow;
        if (ImGui.Checkbox("Arrow to next map when off-screen", ref arrow)) s.ShowArrow = arrow;

        int bonus = s.MultiPointBonus;
        if (!s.UsePriorities)
        {
            ImGui.SetNextItemWidth(180);
            if (ImGui.SliderInt("Multi-point preference %", ref bonus, 0, 100)) s.MultiPointBonus = bonus;
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("0 = always the nearest point-map first.\n100 = rank by maps per point (a 2-point map counts double).");
        }

        if (arrow)
        {
            ImGui.Indent();
            float asz = s.ArrowSize;
            ImGui.SetNextItemWidth(160);
            if (ImGui.SliderFloat("Arrow size", ref asz, 24f, 160f, "%.0f")) s.ArrowSize = asz;
            float ain = s.ArrowInset;
            ImGui.SetNextItemWidth(160);
            if (ImGui.SliderFloat("Distance from screen edge", ref ain, 20f, 300f, "%.0f")) s.ArrowInset = ain;
            bool ap = s.ArrowPulse;
            if (ImGui.Checkbox("Pulse", ref ap)) s.ArrowPulse = ap;
            ImGui.SameLine();
            bool ssm = s.ShowStartMarker;
            if (ImGui.Checkbox("Bobbing arrow over the start map when it is on screen", ref ssm)) s.ShowStartMarker = ssm;
            s.ArrowColorArgb = DrawProgressColorPicker("Arrow color", s.ArrowColorArgb);
            ImGui.Unindent();
        }

        int msz = s.MarkerSize;
        ImGui.SetNextItemWidth(160);
        if (ImGui.SliderInt("Star size", ref msz, 16, 120)) s.MarkerSize = msz;
        bool usm = s.DetectBonusMaps;
        if (ImGui.Checkbox("Detect bonus maps as point maps (experimental)", ref usm)) { s.DetectBonusMaps = usm; progressForce = true; }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("A map counts when its node has any bonus stat (content, Azmeri, shrines...). Maps with only the plain point stat (e.g. Rupture, Hidden Grotto) do not.");
        bool bg = s.BlockQuestGates;
        if (ImGui.Checkbox("Do not route through unfinished quest gates", ref bg)) { s.BlockQuestGates = bg; progressForce = true; }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("e.g. The Burning Monolith: it cannot be passed until the Enigma Chambers / gateways are done.");
        bool tw = s.IncludeUnknownTowers;
        if (ImGui.Checkbox("Suggest Precursor Towers whose access is unknown", ref tw)) { s.IncludeUnknownTowers = tw; progressForce = true; }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Towers are skipped by default: their 'Complete the X to access' lock is only visible in the tooltip.\nHover a tower once: if no lock is shown it becomes suggestible, if locked it stays excluded.");
        ImGui.TextDisabled($"Learned node locks: {s.LockState.Count(kv => kv.Value)} locked, {s.LockState.Count(kv => !kv.Value)} open");
        ImGui.SameLine();
        if (ImGui.SmallButton("Clear##locks")) { s.LockState.Clear(); progressForce = true; }
        bool iv = s.IncludeVisited;
        if (ImGui.Checkbox("Include visited but not completed point maps", ref iv)) s.IncludeVisited = iv;

        s.FirstColorArgb = DrawProgressColorPicker("Next target line", s.FirstColorArgb);
        s.NextColorArgb = DrawProgressColorPicker("Later targets line", s.NextColorArgb);

        int max = s.MaxTargets;
        ImGui.SetNextItemWidth(180);
        if (ImGui.SliderInt("Targets to plan", ref max, 1, 20)) s.MaxTargets = max;
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("How many consecutive targets (steps) the route shows.\nNot a points goal: a single target can give 1-2 points, and maps on the way count too.");

        if (ImGui.Button("Recalculate")) progressForce = true;
        ImGui.SameLine();
        if (ImGui.Button("Create Tour from plan")) CreateTourFromProgress();
        ImGui.SameLine();
        ImGui.TextDisabled($"{(s.UsePriorities ? "maps for these goals" : "atlas point maps")}: {progressCandidates}");

        ImGui.Separator();
        EnsureProgressPlan();

        if (progressPlan.Count == 0)
        {
            ImGui.TextDisabled(s.UsePriorities
                ? "No reachable map for the goals that are switched on (open the atlas and wait for it to load)."
                : "No reachable maps with an atlas point (open the atlas and wait for it to load).");
            DrawProgressOverrides(s);
            return;
        }

        int totalMaps = progressPlan[^1].CumMaps, totalPts = progressPlan[^1].CumPoints;
        ImGui.Text($"Plan: {totalPts} points for {totalMaps} maps  (avg {(totalPts > 0 ? totalMaps / (float)totalPts : 0f):0.0} maps/point)");

        if (ImGui.BeginTable("progress_plan", 7, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.Borders))
        {
            ImGui.TableSetupColumn("#", ImGuiTableColumnFlags.WidthFixed, 26);
            ImGui.TableSetupColumn("Target", ImGuiTableColumnFlags.WidthStretch, 220);
            ImGui.TableSetupColumn("Pts", ImGuiTableColumnFlags.WidthFixed, 34);
            ImGui.TableSetupColumn("Waystone", ImGuiTableColumnFlags.WidthFixed, 64);
            ImGui.TableSetupColumn("Maps to run", ImGuiTableColumnFlags.WidthFixed, 90);
            ImGui.TableSetupColumn("Total", ImGuiTableColumnFlags.WidthFixed, 60);
            ImGui.TableSetupColumn("Waypoint", ImGuiTableColumnFlags.WidthFixed, 70);
            ImGui.TableHeadersRow();

            for (int i = 0; i < progressPlan.Count; i++)
            {
                var st = progressPlan[i];
                ImGui.TableNextRow();
                ImGui.TableNextColumn(); ImGui.Text((i + 1).ToString());
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(st.Target?.Name ?? "?");
                if (st.Note != null) { ImGui.SameLine(); ImGui.TextDisabled($"({st.Note})"); }
                ImGui.TableNextColumn(); ImGui.Text(st.Points.ToString());
                ImGui.TableNextColumn();
                if (st.Target?.Name != null && s.Learned.TryGetValue(st.Target.Name, out var ln) && ln.Tier > 0)
                    ImGui.Text($"T{ln.Tier}");
                else ImGui.TextDisabled("hover");
                ImGui.TableNextColumn(); ImGui.Text(st.Fresh.ToString());
                ImGui.TableNextColumn(); ImGui.Text($"{st.CumMaps} / {st.CumPoints}");
                ImGui.TableNextColumn();
                if (ImGui.SmallButton($"Add##pw{i}") && st.Target != null)
                {
                    var wp = st.Target.ToWaypoint();
                    wp.Color = ArgbColor(s.NextColorArgb);
                    Settings.Waypoints.Waypoints[$"{st.Target.Coordinates.X},{st.Target.Coordinates.Y}"] = wp;
                    waypointSyncPending = true;
                }
            }
            ImGui.EndTable();
        }

        ImGui.TextDisabled("Optional: hovering a node teaches the plugin its star count / Waystone tier. Detection itself needs no hovering.");
        DrawProgressOverrides(s);
    }

    private static string ExSafe(Func<string> f) { try { return (f() ?? "").Replace('\t', ' ').Replace('\n', ' '); } catch { return "?"; } }

    private string progressExportResult = "";

    // One row per node: name, passive id/name/stats, flags. Lets us find a point marker in game data without hovering.
    private string ExportAllNodes()
    {
        try
        {
            List<Node> all;
            lock (mapCacheLock) all = mapCache.Values.ToList();
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("Name\tCoords\tVisited\tCompleted\tUnlocked\tGivesPoint\tQuest\tPassiveId\tPassiveName\tPassiveStats\tMapContent\tElementStats\tContent\tAtlasMods\tChildren\tTextures");
            foreach (var n in all.OrderBy(x => x.Name))
            {
                string pid = "", pname = "", pstats = "", mc = "";
                try
                {
                    var entry = n.MapNode?.Element?.AtlasEntry;
                    var ps = entry?.PassiveSkill;
                    pid = ps?.Id ?? ""; pname = ps?.Name ?? "";
                    if (ps != null)
                        pstats = string.Join(",", ps.Stats.Select(t => $"{t.Item1?.Key}={t.Item2}"));
                    mc = entry?.MapContent?.ToString() ?? "";
                }
                catch { }
                string es = "";
                try { es = string.Join(",", n.MapNode.Element.Stats.Select(kv => $"{kv.Key}={kv.Value}")); } catch { }
                string ct = string.Join(",", n.Content.Values.Select(c => c?.Name));
                string am = string.Join(";", n.AtlasMods.Select(m => m.Key));
                string ch = "", tx = "";
                try
                {
                    var el = n.MapNode?.Element;
                    var kids = IconHost(el)?.GetChildrenAs<ExileCore2.PoEMemory.Elements.AtlasElements.AtlasPanelNodeChild>();
                    ch = string.Join(";", kids.Select(k => string.Join("|",
                        ExSafe(() => k.TextureName), ExSafe(() => k.AtlasItemTexture), ExSafe(() => k.DisplayName),
                        ExSafe(() => k.Description), ExSafe(() => k.IsVisibleLocal.ToString()))));
                }
                catch { }
                try
                {
                    var el = n.MapNode?.Element;
                    var parts = new List<string>();
                    foreach (var c1 in el.Children)
                    {
                        parts.Add(ExSafe(() => c1.TextureNameRaw));
                        foreach (var c2 in c1.Children) parts.Add("  " + ExSafe(() => c2.TextureNameRaw));
                    }
                    tx = string.Join(";", parts);
                }
                catch { }
                sb.AppendLine($"{n.Name}\t{n.Coordinates.X},{n.Coordinates.Y}\t{n.IsVisited}\t{n.IsCompleted}\t{n.IsUnlocked}\t{n.GivesAtlasPoint}\t{n.HasAtlasQuest}\t{pid}\t{pname}\t{pstats}\t{mc}\t{es}\t{ct}\t{am}\t{ch}\t{tx}");
            }
            string dir = System.IO.Path.Combine(DirectoryFullName, "debug");
            System.IO.Directory.CreateDirectory(dir);
            string file = System.IO.Path.Combine(dir, "all_nodes.tsv");
            System.IO.File.WriteAllText(file, sb.ToString());
            ImGui.SetClipboardText(file);
            return $"Saved {all.Count} nodes (path copied): {file}";
        }
        catch (Exception e) { return "Export failed: " + e.Message; }
    }

    private void DrawProgressDebug()
    {
        ImGui.TextDisabled("Arrow status: " + progressArrowDbg);
        if (ImGui.Button("Export all nodes (debug)")) progressExportResult = ExportAllNodes();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Writes debug/all_nodes.tsv with every node's passive id, stats and flags. No hovering needed.");
        if (progressExportResult.Length > 0) ImGui.TextDisabled(progressExportResult);
        if (!ImGui.CollapsingHeader("Last tooltip read (debug)")) return;
        ImGui.TextDisabled($"Node: {(progressLastTipNode.Length == 0 ? "(none yet)" : progressLastTipNode)}   learned nodes: {Settings.Progress.Learned.Count}");
        foreach (var l in progressLastTip) ImGui.TextUnformatted(l);
    }

    private void DrawProgressOverrides(AtlasProgressSettings s)
    {
        if (!ImGui.CollapsingHeader("Manual point values (by map name)")) return;
        ImGui.TextDisabled("0 = ignore the map, 1/2/... = points it grants. Use when a node is not detected.");

        string del = null;
        foreach (var kv in s.PointOverrides.ToList())
        {
            int v = kv.Value;
            ImGui.SetNextItemWidth(70);
            if (ImGui.InputInt($"{kv.Key}##ov_{kv.Key}", ref v)) s.PointOverrides[kv.Key] = Math.Max(0, v);
            ImGui.SameLine();
            if (ImGui.SmallButton($"X##ovx_{kv.Key}")) del = kv.Key;
        }
        if (del != null) s.PointOverrides.Remove(del);

        ImGui.SetNextItemWidth(220);
        ImGui.InputTextWithHint("##ov_new", "map name, e.g. Epitaph", ref progressNewName, 64);
        ImGui.SameLine();
        if (ImGui.Button("Add##ov_add") && !string.IsNullOrWhiteSpace(progressNewName))
        {
            s.PointOverrides[progressNewName.Trim()] = 1;
            progressNewName = "";
        }
    }

    private string progressNewName = "";

    private void CreateTourFromProgress()
    {
        try
        {
            var stops = progressPlan.Where(p => p.Target != null)
                .Select(p => new TourStop { X = p.Target.Coordinates.X, Y = p.Target.Coordinates.Y }).ToList();
            if (stops.Count == 0) return;
            var tour = new Tour
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = "Atlas Progress",
                Color = GetNextTourColor(),
                Stops = stops,
            };
            Settings.Tours.Tours.Add(tour.Id, tour);
            Settings.Tours.ActiveTourId = tour.Id;
            BuildTour(tour);
            OpenPanelSection("tours");
        }
        catch (Exception e) { LogError("Atlas Progress tour: " + e.Message); }
    }

    #endregion
}
