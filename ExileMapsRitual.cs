using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Numerics;
using Newtonsoft.Json;
using ExileCore2.PoEMemory.Models;
using ExileCore2.RitualAtlas;
using ExileCore2.Shared.Enums;
using GameOffsets2.Native;
using RectangleF = ExileCore2.Shared.RectangleF;
using ExileMaps.Classes;
using ExileImGui2;

namespace ExileMaps;

public partial class ExileMapsCore
{
    #region Ritual Foretelling

    private class RitualModDef { public string id { get; set; } public string text { get; set; } public string item { get; set; } public int count { get; set; } }

    private static List<RitualModDef> ritualMods;
    private static Dictionary<string, RitualModDef> ritualModsByKey;

    public void UpdateRitualModData()
    {
        try
        {
            var path = Path.Combine(DirectoryFullName, "json", "ritualmods.json");
            if (!File.Exists(path)) { LogError($"ritualmods.json missing: {path}"); return; }
            ritualMods = JsonConvert.DeserializeObject<List<RitualModDef>>(File.ReadAllText(path));
            if (ritualMods == null) return;
            foreach (var r in ritualMods)
                if (!string.IsNullOrEmpty(r.id))
                    Settings.GameData.Foretellings[r.id] = string.IsNullOrWhiteSpace(r.text) ? r.id : r.text;
            ritualModsByKey = new Dictionary<string, RitualModDef>(StringComparer.Ordinal);
            foreach (var r in ritualMods)
                if (!string.IsNullOrEmpty(r.id)) ritualModsByKey[r.id] = r;
            RebuildWeightEditorIds();
        }
        catch (Exception e) { LogError($"UpdateRitualModData failed: {e.Message}"); }
    }

    private Func<BaseItemType, double> ninjaPrice;

    private Func<BaseItemType, double> NinjaBridge()
    {
        if (ninjaPrice != null) return ninjaPrice;
        try { ninjaPrice = GameController.PluginBridge.GetMethod<Func<BaseItemType, double>>("NinjaPrice.GetBaseItemTypeValue"); }
        catch (Exception e) { LogError($"NinjaPricer bridge lookup failed: {e.Message}"); }
        return ninjaPrice;
    }

    private Dictionary<string, BaseItemType> BaseItemsByName()
    {
        var index = new Dictionary<string, BaseItemType>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var b in GameController.Files.BaseItemTypes.Contents.Values)
                if (!string.IsNullOrEmpty(b?.BaseName)) index.TryAdd(b.BaseName, b);
        }
        catch (Exception e) { LogError($"BaseItemsByName failed: {e.Message}"); }
        return index;
    }

    private readonly Dictionary<string, double> foretellPrices = new();
    private string foretellPriceUnit = "ex";
    private const string DivineBaseName = "Divine Orb";

    public double ForetellPrice(string id) =>
        id != null && foretellPrices.TryGetValue(id, out double v) ? v : 0d;

    public int RefreshForetellPrices(out string note)
    {
        note = null;
        foretellPrices.Clear();
        try
        {
            var rows = ritualMods;
            if (rows == null || rows.Count == 0) { note = "ritualmods.json not loaded"; return 0; }

            var bridge = NinjaBridge();
            if (bridge == null) { note = "NinjaPricer not loaded"; return 0; }

            var bases = BaseItemsByName();
            double divRate = bases.TryGetValue(DivineBaseName, out var divBase) ? bridge(divBase) : 0d;
            if (divRate > 0) foretellPriceUnit = "div";
            else { divRate = 1d; foretellPriceUnit = "ex"; }

            int unpriced = 0;
            foreach (var r in rows)
            {
                if (string.IsNullOrEmpty(r.id) || string.IsNullOrEmpty(r.item)) continue;
                if (!bases.TryGetValue(r.item, out var bit)) { unpriced++; continue; }
                double unit = bridge(bit);
                if (unit <= 0) { unpriced++; continue; }
                foretellPrices[r.id] = unit * Math.Max(1, r.count) / divRate;
            }
            note = unpriced > 0 ? $"{foretellPrices.Count} priced, {unpriced} unpriced" : $"{foretellPrices.Count} priced";
            return foretellPrices.Count;
        }
        catch (Exception e) { note = e.Message; LogError($"RefreshForetellPrices failed: {e.Message}"); return 0; }
    }

    public int AutoAssignForetellWeights(bool logScale, out string note)
    {
        note = null;
        try
        {
            var rows = ritualMods;
            if (rows == null || rows.Count == 0) { note = "ritualmods.json not loaded"; return 0; }


            RefreshForetellPrices(out _);
            var values = foretellPrices;
            if (values.Count == 0) { note = "no prices available"; return 0; }

            double max = 0;
            foreach (var v in values.Values) if (v > max) max = v;
            if (max <= 0) { note = "no prices available"; return 0; }

            foreach (var (id, v) in values)
            {
                double frac = logScale ? Math.Log(1 + v) / Math.Log(1 + max) : v / max;
                Settings.Active.Foretellings[id] = (float)Math.Round(frac * maxForetellWeight, 1);
            }

            weightsDirty = true;
            note = $"{values.Count} weighted";
            return values.Count;
        }
        catch (Exception e) { note = e.Message; LogError($"AutoAssignForetellWeights failed: {e.Message}"); return 0; }
    }

    private LineModEntry[] foretellEntries;

    private readonly Dictionary<(int depth, int index), List<RitualModDef>> foretellRollMemo = new();
    private int foretellRollSeed = int.MinValue;
    private int foretellRollLive = -1;
    private bool foretellRollOk;
    private bool foretellRollFailed;

    private bool BuildForetellRows()
    {
        if (foretellEntries != null) return foretellEntries.Length > 0;
        try
        {
            var rows = GameController.Files.RitualAtlasLineMods?.EntriesList;
            if (rows == null || rows.Count == 0) return false;

            var stats = RitualStats();
            var built = new List<LineModEntry>(rows.Count);
            foreach (var r in rows)
            {
                var mod = r?.Mod1;
                if (mod == null) continue;
                built.Add(new LineModEntry
                {
                    Weight = (uint)Math.Max(0, r.Weight),
                    Flag14 = (uint)(r.Stat?.ID ?? 0),
                    Keys = (mod.Groups ?? []).Select(g => new LineModKey(g)).ToArray(),
                    Mod = r,
                });
            }
            int usable = built.Count(b => b.Weight > 0 && (b.Flag14 == 0 || stats.GetValueOrDefault((GameStat)b.Flag14) > 0));
            if (Settings.Features.DebugRitualRolls)
                LogMessage($"ForetellRows n={built.Count} usable={usable}");
            if (usable == 0) return false;

            foretellEntries = built.ToArray();
            return true;
        }
        catch (Exception e) { LogError($"BuildForetellRows failed: {e.Message}"); return false; }
    }

    private static RitualModDef ForetellDef(string key) =>
        ritualModsByKey != null && ritualModsByKey.TryGetValue(key, out var def)
            ? def
            : new RitualModDef { id = key, text = key };

    private List<RitualModDef> ForetellRoll(int depth, int index)
    {
        var empty = new List<RitualModDef>();
        var panel = AtlasPanel;
        if (panel == null || depth <= 0) return empty;

        int seed = panel.RitualForetoldSeed;
        int live = RitualLineCount();
        if (seed != foretellRollSeed)
        {
            foretellRollOk = false;
            foretellRollFailed = false;
            foretellEntries = null;
        }
        if (seed != foretellRollSeed || live != foretellRollLive)
        {
            foretellRollMemo.Clear();
            foretellRollSeed = seed;
            foretellRollLive = live;
        }
        if (foretellRollMemo.TryGetValue((depth, index), out var cached)) return cached;

        if (!BuildForetellRows()) { foretellRollFailed = true; return empty; }

        RollResult roll;
        try { roll = RitualAtlasRoll.Predict((uint)seed, (uint)depth, (uint)index, foretellEntries, RitualStats()); }
        catch (Exception e) { LogError($"RitualAtlasRoll.Predict failed: {e.Message}"); foretellRollFailed = true; return empty; }
        if (!roll.Success || roll.Entries == null || roll.Entries.Count == 0) { foretellRollFailed = true; return empty; }

        var result = new List<RitualModDef>(2);
        foreach (var e in roll.Entries)
            if (e.Mod?.Mod1 != null) result.Add(ForetellDef(e.Mod.Mod1.Key));
        if (result.Count == 0) { foretellRollFailed = true; return empty; }

        if (Settings.Features.DebugRitualRolls)
            LogMessage($"ForetellRoll seed={seed} live={live} d={depth} i={index} -> [{string.Join("|", result.Select(p => p.id))}]");

        foretellRollOk = true;
        foretellRollMemo[(depth, index)] = result;
        return result;
    }

    private float ForetellValueOf(List<RitualModDef> picks)
    {
        float v = 0f;
        if (picks != null)
            foreach (var p in picks) v += (float)ForetellPrice(p.id);
        return v;
    }

    private float ForetellWeightOf(List<RitualModDef> picks)
    {
        float w = 0f;
        if (picks != null)
            foreach (var p in picks) w += Settings.ForetellingWeight(p.id);
        return w;
    }

    private int RitualLineCount()
    {
        try { return AtlasPanel?.SelectedForetoldRitualMaps?.Count ?? 0; }
        catch { return 0; }
    }

    private static bool SameCoord(Vector2i a, Vector2i b) => a.X == b.X && a.Y == b.Y;

    private List<Vector2i> RitualSelected()
    {
        try { return new List<Vector2i>(AtlasPanel?.SelectedForetoldRitualMaps ?? []); }
        catch { return []; }
    }

    private List<Vector2i> RitualNeighbours(Vector2i coord)
    {
        try
        {
            var set = AtlasPanel?.Points?.FirstOrDefault(p => p.Source == coord);
            return set?.Targets ?? [];
        }
        catch { return []; }
    }

    private const int RitualBaseLineLength = 5;
    private const long RitualStatsCacheMs = 500;
    private Dictionary<GameStat, int> ritualStatsCached = new();
    private long ritualStatsAt = -RitualStatsCacheMs;

    private Dictionary<GameStat, int> RitualStats()
    {
        long now = Environment.TickCount64;
        if (now - ritualStatsAt < RitualStatsCacheMs) return ritualStatsCached;
        ritualStatsAt = now;
        try { ritualStatsCached = GameController.IngameState.ServerData.AtlasStats ?? new(); }
        catch { ritualStatsCached = new(); }
        return ritualStatsCached;
    }

    private const long RitualMaxLineCacheMs = 500;
    private long ritualMaxLineAt;
    private int ritualMaxLineCached = RitualBaseLineLength;

    private int RitualMaxLine()
    {
        long now = Environment.TickCount64;
        if (now - ritualMaxLineAt < RitualMaxLineCacheMs) return ritualMaxLineCached;
        ritualMaxLineAt = now;
        ritualMaxLineCached = RitualBaseLineLength + RitualStats().GetValueOrDefault(GameStat.MapRitualRiteAdditionalMaps);
        return ritualMaxLineCached;
    }

    private List<Vector2i> RitualValidTargets()
    {
        try
        {
            var list = new List<Vector2i>(AtlasPanel?.SelectableForetoldRitualMaps ?? []);
            list.Sort((p, q) => p.X != q.X ? p.X.CompareTo(q.X) : p.Y.CompareTo(q.Y));
            return list;
        }
        catch { return []; }
    }

    private HashSet<Vector2i> ritualValidNow = new();
    private long ritualValidNowAt;
    private const int RitualValidCacheMs = 500;

    private HashSet<Vector2i> RitualValidNow()
    {
        long now = Environment.TickCount64;
        if (now - ritualValidNowAt > RitualValidCacheMs)
        {
            ritualValidNow = new HashSet<Vector2i>(RitualValidTargets());
            ritualValidNowAt = now;
            if (Settings.Features.DebugRitualRolls)
                LogMessage($"RitualValidNow n={ritualValidNow.Count} [{string.Join(" ", ritualValidNow.Select(c => $"({c.X},{c.Y})"))}]");
        }
        return ritualValidNow;
    }

    private bool RitualSelectableNow(Vector2i coord)
    {
        if (!RitualSelectable(coord)) return false;
        var valid = RitualValidNow();
        return valid.Count == 0 || valid.Contains(coord);
    }

    private bool RitualSelectable(Vector2i coord)
    {
        lock (mapCacheLock)
            return !mapCache.TryGetValue(coord, out var n) || n == null || !n.IsDone;
    }

    private List<Vector2i> RitualCandidates(Vector2i tip, List<Vector2i> selected)
    {
        var raw = RitualNeighbours(tip);
        var result = new List<Vector2i>();
        foreach (var c in raw)
        {
            bool taken = false;
            foreach (var s in selected) if (SameCoord(s, c)) { taken = true; break; }
            if (!taken) result.Add(c);
        }
        result.Sort((p, q) => p.X != q.X ? p.X.CompareTo(q.X) : p.Y.CompareTo(q.Y));
        return result;
    }

    private string PlanLabel(Vector2i coord) =>
        $"{NodeNameAt(coord)} [{coord.X},{coord.Y}]{(IsLockedNode(coord) ? "  (locked)" : "")}";

    private bool IsLockedNode(Vector2i coord) => NodeAtCoords(coord) is { IsVisible: false };

    private bool RitualPlannable(Vector2i coord) =>
        !Settings.Features.RitualPlanUnlockedOnly || !IsLockedNode(coord);

    private string NodeNameAt(Vector2i coord)
    {
        lock (mapCacheLock)
            return mapCache.TryGetValue(coord, out var n) && !string.IsNullOrWhiteSpace(n?.Name) ? n.Name : coord.ToString();
    }

    private bool ReadRitualLineState(out int seed, out int depth, out bool selecting)
    {
        seed = 0; depth = 0; selecting = false;
        try
        {
            var panel = AtlasPanel;
            if (panel == null) return false;
            seed = panel.RitualForetoldSeed;
            depth = RitualLineCount();
            selecting = panel.IsRitualForetoldSelectionActive;

            if (Settings.Features.DebugRitualRolls)
            {
                var state = (seed, depth, selecting);
                if (!state.Equals(ritualLineStateLogged))
                {
                    ritualLineStateLogged = state;
                    LogMessage($"RitualLineState seed={seed} depth={depth} selecting={selecting} maxLine={RitualMaxLine()} valid={RitualValidTargets().Count}");
                }
            }
            return true;
        }
        catch { return false; }
    }

    private (int seed, int depth, bool selecting) ritualLineStateLogged = (int.MinValue, -1, false);

    private static readonly string[] ForetellPrefixes = { "Foretold Proliferation: ", "Foretold Bounty: " };

    private static string ForetellText(RitualModDef d)
    {
        if (d == null) return "-";
        var t = string.IsNullOrWhiteSpace(d.text) ? d.id : d.text;
        foreach (var pre in ForetellPrefixes)
            if (t.StartsWith(pre, StringComparison.Ordinal)) return t.Substring(pre.Length);
        return t;
    }

    private System.Drawing.Color ForetellColor(RitualModDef d)
    {
        if (d == null) return OverlayText;
        float w = Settings.ForetellingWeight(d.id);
        if (MathF.Abs(w) < 0.5f) return OverlayText;
        return ColorUtils.WithAlphaOf(WeightRampColor(w, minForetellWeight, maxForetellWeight), OverlayText);
    }

    private List<Vector2i> ritualPlan = new();
    private readonly Dictionary<Vector2i, int> ritualPlanSteps = new();
    public bool ritualStartSearchPending;
    private List<Vector2i> ritualBestStartPlan = new();
    private (int seed, int wver, int steps, bool dataOk, bool unlocked) ritualBestStartKey;
    private string ritualStartSearchNote;
    private string ritualPlanActionNote;
    private bool ritualUiActive;
    private Vector2 ritualUiPos;
    private Vector2 ritualPanelSize;
    private bool ritualPanelDragging;
    private Vector2 ritualPanelGrab;
    private static readonly System.Drawing.Color RitualPanelBg = System.Drawing.Color.FromArgb(228, 0, 0, 0);
    private bool ritualUiAtStart;
    private List<Vector2i> ritualShownPlan = new();
    private const float RitualHoverSlack = 0.6f;
    public List<Vector2i> RitualPlanCoords => ritualPlan;
    private (int seed, int depth, Vector2i tip, int wver, int steps, bool dataOk, bool unlocked) ritualPlanKey;

    private List<Vector2i> RitualCandidatesMemo(Vector2i tip, List<Vector2i> selected)
    {
        var raw = RitualNeighbours(tip);
        var result = new List<Vector2i>();
        foreach (var c in raw)
        {
            bool taken = false;
            foreach (var sel in selected) if (SameCoord(sel, c)) { taken = true; break; }
            if (!taken) result.Add(c);
        }
        result.Sort((p, q) => p.X != q.X ? p.X.CompareTo(q.X) : p.Y.CompareTo(q.Y));
        return result;
    }

    private float RitualBestPath(int depth, Vector2i tip, List<Vector2i> selected, int steps, List<Vector2i> into)
        => RitualBestPath(depth, tip, selected, steps, into, false);

    private float RitualBestPath(int depth, Vector2i tip, List<Vector2i> selected, int steps, List<Vector2i> into, bool liveStep)
    {
        into.Clear();
        if (steps <= 0) return 0f;
        var candidates = RitualCandidatesMemo(tip, selected);
        if (candidates.Count == 0) return 0f;

        float best = float.NegativeInfinity;
        var scratch = new List<Vector2i>();
        for (int i = 0; i < candidates.Count; i++)
        {
            if (liveStep ? !RitualSelectableNow(candidates[i]) : !RitualSelectable(candidates[i])) continue;
            if (!RitualPlannable(candidates[i])) continue;
            float here = ForetellWeightOf(ForetellRoll(depth, i));
            selected.Add(candidates[i]);
            float rest = RitualBestPath(depth + 1, candidates[i], selected, steps - 1, scratch);
            selected.RemoveAt(selected.Count - 1);
            if (here + rest > best)
            {
                best = here + rest;
                into.Clear();
                into.Add(candidates[i]);
                into.AddRange(scratch);
            }
        }
        return best == float.NegativeInfinity ? 0f : best;
    }

    private float RitualEvaluateStart(Vector2i start, int steps, List<Vector2i> into)
    {
        into.Clear();
        into.Add(start);
        if (steps <= 1) return 0f;
        var tail = new List<Vector2i>();
        float score = RitualBestPath(1, start, new List<Vector2i> { start }, steps - 1, tail);
        into.AddRange(tail);
        return score;
    }

    private int RitualStartSteps()
    {
        int steps = Math.Clamp(Settings.Features.RitualPlanSteps, 1, 8);
        int cap = RitualMaxLine();
        return cap > 0 ? Math.Min(steps, cap) : steps;
    }

    private List<Vector2i> RitualPlanFromStart(int seed, Vector2i start)
    {
        var key = (seed, -1, start, weightsRecalcVersion, RitualStartSteps(), foretellRollOk, Settings.Features.RitualPlanUnlockedOnly);
        if (key.Equals(ritualPlanKey)) return ritualPlan;
        ritualPlanKey = key;
        var plan = new List<Vector2i>();
        RitualEvaluateStart(start, RitualStartSteps(), plan);
        ritualPlan = plan;
        return plan;
    }

    private void SearchBestRitualStart(int seed, List<Vector2i> starts)
    {
        int steps = RitualStartSteps();

        var best = new List<Vector2i>();
        float bestScore = float.NegativeInfinity;
        var scratch = new List<Vector2i>();
        int looked = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        foreach (var start in starts)
        {
            if (!RitualSelectable(start) || !RitualPlannable(start)) continue;
            looked++;
            float score = RitualEvaluateStart(start, steps, scratch);
            if (score > bestScore) { bestScore = score; best = new List<Vector2i>(scratch); }
        }
        sw.Stop();

        ritualBestStartPlan = best;
        ritualBestStartKey = (seed, weightsRecalcVersion, steps, foretellRollOk, Settings.Features.RitualPlanUnlockedOnly);
        ritualStartSearchNote = $"searched {looked} starts in {sw.ElapsedMilliseconds} ms";
        ritualPlanKey = default;
    }

    private void RefreshRitualPlan(int seed, int depth, Vector2i tip, List<Vector2i> selected)
    {
        int remaining = RitualMaxLine() - depth;
        int steps = Math.Clamp(Settings.Features.RitualPlanSteps, 1, 8);
        if (remaining > 0) steps = Math.Min(steps, remaining);
        else steps = 0;
        var key = (seed, depth, tip, weightsRecalcVersion, steps, foretellRollOk, Settings.Features.RitualPlanUnlockedOnly);
        if (key.Equals(ritualPlanKey)) return;
        ritualPlanKey = key;
        var plan = new List<Vector2i>();
        if (steps > 0)
            RitualBestPath(depth, tip, new List<Vector2i>(selected), steps, plan, true);
        ritualPlan = plan;
        
    }

    private bool RitualNodeRect(Vector2i coord, out RectangleF rect)
    {
        rect = default;
        Node node;
        lock (mapCacheLock)
            if (!mapCache.TryGetValue(coord, out node)) node = null;
        if (node == null) return false;
        rect = GetNodeRect(node);
        return !rect.IsEmpty && rect.Width > 0 && IsOnScreen(rect.Center);
    }

    private readonly HashSet<Vector2i> ritualPaneled = new();

    private void RitualNodePanel(Vector2i coord, RectangleF rect, Vector2 screen, List<(string text, System.Drawing.Color color)> lines)
    {
        if (!ritualPaneled.Add(coord)) return;
        const float pad = 6f;
        var (boxW, boxH, lineH) = MeasurePanel(lines, pad);
        float x = Math.Clamp(rect.Center.X - boxW / 2f, 0f, MathF.Max(0f, screen.X - boxW));
        float y = rect.Top - boxH - 2f;
        if (y < 0f) y = rect.Bottom + 2f;
        RegisterPanel(new Vector2(x, y), boxW, boxH, pad, lineH, lines);
    }

    private class RitualStartRow
    {
        public Vector2i Start;
        public string Name = "";
        public float Weight;
        public float Value;
        public int Maps;
        public int Visible;
        public List<Vector2i> Plan = new();
    }

    private List<RitualStartRow> ritualStartRows = new();
    private string ritualStartRowsNote;
    private string ritualStartFilter = "";

    private void BuildRitualStartRows()
    {
        var rows = new List<RitualStartRow>();
        ritualStartRowsNote = null;
        try
        {
            if (!ReadRitualLineState(out _, out int depth, out bool selecting) || !selecting)
            { ritualStartRowsNote = "Open Invoke Rite on the atlas."; ritualStartRows = rows; return; }
            if (depth > 0)
            { ritualStartRowsNote = "The Rite has already started."; ritualStartRows = rows; return; }

            var starts = RitualValidTargets();
            int steps = RitualStartSteps();
            var sw = System.Diagnostics.Stopwatch.StartNew();

            var scratch = new List<Vector2i>();
            foreach (var start in starts)
            {
                if (!RitualSelectable(start) || !RitualPlannable(start)) continue;
                float weight = RitualEvaluateStart(start, steps, scratch);
                var plan = new List<Vector2i>(scratch);

                float value = 0f;
                var walk = new List<Vector2i>();
                Vector2i? at = null;
                for (int step = 0; step < plan.Count; step++)
                {
                    if (at.HasValue)
                    {
                        var cand = RitualCandidatesMemo(at.Value, walk);
                        int idx = cand.FindIndex(v => SameCoord(v, plan[step]));
                        if (idx >= 0) value += ForetellValueOf(ForetellRoll(step, idx));
                    }
                    walk.Add(plan[step]);
                    at = plan[step];
                }

                rows.Add(new RitualStartRow {
                    Start = start, Name = NodeNameAt(start),
                    Weight = weight, Value = value, Maps = plan.Count,
                    Visible = plan.Count(c => !IsLockedNode(c)), Plan = plan,
                });
            }
            sw.Stop();
            rows.Sort((a, b) => b.Weight.CompareTo(a.Weight));
            ritualStartRowsNote = $"{rows.Count} starts scored in {sw.ElapsedMilliseconds} ms";
        }
        catch (Exception e) { ritualStartRowsNote = e.Message; LogError($"BuildRitualStartRows failed: {e.Message}"); }
        ritualStartRows = rows;
    }

    private void DrawRitualBody()
    {
        if (ImGui.Button("Score all starts")) BuildRitualStartRows();
        Controls.Tip("Plans from every valid starting map.");
        if (!string.IsNullOrEmpty(ritualStartRowsNote))
        {
            ImGui.SameLine();
            ImGui.TextDisabled(ritualStartRowsNote);
        }

        if (ritualStartRows.Count == 0) return;

        var cols = new List<TableColumn<RitualStartRow>>
        {
            new() {
                Header = "WP", Width = 34f,
                Draw = (r, _) => {
                    var n = NodeAtCoords(r.Start);
                    bool wp = n != null && HasWaypoint(n);
                    if (ImGui.Checkbox("##wp", ref wp) && n != null) {
                        if (wp) AddWaypoint(n); else RemoveWaypoint(n);
                    }
                    Controls.Tip(wp ? "Remove waypoint" : "Add waypoint");
                },
            },
            new() {
                Header = "Map", Width = 0f, SortKey = r => r.Name,
                Draw = (r, _) => { ImGui.AlignTextToFramePadding(); ImGui.TextUnformatted($"{r.Name} [{r.Start.X},{r.Start.Y}]"); },
            },
            new() {
                Header = "Maps", Width = 50f, SortKey = r => r.Visible,
                Draw = (r, _) => {
                    ImGui.AlignTextToFramePadding();
                    ImGui.TextUnformatted($"{r.Visible}/{r.Maps}");
                    Controls.Tip(r.Visible >= r.Maps ? "All maps visible" : $"{r.Maps - r.Visible} fogged, unfog first");
                },
            },
            new() {
                Header = "Weight", Width = 70f, SortKey = r => r.Weight,
                Draw = (r, _) => { ImGui.AlignTextToFramePadding(); ImGui.TextUnformatted($"{r.Weight:0.#}"); },
            },
            new() {
                Header = "Value", Width = 80f, SortKey = r => r.Value,
                Draw = (r, _) => { ImGui.AlignTextToFramePadding(); ImGui.TextUnformatted($"{r.Value:0.##} {foretellPriceUnit}"); },
            },
            new() {
                Header = "Tour", Width = 46f,
                Draw = (r, _) => {
                    if (ImGui.SmallButton("Tour")) { ritualShownPlan = r.Plan; RitualPlanToTour(); }
                    Controls.Tip("Build a tour of this whole route.");
                },
            },
        };

        if (HacksCameraPanReady)
            cols.Add(new TableColumn<RitualStartRow> {
                Header = "Goto", Width = 50f,
                Draw = (r, _) => {
                    if (ImGui.SmallButton("Goto")) GotoNode(NodeAtCoords(r.Start));
                    Controls.Tip("Pan the atlas to this map.");
                },
            });

        SortableTable.Draw("rite_starts", ritualStartRows, cols.ToArray(), ref ritualStartFilter,
            r => r.Name, Math.Max(120f, ImGui.GetContentRegionAvail().Y));
    }

    private Vector2 RitualPanelPos()
    {
        var p = Settings.Features.RitualPanelPos;
        if (p == Vector2.Zero) p = new Vector2(20f, 180f);
        return p;
    }

    private void HandleRitualPanelDrag()
    {
        var io = ImGui.GetIO();
        var pos = RitualPanelPos();
        if (!ritualPanelDragging)
        {
            if (io.WantCaptureMouse) return;
            if (!io.KeyShift || !ImGui.IsMouseClicked(ImGuiMouseButton.Left)) return;
            var rect = new RectangleF(pos.X, pos.Y, ritualPanelSize.X, ritualPanelSize.Y);
            if (!rect.Contains(io.MousePos.X, io.MousePos.Y)) return;
            ritualPanelDragging = true;
            ritualPanelGrab = io.MousePos - pos;
        }
        if (!ImGui.IsMouseDown(ImGuiMouseButton.Left)) { ritualPanelDragging = false; return; }

        var next = io.MousePos - ritualPanelGrab;
        var vp = ImGui.GetMainViewport();
        next.X = Math.Clamp(next.X, vp.Pos.X, vp.Pos.X + Math.Max(0f, vp.Size.X - ritualPanelSize.X));
        next.Y = Math.Clamp(next.Y, vp.Pos.Y, vp.Pos.Y + Math.Max(0f, vp.Size.Y - ritualPanelSize.Y));
        Settings.Features.RitualPanelPos = next;
    }

    public void DrawRitualOverlayButtons()
    {
        if (!ritualUiActive) { ritualPanelDragging = false; return; }
        try
        {
            HandleRitualPanelDrag();

            ImGui.SetNextWindowPos(ritualUiPos, ImGuiCond.Always);
            var flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove
                      | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoScrollbar
                      | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing;

            if (ImGui.Begin("##rite_actions", flags))
            {
                ImGui.BeginDisabled(!ritualUiAtStart);
                if (ImGui.Button("Find best start")) ritualStartSearchPending = true;
                ImGui.EndDisabled();

                bool hasPlan = ritualShownPlan is { Count: > 0 };
                ImGui.SameLine();
                ImGui.BeginDisabled(!hasPlan);
                if (HacksCameraPanReady)
                {
                    if (ImGui.Button("Go to first map")) GotoNode(NodeAtCoords(ritualShownPlan[0]));
                    ImGui.SameLine();
                }
                if (ImGui.Button("Waypoint to first map")) ritualPlanActionNote = RitualPlanToWaypoint();
                ImGui.SameLine();
                if (ImGui.Button("Tour whole Rite")) ritualPlanActionNote = RitualPlanToTour();
                ImGui.EndDisabled();

                if (!string.IsNullOrEmpty(ritualPlanActionNote))
                    ImGui.TextDisabled(ritualPlanActionNote);
            }
            ImGui.End();
        }
        catch (Exception e) { LogError($"DrawRitualOverlayButtons failed: {e.Message}"); }
    }

    public string RitualPlanToWaypoint()
    {
        var plan = ritualShownPlan;
        if (plan == null || plan.Count == 0) return "no plan";
        var node = NodeAtCoords(plan[0]);
        if (node == null) return "first map not cached";
        AddWaypoint(node);
        OpenPanelSection("waypoints");
        return $"waypoint on {PlanLabel(plan[0])}";
    }

    public string RitualPlanToTour()
    {
        var plan = ritualShownPlan;
        if (plan == null || plan.Count == 0) return "no plan";

        var tour = new Tour
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = $"Rite {NodeNameAt(plan[0])} [{plan[0].X},{plan[0].Y}]",
            Color = GetNextTourColor(),
            Stops = plan.Select(c => new TourStop { X = c.X, Y = c.Y }).ToList(),
        };
        Settings.Tours.Tours.Add(tour.Id, tour);
        Settings.Tours.ActiveTourId = tour.Id;
        BuildTour(tour);
        OpenPanelSection("tours");
        return $"tour of {plan.Count} maps";
    }

    private void LayoutRitualForetellings()
    {
        long tRitual = Stopwatch.GetTimestamp();
        try { LayoutRitualForetellingsInner(); }
        finally { PerfMonitor.Record("Render.RitualForetell", Stopwatch.GetTimestamp() - tRitual); }
    }

    private void LayoutRitualForetellingsInner()
    {
        ritualPlanSteps.Clear();
        ritualPaneled.Clear();
        ritualUiActive = false;
        if (!Settings.Features.ShowRitualForetellings) return;
        try
        {
            if (!ReadRitualLineState(out int seed, out int depth, out bool selecting)) return;
            if (ritualMods == null || ritualMods.Count == 0) return;

            if (!selecting) return;

            var selected = RitualSelected();
            bool atStart = selected.Count == 0;
            var tip = atStart ? default : selected[selected.Count - 1];

            var options = atStart ? RitualValidTargets() : RitualCandidates(tip, selected);
            if (options.Count == 0) return;

            var tint = ButtonKindColor(RitualKind);
            var sub = System.Drawing.Color.FromArgb(180, 180, 180, 180);
            var mouse = ImGui.GetMousePos();
            var screen = GameController.Window.GetWindowRectangleTimeCache.Size;

            Vector2i? hovered = null;
            float bestDist = float.MaxValue;
            foreach (var c in options)
            {
                if (!RitualNodeRect(c, out var hr)) continue;
                float pad2 = MathF.Max(hr.Width, hr.Height) * RitualHoverSlack;
                var grown = new RectangleF(hr.X - pad2, hr.Y - pad2, hr.Width + pad2 * 2f, hr.Height + pad2 * 2f);
                if (!grown.Contains(mouse)) continue;
                float dist = Vector2.Distance(hr.Center, mouse);
                if (dist < bestDist) { bestDist = dist; hovered = c; }
            }

            var pendingHover = new List<(Vector2i coord, RectangleF rect, List<(string, System.Drawing.Color)> lines)>();
            if (hovered.HasValue)
            {
                var next = new List<Vector2i>(selected) { hovered.Value };
                var onward = RitualCandidates(hovered.Value, next);
                for (int j = 0; j < onward.Count; j++)
                {
                    if (!RitualSelectable(onward[j])) continue;
                    if (!RitualNodeRect(onward[j], out var orect)) continue;
                    var lines = new List<(string, System.Drawing.Color)>();
                    foreach (var p2 in ForetellRoll(depth + 1, j))
                        lines.Add((ForetellText(p2), ForetellColor(p2)));
                    if (lines.Count == 0) continue;
                    pendingHover.Add((onward[j], orect, lines));
                }
            }

            void FlushHover()
            {
                foreach (var (c, r, l) in pendingHover) RitualNodePanel(c, r, screen, l);
            }

            if (!Settings.Features.RitualPlanner) { FlushHover(); return; }
            if (foretellPricesStale) { RefreshForetellPrices(out foretellPriceNote); foretellPricesStale = false; }

            List<Vector2i> plan;
            if (atStart)
            {
                if (ritualStartSearchPending)
                {
                    SearchBestRitualStart(seed, options);
                    ritualStartSearchPending = false;
                }

                if (hovered.HasValue) plan = RitualPlanFromStart(seed, hovered.Value);
                else if (ritualBestStartKey.Equals((seed, weightsRecalcVersion, RitualStartSteps(), foretellRollOk, Settings.Features.RitualPlanUnlockedOnly)))
                    plan = ritualBestStartPlan;
                else plan = null;

                if (plan == null || plan.Count == 0)
                {
                    var hint = new List<(string, System.Drawing.Color)>
                    {
                        ("Rite not started", tint),
                        ("hover any glowing map to plan from it, or use Find best start", sub),
                    };
                    var (hw2, hh2, hl2) = MeasurePanel(hint, 6f);
                    var hpos = RitualPanelPos();
                    RegisterPanel(hpos, hw2, hh2, 6f, hl2, hint, RitualPanelBg);
                    ritualPanelSize = new Vector2(hw2, hh2);
                    ritualUiActive = true; ritualUiAtStart = true;
                    ritualUiPos = new Vector2(hpos.X, hpos.Y + hh2 + 4f);
                    FlushHover();
                    return;
                }
            }
            else
            {
                RefreshRitualPlan(seed, depth, tip, selected);
                plan = ritualPlan;
            }

            if (plan == null || plan.Count == 0) return;
            ritualShownPlan = plan;
            for (int i = 0; i < plan.Count; i++) ritualPlanSteps[plan[i]] = i;

            int cap = RitualMaxLine();
            string head = atStart
                ? (hovered.HasValue ? $"Rite plan from {PlanLabel(plan[0])}" : $"Best start: {PlanLabel(plan[0])}   {ritualStartSearchNote}")
                : $"Rite plan   {plan.Count} of {Math.Max(0, cap - depth)} left";
            var route = new List<(string text, System.Drawing.Color color)> { ($"{head}   (line {depth}/{cap})", tint) };

            float total = 0f, totalWeight = 0f;
            var taken = System.Drawing.Color.FromArgb(120, 170, 170, 170);
            var walk = new List<Vector2i>();
            Vector2i? at = null;
            for (int k = 0; k < selected.Count; k++)
            {
                var chosen = new List<RitualModDef>();
                if (at.HasValue)
                {
                    var cand = RitualCandidatesMemo(at.Value, walk);
                    int idx = cand.FindIndex(v => SameCoord(v, selected[k]));
                    if (idx >= 0) chosen = ForetellRoll(k, idx);
                }
                total += ForetellValueOf(chosen);
                totalWeight += ForetellWeightOf(chosen);
                route.Add(($"{k + 1}. {PlanLabel(selected[k])} (taken)", taken));
                foreach (var pk in chosen)
                    route.Add(("     " + ForetellText(pk), ColorUtils.WithAlphaOf(ForetellColor(pk), taken)));
                walk.Add(selected[k]);
                at = selected[k];
            }
            for (int step = 0; step < plan.Count; step++)
            {
                var picks = new List<RitualModDef>();
                if (at.HasValue)
                {
                    var cand = RitualCandidatesMemo(at.Value, walk);
                    int idx = cand.FindIndex(v => SameCoord(v, plan[step]));
                    if (Settings.Features.DebugRitualRolls)
                        LogMessage($"RitePlan step={step} d={depth + step} tip=({at.Value.X},{at.Value.Y}) pick=({plan[step].X},{plan[step].Y}) idx={idx} cand=[{string.Join(" ", cand.Select(c => $"({c.X},{c.Y})"))}]");
                    if (idx >= 0) picks = ForetellRoll(depth + step, idx);
                }
                total += ForetellValueOf(picks);
                totalWeight += ForetellWeightOf(picks);

                float stepWeight = ForetellWeightOf(picks);
                route.Add(picks.Count == 0
                    ? ($"{depth + step + 1}. {PlanLabel(plan[step])}", sub)
                    : ($"{depth + step + 1}. {PlanLabel(plan[step])} ({stepWeight:0.#})", sub));
                foreach (var pk in picks) route.Add(("     " + ForetellText(pk), ForetellColor(pk)));
                if (picks.Count == 0) route.Add(("     -", sub));

                if (step > 0 && RitualNodeRect(plan[step], out var prect))
                {
                    var stamp = new List<(string, System.Drawing.Color)>();
                    for (int k = 0; k < picks.Count; k++)
                        stamp.Add((k == 0 ? $"{depth + step + 1}. " + ForetellText(picks[k]) : "    " + ForetellText(picks[k]), ForetellColor(picks[k])));
                    if (stamp.Count > 0) RitualNodePanel(plan[step], prect, screen, stamp);
                }

                walk.Add(plan[step]);
                at = plan[step];
            }
            if (!foretellRollOk && foretellRollFailed)
                route.Add(("ritual mod data not loaded - open the atlas once", sub));
            route.Add(($"total value {total:0.##} {foretellPriceUnit}   weight {totalWeight:0.#}", tint));

            FlushHover();

            const float pad = 6f;
            var (rw, rh, rl) = MeasurePanel(route, pad);
            var rpos = RitualPanelPos();
            RegisterPanel(rpos, rw, rh, pad, rl, route, RitualPanelBg);
            ritualPanelSize = new Vector2(rw, rh);
            ritualUiActive = true; ritualUiAtStart = atStart;
            ritualUiPos = new Vector2(rpos.X, rpos.Y + rh + 4f);
        }
        catch (Exception e) { LogError($"LayoutRitualForetellings failed: {e.Message}"); }
    }

    #endregion

    #region Ritual Plan Highlight

    private void DrawRitualPlanHighlight()
    {
        if (ritualPlanSteps.Count == 0) return;

        double secs = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        float pulse = 0.5f + 0.5f * MathF.Sin((float)(secs * 3.0));

        Color next = Color.FromArgb(255, 255, 152, 105);
        Color later = Color.FromArgb(150, 255, 152, 105);

        var cam = AtlasPanel?.Camera;
        float spacing = cam == null ? 0f : NodeWorldSpacing();
        float radius = spacing * 0.42f;

        foreach (var (node, rect) in nodePositions) {
            if (!ritualPlanSteps.TryGetValue(node.Coordinates, out int step) || Blocked(rect)) continue;

            bool isNext = step == 0;
            Color c = isNext ? next : later;
            float thick = isNext ? 4f : 2f;

            var d3d = radius > 0f ? node.MapNode?.Description3D : null;
            if (d3d != null) {
                Ring(d3d.Position, radius, c, thick);
                if (isNext) Ring(d3d.Position, radius * (1.15f + pulse * 0.55f),
                    Color.FromArgb((int)(next.A * (1f - pulse * 0.8f)), next.R, next.G, next.B), 3f);
            } else {
                float baseR = MathF.Max(rect.Width, rect.Height);
                Graphics.DrawCircle(rect.Center, baseR * 0.7f, c, thick, 32);
            }
        }

        void Ring(Vector3 origin, float r, Color c, float thickness)
        {
            Vector2 prev = default;
            for (int i = 0; i <= SearchRingSegments; i++) {
                float a = i * MathF.Tau / SearchRingSegments;
                var p = cam.WorldToScreen(new Vector3(origin.X + MathF.Cos(a) * r, origin.Y + MathF.Sin(a) * r, origin.Z));
                if (i > 0) Graphics.DrawLine(prev, p, thickness, c);
                prev = p;
            }
        }
    }

    #endregion

}
