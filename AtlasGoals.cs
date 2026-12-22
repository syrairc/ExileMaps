using System;
using System.Collections.Generic;
using System.Linq;
using ExileMaps.Classes;
using GameOffsets2.Native;
using ImGuiNET;

namespace ExileMaps;

// Atlas Progress, "My priority order": visits maps by goal (story, atlas points, masters...) in the
// order the player sets, takes lower goals along when they are close to the way, and walks over good maps
// (map weights) instead of bad ones. Only goals that bring the atlas forward: everything else is for the weights.
public partial class ExileMapsCore
{
    #region Goals

    private sealed class GoalDef
    {
        public string Key, Label, Tip;
        public bool OnByDefault;
        public string Tag;                    // label on the atlas
        public Func<Node, bool> Matches;
    }

    // Default order. Saved settings only hold key + on/off, so goals can be added here later.
    private static readonly GoalDef[] GoalDefs =
    {
        new() { Key = "story", Label = "Story and quests", Tag = "Story", OnByDefault = true,
            Tip = "Gateways, Enigma Chambers, Burning Monolith, Halls, Origin Tower (one step after the other), then other atlas quests." },
        new() { Key = "points", Label = "Fortress points", Tag = "Fortress point", OnByDefault = true,
            Tip = "Fortress maps with an icon, and the Precursor Towers on its walls. The core tree needs 75: switch this off when it is full." },
        new() { Key = "masters", Label = "Atlas Masters", Tag = "Master", OnByDefault = true,
            Tip = "Hilda: campsite and Great Beasts. Doryani: three Corrupted Nexuses and the Immured Fury.\nJado: Sealed Vault, Jade Isles, Sacred Reservoir, Derelict Mansion.\nSwitch it off when all three are unlocked." },
        new() { Key = "abyss", Label = "Abyss points", Tag = "Abyss point", OnByDefault = true, Matches = n => LeaguePoint(n, "Abyss") || HasMod(n, "abyss_overrun_no_monsters"),
            Tip = "Maps with an Abyss along the ravines to the Well of Souls, and the quest maps." },
        new() { Key = "delirium", Label = "Delirium points", Tag = "Delirium point", OnByDefault = true, Matches = n => LeaguePoint(n, "Delirium") || HasContent(n, "Giga Mirror", "GigaMirror"),
            Tip = "Only counts if the map boss dies while the mirror is active." },
        new() { Key = "ritual", Label = "Ritual points", Tag = "Ritual point", Matches = n => LeaguePoint(n, "Ritual") },
        new() { Key = "breach", Label = "Breach points", Tag = "Breach point", Matches = n => LeaguePoint(n, "Breach") || NameHas(n, "Hive Fortress") || NameHas(n, "Hive Colony"),
            Tip = "Maps with a Breach around the Monastery of the Keepers, and the Breach Stronghold." },
        new() { Key = "expedition", Label = "Expedition points", Tag = "Expedition point", Matches = n => LeaguePoint(n, "Expedition"),
            Tip = "Most Expedition points come from its bosses, not from maps." },
        new() { Key = "incursion", Label = "Vaal Temple points", Tag = "Temple point", Matches = n => LeaguePoint(n, "Incursion") },
    };

    private static bool NameHas(Node n, string text) => n.Name != null && n.Name.Contains(text, StringComparison.OrdinalIgnoreCase);

    private static bool IdHas(Node n, string text) =>
        (n.Id != null && n.Id.Contains(text, StringComparison.OrdinalIgnoreCase))
        || (n.MapType?.ShortestId != null && n.MapType.ShortestId.Contains(text, StringComparison.OrdinalIgnoreCase));

    private static bool HasContent(Node n, params string[] texts)
    {
        foreach (var c in n.Content.Values)
            foreach (var t in texts)
                if ((c?.Id != null && c.Id.Contains(t, StringComparison.OrdinalIgnoreCase))
                    || (c?.Name != null && c.Name.Contains(t, StringComparison.OrdinalIgnoreCase))) return true;
        return false;
    }

    // A map modifier from the game data, such as "Area contains a Mirror of Delirium".
    private static bool HasMod(Node n, params string[] keys)
    {
        foreach (var m in n.AtlasMods.ToArray())
            foreach (var k in keys)
                if (m.Key != null && m.Key.Contains(k, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    // Maps around the home of a league mechanic, one point each. Since 1.0 the map has no passive skill
    // for it any more, only the modifier that the mechanic is in it.
    private static bool LeaguePoint(Node n, string type) =>
        (n.GivesAtlasPoint && string.Equals(n.AtlasPointType, type, StringComparison.OrdinalIgnoreCase))
        || HasMod(n, "map_atlas_node_has_" + type);

    // A Fortress map with the icon of an Ancient Modifier ("Desert Influence", ...).
    private bool FortressIcon(Node n) => HasContent(n, "Ancient_") && HasPointMark(n);

    private static readonly string[] LeagueTypes = { "Abyss", "Delirium", "Ritual", "Breach", "Expedition", "Incursion" };

    private int PlanPoints(Node n)
    {
        if (!string.IsNullOrEmpty(n.Name) && Settings.Progress.PointOverrides.TryGetValue(n.Name, out int o)) return o;
        return Math.Max(ProgressPointValue(n), FortressIcon(n) || LeagueTypes.Any(t => LeaguePoint(n, t)) ? 1 : 0);
    }

    // Story steps in the order the game asks for them. The Monolith is visited early, but can only be
    // finished with the fragments of both Enigma Chambers.
    private const int MONOLITH_FIGHT = 4;

    private static int StoryStep(Node n)
    {
        if (NameHas(n, "Ancient Gateway")) return 0;
        if (NameHas(n, "Burning Monolith")) return n.IsVisited ? MONOLITH_FIGHT : 1;
        if (NameHas(n, "Western Gateway") || NameHas(n, "Eastern Gateway")) return 2;
        if (NameHas(n, "Enigma Chamber")) return 3;
        if (NameHas(n, "Patriarch") || NameHas(n, "Matriarch")) return 5;
        if (NameHas(n, "Origin Tower")) return 6;
        return -1;
    }

    private static readonly string[] JadoMaps = { "Sealed Vault", "Jade Isles", "Sacred Reservoir", "Derelict Mansion" };

    // What the whole atlas says about goals, read once per plan.
    private sealed class GoalFacts
    {
        public int StoryStep = int.MaxValue;                      // lowest one not finished
        public readonly HashSet<string> Done = new(StringComparer.OrdinalIgnoreCase);    // names of finished maps
        public int Nexuses;
        public int Chambers;                                      // finished Enigma Chambers
    }

    private GoalFacts ReadGoalFacts(List<Node> all)
    {
        var f = new GoalFacts();
        foreach (var n in all)
            if (n.IsCompleted && NameHas(n, "Enigma Chamber")) f.Chambers++;
        foreach (var n in all)
        {
            if (n.IsCompleted)
            {
                if (!string.IsNullOrEmpty(n.Name)) f.Done.Add(n.Name);
                if (HasContent(n, "CorruptedNexus", "Corrupted Nexus", "CorruptionNexus", "Corruption Nexus")) f.Nexuses++;
                continue;
            }
            if (!string.IsNullOrEmpty(n.Name) && Settings.Progress.PointOverrides.TryGetValue(n.Name, out int o) && o == 0) continue;
            int step = StoryStep(n);
            if (step == MONOLITH_FIGHT && f.Chambers < 2) continue;      // the doors need both fragments
            if (step >= 0) f.StoryStep = Math.Min(f.StoryStep, step);
        }
        return f;
    }

    private static string MasterOf(Node n, GoalFacts f)
    {
        if (IdHas(n, "HildaCampsite") || NameHas(n, "Hilda's Campsite")) return n.IsVisited ? null : "Hilda";
        if (HasContent(n, "HildaHunt", "Great Beast")) return "Hilda";
        if (HasContent(n, "ImmuredFury", "Immured Fury")) return "Doryani";
        if (f.Nexuses < 3 && (HasContent(n, "CorruptedNexus", "Corrupted Nexus", "CorruptionNexus", "Corruption Nexus") || NameHas(n, "Corrupted Nexus"))) return "Doryani";
        foreach (var m in JadoMaps)
            if (NameHas(n, m) && !f.Done.Contains(n.Name)) return "Jado";
        return null;
    }

    // Does the map serve this goal? label = what to write on the atlas.
    private bool ServesGoal(Node n, GoalDef g, GoalFacts f, out string label)
    {
        label = g.Tag;
        switch (g.Key)
        {
            case "story":
                int step = StoryStep(n);
                if (step >= 0) return step == f.StoryStep;
                return n.HasAtlasQuest;
            case "points":
                // Points of a league tree have goals of their own.
                if (n.GivesAtlasPoint && n.AtlasPointType != null) return false;
                if (Settings.Progress.PointOverrides.TryGetValue(n.Name ?? "", out int o)) return o > 0;
                return n.GivesAtlasPoint || NameHas(n, "Precursor Tower") || FortressIcon(n)
                    || (Settings.Progress.DetectBonusMaps && PointStat(n) > 0);
            case "masters":
                string who = MasterOf(n, f);
                if (who == null) return false;
                label = $"{g.Tag}: {who}";
                return true;
            default:
                return g.Matches(n);
        }
    }

    // Saved order plus goals it does not know yet, without unknown ones.
    private List<ProgressGoal> OrderedGoals()
    {
        var list = Settings.Progress.Goals ??= new();
        list.RemoveAll(x => x == null || GoalDefs.All(d => d.Key != x.Key));
        var seen = new HashSet<string>();
        list.RemoveAll(x => !seen.Add(x.Key));
        foreach (var d in GoalDefs)
            if (!seen.Contains(d.Key)) list.Add(new ProgressGoal { Key = d.Key, On = d.OnByDefault });
        return list;
    }

    #endregion

    #region Planner

    private readonly Dictionary<string, int> progressGoalCounts = new();

    private int GoalSignature()
    {
        var s = Settings.Progress;
        var h = new HashCode();
        h.Add(s.UsePriorities); h.Add(s.DetourMaps); h.Add(s.LayoutStrength); h.Add(weightsRecalcVersion);
        foreach (var g in OrderedGoals()) { h.Add(g.Key); h.Add(g.On); }
        foreach (var kv in s.PointOverrides) { h.Add(kv.Key); h.Add(kv.Value); }
        return h.ToHashCode();
    }

    // What running a map costs on the way: 1, less for maps with a good weight, more for bad ones.
    private float LayoutCost(Node n) =>
        Math.Max(0.25f, 1f - Settings.Progress.LayoutStrength / 100f * Math.Clamp(n.Weight / 60f, -1f, 1f));

    private void BuildPriorityPlan()
    {
        List<Node> all;
        lock (mapCacheLock) all = mapCache.Values.ToList();
        var s = Settings.Progress;

        progressByName = new(StringComparer.OrdinalIgnoreCase);
        foreach (var n in all)
            if (!string.IsNullOrEmpty(n.Name)) progressByName.TryAdd(n.Name, n);

        var defs = GoalDefs.ToDictionary(d => d.Key);
        var goals = OrderedGoals().Where(g => g.On).Select(g => defs[g.Key]).ToList();
        var facts = ReadGoalFacts(all);

        progressGoalCounts.Clear();
        var targets = new List<(Node node, int rank, string label)>();
        foreach (var n in all)
        {
            if (n.IsCompleted || !n.IsNavigable || IsHardLocked(n) || (!s.IncludeVisited && n.IsVisited)) continue;
            if (!string.IsNullOrEmpty(n.Name) && s.PointOverrides.TryGetValue(n.Name, out int o) && o == 0) continue;   // "ignore the map"
            bool taken = false;
            for (int i = 0; i < goals.Count; i++)
            {
                if (!ServesGoal(n, goals[i], facts, out string label)) continue;
                progressGoalCounts[goals[i].Key] = progressGoalCounts.GetValueOrDefault(goals[i].Key) + 1;
                if (!taken) targets.Add((n, i, label));
                taken = true;
            }
        }

        var plan = new List<ProgressStep>();
        var planned = new HashSet<Vector2i>();
        int cumMaps = 0, cumPts = 0, max = Math.Max(1, s.MaxTargets);
        int detour = Math.Max(0, s.DetourMaps);      // left for the current main target

        while (plan.Count < max)
        {
            Search(all, planned, null, out var cost, out var maps, out var parent);

            // Main target: the highest goal that can be reached, there the shortest way.
            (Node node, int rank, string label) main = default;
            float best = float.MaxValue;
            foreach (var t in targets)
            {
                if (planned.Contains(t.node.Coordinates) || !cost.TryGetValue(t.node.Coordinates, out float c)) continue;
                if (main.node != null && (t.rank > main.rank || (t.rank == main.rank && c >= best))) continue;
                main = t; best = c;
            }
            if (main.node == null) break;

            // A lower goal on the way, or at most a few maps off it, comes first.
            var pick = main;
            int used = 0;
            int direct = maps[main.node.Coordinates];
            if (direct > 1)
            {
                var way = new List<Node>();
                for (Node n = main.node; n != null; parent.TryGetValue(n.Coordinates, out n)) way.Add(n);
                Search(all, planned, way, out _, out var off, out _);
                int near = int.MaxValue;
                foreach (var t in targets)
                {
                    var at = t.node.Coordinates;
                    if (at == main.node.Coordinates || planned.Contains(at)) continue;
                    if (!maps.TryGetValue(at, out int there) || there >= direct || !off.TryGetValue(at, out int extra)) continue;
                    if (extra > detour || there > near || (there == near && extra >= used)) continue;
                    pick = t; near = there; used = extra;
                }
            }
            detour = pick.node == main.node ? Math.Max(0, s.DetourMaps) : detour - used;

            var path = new List<Node>();
            for (Node n = pick.node; n != null; parent.TryGetValue(n.Coordinates, out n)) path.Add(n);
            path.Reverse();
            int fresh = Math.Max(1, path.Count(n => !n.IsDone && !planned.Contains(n.Coordinates)));
            while (path.Count > 0 && path[0].IsDone) path.RemoveAt(0);
            if (path.Count == 0) path.Add(pick.node);
            int points = path.Where(n => !n.IsDone && !planned.Contains(n.Coordinates)).Sum(PlanPoints);
            foreach (var n in path) planned.Add(n.Coordinates);

            cumMaps += fresh; cumPts += points;
            plan.Add(new ProgressStep
            {
                Target = pick.node, Path = path, Fresh = fresh, Points = points,
                CumMaps = cumMaps, CumPoints = cumPts, Goal = pick.label,
                Note = pick.node == main.node ? pick.label : $"{pick.label}, on the way to {main.node.Name}",
            });
        }

        progressPlan = plan;
        progressPointNodes = targets.Select(t => t.node).ToList();
        progressCandidates = targets.Count;
    }

    // Cheapest ways by layout cost, and how many maps they take. From everything done, planned or open, or
    // (way != null) how far off that way: then without shortcuts over finished maps elsewhere.
    // Finished and planned maps are free.
    private void Search(List<Node> all, HashSet<Vector2i> planned, List<Node> way,
        out Dictionary<Vector2i, float> cost, out Dictionary<Vector2i, int> maps, out Dictionary<Vector2i, Node> parent)
    {
        var s = Settings.Progress;
        var c = new Dictionary<Vector2i, float>();
        var m = new Dictionary<Vector2i, int>();
        var p = new Dictionary<Vector2i, Node>();
        var pq = new PriorityQueue<(Node node, float cost), (float, int)>();

        void Reach(Node n, float nc, int nm, Node via)
        {
            if (c.TryGetValue(n.Coordinates, out float old) && (old < nc || (old == nc && m[n.Coordinates] <= nm))) return;
            c[n.Coordinates] = nc; m[n.Coordinates] = nm; p[n.Coordinates] = via;
            pq.Enqueue((n, nc), (nc, nm));
        }

        bool Passable(Node n) => !(s.BlockQuestGates && IsQuestGate(n)) && !IsHardLocked(n);

        if (way != null) foreach (var n in way) Reach(n, 0f, 0, null);
        else
            foreach (var n in all)
            {
                if (n.IsDone || planned.Contains(n.Coordinates)) { if (Passable(n)) Reach(n, 0f, 0, null); }
                else if (s.StartFromUnlocked && n.IsUnlocked && n.IsNavigable) Reach(n, LayoutCost(n), 1, null);
            }

        while (pq.TryDequeue(out var cur, out _))
        {
            var at = cur.node.Coordinates;
            if (cur.cost > c[at]) continue;
            // An unfinished quest gate may be an end but never a way through.
            if (!Passable(cur.node)) continue;
            foreach (var nb in cur.node.Neighbors.Values)
            {
                if (nb == null || !nb.IsNavigable || (way != null && nb.IsDone)) continue;
                bool free = nb.IsDone || planned.Contains(nb.Coordinates);
                Reach(nb, c[at] + (free ? 0f : LayoutCost(nb)), m[at] + (free ? 0 : 1), cur.node);
            }
        }
        cost = c; maps = m; parent = p;
    }

    #endregion

    #region Panel

    private void DrawProgressGoals(AtlasProgressSettings s)
    {
        bool use = s.UsePriorities;
        if (ImGui.Checkbox("My priority order", ref use)) { s.UsePriorities = use; progressForce = true; }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("On: the route follows the goals below from top to bottom.\nOff: nearest atlas point first, as before.");
        if (!s.UsePriorities) return;

        ImGui.Indent();
        var goals = OrderedGoals();
        int move = 0, at = -1;
        for (int i = 0; i < goals.Count; i++)
        {
            var g = goals[i];
            var def = GoalDefs.First(d => d.Key == g.Key);
            if (ImGui.SmallButton($"Up##goal_{g.Key}")) { at = i; move = -1; }
            ImGui.SameLine();
            if (ImGui.SmallButton($"Down##goal_{g.Key}")) { at = i; move = 1; }
            ImGui.SameLine();
            bool on = g.On;
            if (ImGui.Checkbox($"{def.Label}##goal_{g.Key}", ref on)) { g.On = on; progressForce = true; }
            if (def.Tip != null && ImGui.IsItemHovered()) ImGui.SetTooltip(def.Tip);
            if (!g.On) continue;
            ImGui.SameLine();
            ImGui.TextDisabled($"{progressGoalCounts.GetValueOrDefault(g.Key)} maps");
        }
        if (at >= 0 && at + move >= 0 && at + move < goals.Count)
        {
            (goals[at], goals[at + move]) = (goals[at + move], goals[at]);
            progressForce = true;
        }
        if (ImGui.SmallButton("Reset order")) { s.Goals.Clear(); progressForce = true; }

        int det = s.DetourMaps;
        ImGui.SetNextItemWidth(180);
        if (ImGui.SliderInt("Extra maps for lower goals", ref det, 0, 5)) { s.DetourMaps = det; progressForce = true; }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("A lower goal close to the way is taken along if it costs at most this many extra maps per main target.");
        int lay = s.LayoutStrength;
        ImGui.SetNextItemWidth(180);
        if (ImGui.SliderInt("Prefer good maps %", ref lay, 0, 100)) { s.LayoutStrength = lay; progressForce = true; }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("How much map weights (Weights tab) bend the way. 0 = always the fewest maps.");
        ImGui.Unindent();
        ImGui.Separator();
    }

    #endregion
}
