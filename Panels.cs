
using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using ExileCore2.PoEMemory;
using ImGuiNET;
using ExileImGui2;
using ExileMaps.Classes;

namespace ExileMaps;

public partial class ExileMapsCore
{

    #region Grouped Panel

    private void DrawGroupedPanel()
    {
        if (navItems == null) return;

        try {
            ImGui.SetNextWindowSizeConstraints(new Vector2(460, 320), new Vector2(float.MaxValue, float.MaxValue));
            ImGui.SetNextWindowSize(new Vector2(920, 640), ImGuiCond.FirstUseEver);
            ImGui.SetNextWindowBgAlpha(0.9f);

            if (ImGui.Begin("ExileMaps###exilemapspanel", ref panelOpen, ImGuiWindowFlags.NoCollapse))
                ExileImGui2.Nav.Rail("sections", navItems, navState, collapsedWidth: 64f, expandedWidth: 190f, iconSize: 40f);
            ImGui.End();
        } catch (Exception e) {
            LogError("Error drawing grouped panel: " + e.Message);
        }
    }

    private void OpenPanelSection(string key)
    {
        panelOpen = true;
        navState.Active = key;
    }

    private void TogglePanelSection(string key)
    {
        if (panelOpen && navState.Active == key) panelOpen = false;
        else OpenPanelSection(key);
    }

    #endregion

    #region Atlas Button

    private const string SearchBoxTexture = "AtlasSearchBg.dds";

    private Element cachedSearchBox;

    private Element AtlasSearchBox()
    {
        try {
            if (cachedSearchBox is { IsValid: true }) return cachedSearchBox;
            cachedSearchBox = null;

            var kids = UI?.WorldMap?.Children;
            if (kids == null) return null;
            foreach (var c in kids)
                if (TexturePath(c.TextureNameRaw)?.EndsWith(SearchBoxTexture, StringComparison.OrdinalIgnoreCase) == true) {
                    cachedSearchBox = c;
                    break;
                }
            return cachedSearchBox;
        } catch (Exception e) {
            LogError("Error resolving atlas search box: " + e.Message);
            return null;
        }
    }

    private void DrawExileMapsButton()
    {
        if (!Settings.Features.ShowAtlasButton) return;

        try {
            var size = ImGui.CalcTextSize("ExileMaps") + new Vector2(14f, 8f) * 2f;
            var pos = Settings.Features.AtlasButtonPos;

            if (pos == Vector2.Zero) {
                var box = AtlasSearchBox();
                if (box == null) return;
                var r = box.GetClientRect();
                pos = new Vector2(r.Left - size.X - 8f, r.Top + (r.Height - size.Y) / 2f);
            }

            if (Floating.Button("exilemaps", "ExileMaps", ref pos, size))
                TogglePanelSection(navState.Active ?? "wp");

            Settings.Features.AtlasButtonPos = pos;
        } catch (Exception e) {
            LogError("Error drawing atlas button: " + e.Message);
        }
    }

    #endregion

    #region Debug Panels

    private Node quickEditNode;
    private bool quickEditOpen;

    private void OpenQuickEditForCurrentArea()
    {
        try {
            string areaId = GameController?.IngameState?.Data?.CurrentArea?.Id;
            LogMessage($"QuickEdit(in-map): CurrentArea.Area.Id = '{areaId ?? "<null>"}'");
            if (string.IsNullOrWhiteSpace(areaId)) { LogMessage("QuickEdit(in-map): area id null/empty, aborting."); return; }

            MapInfo map = ResolveMapForId(areaId.Trim());
            if (map == null) {
                LogMessage($"QuickEdit(in-map): '{areaId.Trim()}' not found in map dictionary ({Settings.GameData.Maps.Count} maps). Failing silently.");
                return;
            }

            LogMessage($"QuickEdit(in-map): resolved map '{map.Name}', opening panel.");
            quickEditNode = new Node { Name = map.Name, MapType = map };
            quickEditOpen = true;
        } catch (Exception e) {
            LogError("OpenQuickEditForCurrentArea: " + e.Message + "\n" + e.StackTrace);
        }
    }

    private MapInfo ResolveMapForId(string fullId)
    {
        string shortId = fullId.Replace("_NoBoss", "");
        if (Settings.GameData.Maps.TryGetValue(shortId, out MapInfo m)) return m;
        EnsureMapIdIndex();
        return mapIdIndex.TryGetValue(fullId, out MapInfo byId) ? byId : null;
    }

    private WeightOpts WeightSliderLook => new()
    {
        Min = minMapWeight, Max = maxMapWeight, Decimals = 1,
        Scale = WeightRamp(),
        Rail = true,
    };

    private readonly TextStyle _quickEditStyleScratch = new();

    private void DrawQuickEditPanel() {
        try {
            var map = quickEditNode?.MapType;
            if (quickEditNode == null || map == null || map.ShortestId == null) { quickEditOpen = false; quickEditNode = null; return; }

            Vector2 pos;
            try { pos = quickEditNode.MapNode.Element.GetClientRect().Center + new Vector2(30, 0); }
            catch (Exception e) { pos = screenCenter; DebugSwallow("waypoint position read", e); }
            ImGui.SetNextWindowPos(pos, ImGuiCond.Appearing);
            ImGui.SetNextWindowSize(new Vector2(360, 0), ImGuiCond.Appearing);
            ImGui.SetNextWindowBgAlpha(0.93f);

            if (ImGui.Begin($"Quick Edit###quickedit", ref quickEditOpen, ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.AlwaysAutoResize)) {
                ImGui.TextDisabled($"{quickEditNode.Name}  ({map.Name})");
                ImGui.Separator();

                var tune = Settings.TuneMap(map.ShortestId);

                bool highlight = tune.Highlight;
                if (ImGui.Checkbox("Draw##qe", ref highlight)) tune.Highlight = highlight;
                ImGui.SameLine();
                bool special = tune.Special;
                if (ImGui.Checkbox("Special##qe", ref special)) { tune.Special = special; RequestSpecialMapsRefresh(); }
                Controls.Tip("Force this map to count as special, overriding the heuristic.");
                ImGui.SameLine();
                bool fav = tune.Favorite;
                if (ImGui.Checkbox("Favorite##qe", ref fav)) tune.Favorite = fav;

                if (Weight.Slider("Weight", () => tune.Weight, v => tune.Weight = v, WeightSliderLook, "qe_w"))
                    MarkWeightsDirty();

                var mapOverrides = Settings.Labels.Maps;
                bool hasOverride = mapOverrides.ContainsKey(map.ShortestId);
                bool wantOverride = hasOverride;
                if (ImGui.Checkbox("Override##qe_ov", ref wantOverride)) {
                    if (wantOverride) mapOverrides[map.ShortestId] = new LabelStyleOverride();
                    else mapOverrides.Remove(map.ShortestId);
                }
                Controls.Tip("Give this one map its own label style and icon.");

                if (mapOverrides.TryGetValue(map.ShortestId, out var ov)) {
                    bool iconOn = ov.IconEnabled;
                    if (ImGui.Checkbox("##qe_icon_on", ref iconOn)) ov.IconEnabled = iconOn;
                    Controls.Tip("Draw a sprite for this map.");
                    ImGui.SameLine();
                    DrawIconPickTinted("qe_icon", "Icon", () => ov.Icon, v => ov.Icon = v,
                        () => ov.IconTint, v => ov.IconTint = v, ov.IconEnabled);

                    DrawIconPickTinted("qe_mapicon", "Map Icon", () => ov.MapIcon, v => ov.MapIcon = v,
                        () => ov.MapIconTint, v => ov.MapIconTint = v, ov.OverrideMapIconTint);
                    Controls.Tip("Node sprite for this map. Circle means unset.");
                    ImGui.SameLine();
                    bool tintOn = ov.OverrideMapIconTint;
                    if (ImGui.Checkbox("Tint##qe_maptint", ref tintOn)) ov.OverrideMapIconTint = tintOn;
                    Controls.Tip("Use this colour instead of the node colour mode.");

                    TextStyle.EditOverride("Label Style", ov.Text, Settings.Labels.Base.Text,
                        quickEditNode.Name, "qe_ls", 150f, _quickEditStyleScratch);
                    Controls.Tip("Applies to this map only.");
                } else if (tune.Special) {
                    TextStyle.EditOverride("Special Style", Settings.Labels.Special.Text,
                        Settings.Labels.Base.Text, quickEditNode.Name, "qe_ls", 150f,
                        _quickEditStyleScratch);
                    Controls.Tip("The Special Maps layer, shared by every special map.");
                }

                if (quickEditNode.Content.Count > 0) {
                    ImGui.Separator();
                    ImGui.Text("Content");
                    foreach (var (cname, content) in quickEditNode.Content) {
                        ImGui.PushID($"qe_c_{cname}");
                        var ctune = Settings.TuneContent(content.Id ?? cname);
                        bool cfav = ctune.Favorite;
                        if (ImGui.Checkbox("##cfav", ref cfav)) ctune.Favorite = cfav;
                        Controls.Tip("Favorite this content type.");
                        ImGui.SameLine();
                        if (Weight.Slider(content.Name, () => ctune.Weight, v => ctune.Weight = v,
                                WeightSliderLook, "cw"))
                            MarkWeightsDirty();
                        ImGui.PopID();
                    }
                }

                ImGui.Separator();
                if (ImGui.Button("Close##qe")) quickEditOpen = false;
            }
            ImGui.End();

            if (!quickEditOpen) quickEditNode = null;
        } catch (Exception e) {
            LogError("Error drawing quick edit panel: " + e.Message);
            quickEditOpen = false;
            quickEditNode = null;
        }
    }

    private Node debugNode;
    private bool debugNodeOpen;

    private void HandleDebugMode()
    {
        try {
            var node = GetClosestNodeToCursor();
            if (node == null) return;

            var rect = GetNodeRect(node);
            if (rect.Width <= 0) return;

            float margin = rect.Width * 0.35f;
            Graphics.DrawCircle(rect.Center, rect.Width * 0.6f, Color.FromArgb(255, 90, 180, 255), 3f, 32);

            var flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove
                      | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoBackground
                      | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing;

            Vector2 winPos = new(rect.Left - margin, rect.Top - margin);
            Vector2 winSize = new(rect.Width + margin * 2f, rect.Height + margin * 2f);
            ImGui.SetNextWindowPos(winPos, ImGuiCond.Always);
            ImGui.SetNextWindowSize(winSize, ImGuiCond.Always);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
            if (ImGui.Begin("##debugmodecapture", flags)) {
                ImGui.InvisibleButton("##debugmodenode", winSize);
                if (ImGui.IsItemHovered()) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                if (ImGui.IsItemClicked(ImGuiMouseButton.Left)) {
                    debugNode = node;
                    debugNodeOpen = true;
                }
            }
            ImGui.End();
            ImGui.PopStyleVar();
        }
        catch (Exception e) { DebugSwallow("HandleDebugMode", e); }
    }

    private void DrawNodeDebugPanel() {
        try {
            if (debugNode == null) { debugNodeOpen = false; return; }
            var node = debugNode;
            var el = node.MapNode?.Element;

            Vector2 pos;
            try { pos = node.MapNode.Element.GetClientRect().Center + new Vector2(30, 0); }
            catch (Exception e) { pos = screenCenter; DebugSwallow("waypoint position read", e); }
            ImGui.SetNextWindowPos(pos, ImGuiCond.Appearing);
            ImGui.SetNextWindowSize(new Vector2(420, 620), ImGuiCond.Appearing);
            ImGui.SetNextWindowBgAlpha(0.93f);

            if (ImGui.Begin("Node Debug###nodedebug", ref debugNodeOpen, ImGuiWindowFlags.NoCollapse)) {
                ImGui.TextUnformatted(node.DebugText());

                string parentAddr = $"{node.ParentAddress:X}";
                if (ImGui.SmallButton($"Copy Parent Address##nd")) ImGui.SetClipboardText(parentAddr);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip($"Copy {parentAddr} to clipboard");
                ImGui.SameLine();
                if (ImGui.SmallButton("Save dump##nd")) nodeDumpResult = DumpNodeDebug(node);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Write everything known about this node (passive, stats, tooltip, properties) to a text file.");
                if (!string.IsNullOrEmpty(nodeDumpResult)) ImGui.TextDisabled(nodeDumpResult);

                ImGui.Separator();

                var status = new List<bool>();
                void Add(Func<bool> get) { try { status.Add(get()); } catch { status.Add(false); } }
                Add(() => el.CanTraverse);
                Add(() => el.IsActive);
                Add(() => el.IsCompleted);
                Add(() => el.IsSaturated);
                Add(() => el.IsScrollable);
                Add(() => el.IsUnlocked);
                Add(() => el.IsValid);
                Add(() => el.IsVisible);
                Add(() => el.IsVisibleLocal);
                Add(() => el.IsVisited);
                Add(() => el.HasShinyHighlight);
                ImGui.Text($"Status: {string.Concat(status.Select(b => b ? "1" : "0"))}");

                string bits = "";
                try { bits = string.Concat(el.Flags.Select(b => b ? "1" : "0")); } catch { }
                ImGui.Text($"Flags: {bits}");

                string passiveId = null;
                try { passiveId = el?.AtlasEntry?.PassiveSkill?.Id; } catch { }
                ImGui.Text($"AtlasEntry.PassiveSkill: {(passiveId != null ? "1" : "0")}");
                ImGui.Text($"  PassiveSkill.Id: {passiveId ?? "(none)"}");
                ImGui.Text($"  AtlasPointType: {(string.IsNullOrEmpty(node.AtlasPointType) ? "(generic)" : node.AtlasPointType)}");

                string biomeId = "";
                try { biomeId = node.MapNode.Element.Biome?.Id ?? ""; } catch { }
                ImGui.Text($"Biome.Id: {biomeId}");

                ImGui.Separator();
                ImGui.Text("Content:");
                if (node.Content.Count == 0)
                    ImGui.TextDisabled("  (none)");
                else
                    foreach (var (_, c) in node.Content)
                        ImGui.TextUnformatted($"  {c.Name}{(string.IsNullOrEmpty(c.AtlasIcon) ? "" : "  [game icon]")}");

                ImGui.Text("Atlas modifiers:");
                if (node.AtlasMods.Count == 0)
                    ImGui.TextDisabled("  (none)");
                else
                    foreach (var m in node.AtlasMods)
                        ImGui.TextUnformatted($"  {m.Text}   [{m.Key} = {m.Value}]");

                ImGui.Text("Special modifiers:");
                if (node.SpecialModifiers.Count == 0)
                    ImGui.TextDisabled("  (none)");
                else
                    foreach (var m in node.SpecialModifiers)
                        ImGui.TextUnformatted($"  {m}");

                ImGui.Text("Biomes:");
                var biomeNames = node.Biomes.Where(x => x.Value != null).Select(x => x.Value.Name).ToList();
                if (biomeNames.Count == 0)
                    ImGui.TextDisabled("  (none)");
                else
                    foreach (var b in biomeNames)
                        ImGui.TextUnformatted($"  {b}");

                ImGui.Separator();
                if (ImGui.CollapsingHeader("Raw##nd")) {
                    ImGui.TextDisabled("Right click a value to copy it.");
                    DebugTree("Node", node, 0);
                    DebugTree("MapNode", node.MapNode, 0);
                    DebugTree("Element", el, 0);
                }

                ImGui.Separator();
                if (ImGui.Button("Close##nd")) debugNodeOpen = false;
            }
            ImGui.End();

            if (!debugNodeOpen) debugNode = null;
        } catch (Exception e) {
            LogError("Error drawing node debug panel: " + e.Message);
            debugNodeOpen = false;
            debugNode = null;
        }
    }

    private string nodeDumpResult = "";

    private static void DumpProps(System.Text.StringBuilder sb, string title, object obj)
    {
        sb.AppendLine($"--- {title} ---");
        if (obj == null) { sb.AppendLine("(null)"); return; }
        foreach (var p in obj.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)) {
            if (p.GetIndexParameters().Length > 0) continue;
            try {
                var v = p.GetValue(obj);
                if (v == null) { sb.AppendLine($"{p.Name} = null"); continue; }
                var t = v.GetType();
                if (DebugIsLeaf(t)) sb.AppendLine($"{p.Name} = {DebugLeafText(p.Name, v)}");
                else if (v is IEnumerable en && v is not string) {
                    var items = new List<string>();
                    foreach (var o in en) { items.Add(o?.ToString() ?? "null"); if (items.Count >= 30) break; }
                    sb.AppendLine($"{p.Name} = [{string.Join(" | ", items)}]");
                }
                else sb.AppendLine($"{p.Name} = ({t.Name}) {v}");
            } catch { }
        }
    }

    private string DumpNodeDebug(Node node)
    {
        try {
            var sb = new System.Text.StringBuilder();
            var el = node.MapNode?.Element;
            sb.AppendLine(node.ToString());
            sb.AppendLine(node.DebugText());
            sb.AppendLine($"GivesAtlasPoint={node.GivesAtlasPoint} HasAtlasQuest={node.HasAtlasQuest} AtlasPointType={node.AtlasPointType}");
            sb.AppendLine($"AtlasMods: {string.Join("; ", node.AtlasMods.Select(m => $"{m.Text} [{m.Key}={m.Value}]"))}");
            sb.AppendLine($"SpecialModifiers: {string.Join("; ", node.SpecialModifiers)}");
            sb.AppendLine($"ModifierDetails: {string.Join("; ", node.ModifierDetails)}");
            if (Settings.Progress.Learned.TryGetValue(node.Name ?? "", out var ln))
                sb.AppendLine($"Learned: points={ln.Points} tier={ln.Tier} prereq={ln.Prereq}");

            DumpProps(sb, "Element", el);
            object entry = null, passive = null;
            try { entry = el?.AtlasEntry; } catch { }
            try { passive = el?.AtlasEntry?.PassiveSkill; } catch { }
            DumpProps(sb, "AtlasEntry", entry);
            DumpProps(sb, "PassiveSkill", passive);
            try {
                if (passive is ExileCore2.PoEMemory.FilesInMemory.PassiveSkill ps) {
                    sb.AppendLine("PassiveSkill.Stats:");
                    foreach (var (stat, val) in ps.Stats) sb.AppendLine($"  {stat?.Key ?? stat?.ToString()} = {val}");
                }
            } catch { }
            try { DumpProps(sb, "AtlasEntry.MapContent", (entry as dynamic)?.MapContent); } catch { }
            try { DumpProps(sb, "Map", el?.Map); } catch { }
            try { DumpProps(sb, "Area", el?.Area); } catch { }
            try { DumpProps(sb, "HideoutReward", el?.HideoutReward); } catch { }

            if (!string.IsNullOrEmpty(progressLastTipNode) && string.Equals(progressLastTipNode, node.Name, StringComparison.OrdinalIgnoreCase)) {
                sb.AppendLine("--- Last hovered tooltip text ---");
                foreach (var l in progressLastTip) sb.AppendLine(l);
            } else sb.AppendLine("(hover this node first so its tooltip is captured, then Save dump again)");

            string dir = Path.Combine(DirectoryFullName, "debug");
            Directory.CreateDirectory(dir);
            string safe = string.Concat((node.Name ?? "node").Select(c => char.IsLetterOrDigit(c) ? c : '_'));
            string file = Path.Combine(dir, $"node_{safe}_{node.Coordinates.X}_{node.Coordinates.Y}.txt");
            File.WriteAllText(file, sb.ToString());
            ImGui.SetClipboardText(file);
            LogMessage("Node dump saved: " + file);
            return "Saved (path copied): " + file;
        } catch (Exception e) {
            LogError("DumpNodeDebug: " + e.Message);
            return "Dump failed: " + e.Message;
        }
    }

    private const int DebugTreeMaxDepth = 4;
    private const int DebugTreeMaxItems = 50;

    private static bool DebugIsLeaf(Type t) =>
        t.IsPrimitive || t.IsEnum || t == typeof(string) || t == typeof(decimal) || t == typeof(IntPtr)
        || (t.IsValueType && t.GetMethod("ToString", Type.EmptyTypes)?.DeclaringType == t);

    private static string DebugLeafText(string label, object v)
    {
        if (v is IntPtr p) return $"0x{p.ToInt64():X}";
        if (label.IndexOf("Address", StringComparison.OrdinalIgnoreCase) >= 0) {
            if (v is long l) return $"0x{l:X}";
            if (v is ulong u) return $"0x{u:X}";
        }
        return v.ToString();
    }

    private static void DebugTree(string label, object value, int depth)
    {
        if (value == null) { ImGui.TextDisabled($"{label}: (null)"); return; }

        var type = value.GetType();

        if (DebugIsLeaf(type)) {
            string text;
            try { text = DebugLeafText(label, value); }
            catch (Exception e) { ImGui.TextDisabled($"{label}: <{e.Message}>"); return; }
            ImGui.TextUnformatted($"{label}: {text}");
            if (ImGui.IsItemClicked(ImGuiMouseButton.Right)) ImGui.SetClipboardText(text);
            return;
        }

        if (depth >= DebugTreeMaxDepth) { ImGui.TextDisabled($"{label}: {type.Name}"); return; }
        if (!ImGui.TreeNode($"{label}  ({type.Name})##{label}")) return;

        try {
            if (value is IEnumerable items) {
                int i = 0;
                foreach (var item in items) {
                    if (i >= DebugTreeMaxItems) { ImGui.TextDisabled($"... more than {DebugTreeMaxItems}"); break; }
                    DebugTree($"[{i++}]", item, depth + 1);
                }
                if (i == 0) ImGui.TextDisabled("(empty)");
            } else {
                foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance)) {
                    if (prop.GetIndexParameters().Length > 0) continue;
                    object v;
                    try { v = prop.GetValue(value); }
                    catch (Exception e) {
                        ImGui.TextDisabled($"{prop.Name}: <{(e.InnerException ?? e).Message}>");
                        continue;
                    }
                    DebugTree(prop.Name, v, depth + 1);
                }
            }
        } catch (Exception e) {
            ImGui.TextDisabled($"<{(e.InnerException ?? e).Message}>");
        }

        ImGui.TreePop();
    }

    private void DrawPerfMonitorOverlay()
    {
        if (!Settings.Features.ShowPerfMonitor) return;

        var flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove
                  | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoSavedSettings
                  | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.AlwaysAutoResize;

        ImGui.SetNextWindowPos(new Vector2(10, 10), ImGuiCond.Always);
        ImGui.SetNextWindowBgAlpha(0.75f);

        if (!ImGui.Begin("##perfmon", flags)) { ImGui.End(); return; }

        ImGui.TextColored(new Vector4(0.8f, 0.8f, 1f, 1f), "Perf Monitor (60f avg)");
        ImGui.Separator();

        foreach (var (key, ms) in PerfMonitor.Snapshot())
        {
            Vector4 col = ms < 1.0  ? new Vector4(0.4f, 1f, 0.4f, 1f)
                        : ms < 5.0  ? new Vector4(1f, 0.85f, 0.2f, 1f)
                                    : new Vector4(1f, 0.3f, 0.3f, 1f);
            ImGui.TextColored(col, $"{key,-28} {ms,6:F2} ms");
        }

        ImGui.End();
    }

    #endregion

    #region Atlas Overview

    private (int ver, int wver, int n) cachedAtlasStatsSig = (-1, -1, -1);

    private AtlasStats ComputeAtlasStats()
    {
        int n = Settings.AtlasOverview.ReachableSteps;
        var sig = (mapCacheVersion, weightsRecalcVersion, n);
        if (cachedAtlasStats.HasValue && cachedAtlasStatsSig.Equals(sig))
            return cachedAtlasStats.Value;

        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        var stepCounts = ComputeStepCounts();
        int Steps(Node node) => stepCounts.TryGetValue(node.Coordinates, out var s) ? s : int.MaxValue;

        var stats = new AtlasStats { ContentCounts = new Dictionary<string, (int, Color)>() };

        lock (mapCacheLock)
        {
            foreach (var node in mapCache.Values)
            {
                if (node.IsVisited) stats.MapsRun++;
                if (node.IsCompleted) stats.MapsCompleted++;
                if (node.GivesAtlasPoint) stats.AtlasPointsTotal++;

                if (node.IsDone) continue;
                if (Steps(node) > n) continue;

                stats.ReachableMaps++;
                if (node.GivesAtlasPoint) stats.AtlasPointsReachable++;
                if (node.HasAtlasQuest) stats.AtlasQuestsReachable++;

                foreach (var (_, content) in node.Content)
                {
                    var key = content.Name ?? "";
                    if (key.Length == 0) continue;
                    if (stats.ContentCounts.TryGetValue(key, out var cur))
                        stats.ContentCounts[key] = (cur.count + 1, cur.color);
                    else
                        stats.ContentCounts[key] = (1, ContentDefaultColor(content.Id));
                }

                if (node.Recruit != null)
                {
                    if (stats.ContentCounts.TryGetValue(node.Recruit, out var cur))
                        stats.ContentCounts[node.Recruit] = (cur.count + 1, cur.color);
                    else
                        stats.ContentCounts[node.Recruit] = (1, ContentDefaultColor("Conquerors_Endgame_Recruit"));
                }

                foreach (var mod in node.SpecialModifiers)
                {
                    if (string.IsNullOrEmpty(mod)) continue;
                    if (stats.ContentCounts.TryGetValue(mod, out var cur))
                        stats.ContentCounts[mod] = (cur.count + 1, cur.color);
                    else
                        stats.ContentCounts[mod] = (1, ModifierTallyColor);
                }
            }
        }

        cachedAtlasStats = stats;
        cachedAtlasStatsSig = sig;
        PerfMonitor.Record("Memo.AtlasStats", System.Diagnostics.Stopwatch.GetTimestamp() - t0);
        return stats;
    }

    private void DrawAtlasOverviewBody()
    {
        try
        {
            {

                int n = Settings.AtlasOverview.ReachableSteps;
                ImGui.SetNextItemWidth(160);
                if (ImGui.SliderInt("Reachable within (steps)", ref n, 1, 50))
                    Settings.AtlasOverview.ReachableSteps = n;

                var s = ComputeAtlasStats();
                if (s.ReachableMaps == 0)
                {
                    ImGui.TextDisabled("No reachable maps in range (open the Atlas / widen the step window).");
                }
                else if (ImGui.BeginTable("atlas_overview_content", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingFixedFit))
                {
                    ImGui.TableSetupColumn("##swatch", ImGuiTableColumnFlags.WidthFixed, 18);
                    ImGui.TableSetupColumn("Content", ImGuiTableColumnFlags.WidthStretch, 200);
                    ImGui.TableSetupColumn("Count", ImGuiTableColumnFlags.WidthFixed, 50);
                    foreach (var kv in s.ContentCounts.OrderByDescending(x => x.Value.count))
                    {
                        ImGui.TableNextRow();
                        ImGui.TableNextColumn();
                        var c = kv.Value.color;
                        ImGui.ColorButton($"##c_{kv.Key}", new Vector4(c.R / 255f, c.G / 255f, c.B / 255f, 1f),
                            ImGuiColorEditFlags.NoTooltip | ImGuiColorEditFlags.NoInputs, new Vector2(14, 14));
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(kv.Key);
                        ImGui.TableNextColumn();
                        ImGui.Text(kv.Value.count.ToString());
                    }
                    ImGui.EndTable();
                }

                ImGui.Separator();
                ImGui.Text($"Atlas points: {s.AtlasPointsReachable}");
                ImGui.Text($"Atlas quests: {s.AtlasQuestsReachable}");
                ImGui.Text($"Reachable maps: {s.ReachableMaps}");

                var visibleTours = Settings.Tours.Tours.Values
                    .Where(t => Settings.Tours.ShowTours && t.Show && t.Stops.Count > 0).ToList();
                if (visibleTours.Count > 0)
                {
                    ImGui.Separator();
                    ImGui.Text("Visible tours:");
                    foreach (var t in visibleTours)
                    {
                        var c = t.Color;
                        ImGui.ColorButton($"##tc_{t.Id}", new Vector4(c.R / 255f, c.G / 255f, c.B / 255f, 1f),
                            ImGuiColorEditFlags.NoTooltip | ImGuiColorEditFlags.NoInputs, new Vector2(14, 14));
                        ImGui.SameLine();
                        ImGui.TextUnformatted($"{t.Name}  ({t.Stops.Count} stops)");
                        if (t.Skipped.Count > 0)
                            ImGui.TextDisabled($"   skipped: {string.Join(", ", t.Skipped)}");
                    }
                }

            }
        }
        catch (Exception e)
        {
            LogError("Error drawing atlas overview panel: " + e.Message);
        }
    }

    #endregion

}
