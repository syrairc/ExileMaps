using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Numerics;
using Newtonsoft.Json;
using GameOffsets2.Native;
using RectangleF = ExileCore2.Shared.RectangleF;
using ExileMaps.Classes;

namespace ExileMaps;

public partial class ExileMapsCore
{
    #region Expedition Data

    private class RumorDef { public string content { get; set; } public string description { get; set; } public float defaultWeight { get; set; } }

    public void UpdateRumorData()
    {
        try
        {
            var path = Path.Combine(DirectoryFullName, "json", "rumors.json");
            if (!File.Exists(path)) { LogError($"rumors.json missing: {path}"); return; }

            var defs = JsonConvert.DeserializeObject<Dictionary<string, RumorDef>>(File.ReadAllText(path));
            if (defs == null) return;

            foreach (var (text, def) in defs)
                Settings.GameData.Rumors[text] = new RumorInfo
                {
                    Text = text, Content = def.content, Description = def.description
                };
        }
        catch (Exception e) { LogError($"UpdateRumorData failed: {e.Message}"); }
    }

    private void SnapshotExpeditions()
    {
        var built = new List<Classes.Expedition>();
        var byRegion = new Dictionary<(Vector2i, string), Classes.Expedition>();
        try
        {
            var buttons = AtlasPanel?.Buttons;
            if (buttons != null)
            {
                foreach (var b in buttons)
                {
                    var kind = b?.ButtonType?.Id;
                    if (kind != ExpeditionKind && kind != RitualKind) continue;

                    var region = b.RegionCoordinate;
                    if (!byRegion.TryGetValue((region, kind), out var exp))
                    {
                        exp = new Classes.Expedition { Kind = kind, RegionCoord = region, SpawnCoord = b.Coordinate };
                        var nodes = b.RegionNodes;
                        if (nodes != null)
                            foreach (var n in nodes)
                                exp.MapCoords.Add(n.Coordinate);
                        if (kind == ExpeditionKind)
                        {
                            var rumors = b.Rumors;
                            if (rumors != null)
                                foreach (var (k, v) in rumors)
                                    exp.Rumors[k] = v;
                        }
                        byRegion[(region, kind)] = exp;
                        built.Add(exp);
                    }

                    exp.ButtonCoords.Add(b.Coordinate);

                    if (b.IsVisible)
                        exp.SpawnCoord = b.Coordinate;
                }
            }
        }
        catch (Exception e) { LogError($"SnapshotExpeditions failed: {e.Message}"); }

        built = built.OrderBy(x => x.Kind).ThenBy(x => x.RegionCoord.X).ThenBy(x => x.RegionCoord.Y).ToList();
        for (int i = 0; i < built.Count; i++) built[i].Id = i + 1;

        lock (mapCacheLock)
            expeditions = built;
    }

    private bool ExpeditionsLoaded()
    {
        lock (mapCacheLock)
        {
            foreach (var e in expeditions)
                if (e.Kind == ExpeditionKind) return true;
            return false;
        }
    }

    private float ExpeditionScore(Classes.Expedition e)
    {
        float score = 0f;
        foreach (var (text, count) in e.Rumors)
            score += Settings.RumorWeight(text) * count;
        return score;
    }

    private string ExpeditionLabel(Classes.Expedition e)
    {
        string best = null; float bestW = float.NegativeInfinity;
        foreach (var (text, _) in e.Rumors)
        {
            float w = Settings.RumorWeight(text);
            if (w > bestW && Settings.GameData.Rumors.TryGetValue(text, out var info))
            { bestW = w; best = info.Content; }
        }
        best ??= $"Region {e.RegionCoord.X},{e.RegionCoord.Y}";
        return $"{best}  ({e.MapCoords.Count} maps)";
    }

    private bool ExpeditionMatchesSearch(Classes.Expedition e, string text)
    {
        if (string.IsNullOrEmpty(text)) return true;
        foreach (var (rumorText, _) in e.Rumors)
        {
            if (rumorText.Contains(text, StringComparison.OrdinalIgnoreCase)) return true;
            if (Settings.GameData.Rumors.TryGetValue(rumorText, out var info)
                && (info.Content?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false)) return true;
        }
        return false;
    }

    #endregion

    #region Expedition Markers

    private void DrawExpeditionHoverRings()
    {
        if (frameHoverExpeditionMaps.Count == 0) return;
        foreach (var (node, rect) in nodePositions)
        {
            if (!frameHoverExpeditionMaps.Contains(node.Coordinates) || Blocked(rect)) continue;
            float radius = MathF.Max(rect.Width, rect.Height) * 0.62f;
            Graphics.DrawCircle(rect.Center, radius, frameHoverExpeditionTint, 3f, 24);
        }
    }

    private void DrawExpeditionHighlight()
    {
        if (highlightedExpeditionCoords.Count == 0) return;
        Color color = Settings.Expeditions.HighlightColor;
        foreach (var (node, rect) in nodePositions)
        {
            if (!highlightedExpeditionCoords.Contains(node.Coordinates) || Blocked(rect)) continue;
            var center = rect.Center;
            float radius = MathF.Max(rect.Width, rect.Height) * 0.62f;
            Graphics.DrawCircle(center, radius, color, 3f, 24);
        }
    }

    private sealed class ExpeditionPanel
    {
        public Vector2 TopLeft;
        public float Width, Height, Pad, LineH;
        public System.Drawing.Color Bg;
        public List<(string text, System.Drawing.Color color)> Lines;
    }
    private sealed class RumorPanelMemo
    {
        public Classes.Expedition Exp;
        public int Wver;
        public bool Hover;
        public List<(string text, System.Drawing.Color color)> Lines;
        public float BoxW, BoxH, LineH;
    }
    private readonly Dictionary<Vector2i, RumorPanelMemo> rumorPanelMemo = [];
    private const string ExpeditionKind = "Ocean_Reveal";
    private const string RitualKind = "Forest_Reveal";
    private const string BreachKind = "Breach_Reveal";
    private const string TowerKind = "Tower_Reveal";
    private const float MarkerScale = 3f;

    private static readonly string[] MarkerArtKinds = { ExpeditionKind, RitualKind, BreachKind, TowerKind };

    private static string MarkerArt(string kind, bool hover) => kind switch
    {
        ExpeditionKind => hover ? "btn-ocean-hover.png" : "btn-ocean-normal.png",
        RitualKind => hover ? "btn-forest-hover.png" : "btn-forest-normal.png",
        BreachKind => hover ? "btn-breach-hover.png" : "btn-breach-normal.png",
        TowerKind => hover ? "btn-tower-hover.png" : "btn-tower-normal.png",
        _ => hover ? "btn-ocean-hover.png" : "btn-ocean-normal.png",
    };

    private readonly List<(RectangleF rect, string tex, System.Drawing.Color tint)> frameExpeditionIcons = new();
    private readonly List<ExpeditionPanel> frameExpeditionPanels = new();
    private readonly HashSet<Vector2i> frameHoverExpeditionMaps = new();
    private System.Drawing.Color frameHoverExpeditionTint;
    private (Vector2i region, string kind)? frameHoverButtonRegion;

    private static System.Drawing.Color ExpeditionTint(Classes.Expedition e)
    {
        int seed = unchecked(e.RegionCoord.X * 73856093 ^ e.RegionCoord.Y * 19349663 ^ e.Kind.GetHashCode()) & 0x7fffffff;
        float h = (seed % 1000) * 0.61803398875f;
        h -= MathF.Floor(h);
        return ColorUtils.ColorFromHSV(h * 360f, 0.55f, 1f);
    }

    private void LayoutExpeditions()
    {
        frameExpeditionIcons.Clear();
        frameExpeditionPanels.Clear();
        frameHoverExpeditionMaps.Clear();

        LayoutAtlasButtonDebug();
        LayoutRitualForetellings();

        var snapshot = expeditions;

        if (frameHoverButtonRegion is (Vector2i hoverRegion, string hoverKind))
        {
            Classes.Expedition he = null;
            foreach (var x in snapshot)
                if (x.Kind == hoverKind && x.RegionCoord.Equals(hoverRegion)) { he = x; break; }
            if (he != null)
            {
                frameHoverExpeditionMaps.UnionWith(he.MapCoords);
                frameHoverExpeditionTint = ExpeditionTint(he);
            }
        }

        if (frameLogbookPopup != null)
            LayoutPopupOverlay();

        var markerMode = Settings.Features.ExpeditionMarkers;
        bool ritualMarkers = Settings.ContentDisplay.ShowRitualMarkers;
        if (markerMode == ExpeditionMarkers.Off && !ritualMarkers) return;

        var screen = GameController.Window.GetWindowRectangleTimeCache.Size;
        var mouse = ImGui.GetMousePos();

        var steps = markerMode == ExpeditionMarkers.Nearest ? ComputeStepCounts() : null;

        foreach (var e in snapshot)
        {
            bool ritual = e.Kind == RitualKind;
            if (ritual ? !ritualMarkers : markerMode == ExpeditionMarkers.Off) continue;

            var tint = ExpeditionTint(e);

            bool revealed = false; Vector2i revealedCoord = default;
            foreach (var c in e.ButtonCoords)
                if (frameVisibleExpeditionButtonCoords.Contains(c)) { revealed = true; revealedCoord = c; break; }

            if (revealed)
            {
                bool buttonHover = frameHoverButtonRegion is (Vector2i br, string bk)
                    && bk == e.Kind && br.Equals(e.RegionCoord);
                if (!ritual && !buttonHover && NodeRectAt(revealedCoord, out var gameRect) && IsOnScreen(gameRect.Center))
                    LayoutPossibleRumors(e, gameRect, screen, gameRect.Contains(mouse), tint, below: true);
                continue;
            }

            IEnumerable<Vector2i> coords = e.ButtonCoords;
            if (!ritual && markerMode == ExpeditionMarkers.Nearest)
            {
                bool found = false; Vector2i best = default; int bestSteps = int.MaxValue;
                foreach (var c in e.ButtonCoords)
                {
                    int s = steps.TryGetValue(c, out var v) ? v : int.MaxValue;
                    if (!found || s < bestSteps) { found = true; bestSteps = s; best = c; }
                }
                coords = found ? new[] { best } : System.Array.Empty<Vector2i>();
            }

            foreach (var coord in coords)
            {
                if (!MarkerRect(coord, out var iconRect)) continue;

                bool hover = iconRect.Contains(mouse);
                frameExpeditionIcons.Add((iconRect, MarkerArt(e.Kind, hover), System.Drawing.Color.White));
                cachedExcludeRects.Add(iconRect);

                if (hover)
                {
                    frameHoverExpeditionMaps.Clear();
                    frameHoverExpeditionMaps.UnionWith(e.MapCoords);
                    frameHoverExpeditionTint = tint;
                }

                if (!ritual) LayoutPossibleRumors(e, iconRect, screen, hover, tint);
            }
        }
    }

    private bool NodeRectAt(Vector2i coord, out RectangleF rect)
    {
        rect = default;
        Node node;
        lock (mapCacheLock)
            if (!mapCache.TryGetValue(coord, out node)) node = null;
        if (node == null) return false;
        rect = GetNodeRect(node);
        return !rect.IsEmpty && rect.Width > 0;
    }

    private bool MarkerRect(Vector2i coord, out RectangleF iconRect)
    {
        iconRect = default;
        if (!NodeRectAt(coord, out var rect)) return false;
        float size = MathF.Max(rect.Width, rect.Height) * MarkerScale;
        iconRect = new RectangleF(rect.Center.X - size / 2f, rect.Top - size, size, size);
        return cachedScreenRect.Contains(iconRect.Center) && !Blocked(iconRect);
    }

    private static string RumorRow(string content, string hint)
        => string.IsNullOrEmpty(hint) ? "- " + content : $"- {content} ({hint})";

    private System.Drawing.Color RumorTextColor(float w, System.Drawing.Color fallback)
    {
        if (!Settings.ContentDisplay.ColorRumorsByWeight || MathF.Abs(w) < 0.5f) return fallback;
        var c = WeightRampColor(w);
        return ColorUtils.WithAlphaOf(c, fallback);
    }

    private void LayoutPossibleRumors(Classes.Expedition e, RectangleF iconRect, Vector2 screen, bool hover, System.Drawing.Color tint, bool below = false)
    {
        try
        {
            const float pad = 6f;
            if (!rumorPanelMemo.TryGetValue(e.RegionCoord, out var m)
                || !ReferenceEquals(m.Exp, e) || m.Wver != weightsRecalcVersion || m.Hover != hover)
            {
                var rows = new List<(string content, string hint, string desc, float w)>();
                foreach (var (text, _) in e.Rumors)
                    if (Settings.GameData.Rumors.TryGetValue(text, out var info))
                        rows.Add((info.Content, info.Text, info.Description, Settings.RumorWeight(text)));
                if (rows.Count == 0) { rumorPanelMemo.Remove(e.RegionCoord); return; }
                rows.Sort((a, b) => b.w.CompareTo(a.w));

                var sub = System.Drawing.Color.FromArgb(180, 180, 180, 180);
                var lines = new List<(string, System.Drawing.Color)> { ($"Expedition #{e.Id}", tint) };
                foreach (var (content, hint, desc, w) in rows)
                {
                    lines.Add((RumorRow(content, hint), RumorTextColor(w, OverlayText)));
                    if (hover && !string.IsNullOrEmpty(desc))
                        lines.Add(("    " + desc, sub));
                }
                var (boxW, boxH, lineH) = MeasurePanel(lines, pad);
                m = new RumorPanelMemo { Exp = e, Wver = weightsRecalcVersion, Hover = hover, Lines = lines, BoxW = boxW, BoxH = boxH, LineH = lineH };
                rumorPanelMemo[e.RegionCoord] = m;
            }

            float x = iconRect.Center.X - m.BoxW / 2f;
            float y = below ? iconRect.Bottom + 2f : iconRect.Top - m.BoxH - 2f;
            x = Math.Clamp(x, 0f, MathF.Max(0f, screen.X - m.BoxW));
            if (y < 0f) y = iconRect.Bottom + 2f;
            if (y + m.BoxH > screen.Y) y = MathF.Max(0f, screen.Y - m.BoxH);

            RegisterPanel(new Vector2(x, y), m.BoxW, m.BoxH, pad, m.LineH, m.Lines);
        }
        catch (Exception ex) { LogError($"LayoutPossibleRumors failed: {ex.Message}"); }
    }

    private (float boxW, float boxH, float lineH) MeasurePanel(List<(string text, System.Drawing.Color color)> lines, float pad)
    {
        float lineH = 0f, maxW = 0f;
        foreach (var (text, _) in lines)
        {
            var m = Graphics.MeasureText(text);
            if (m.X > maxW) maxW = m.X;
            if (m.Y > lineH) lineH = m.Y;
        }
        return (maxW + pad * 2f, lines.Count * lineH + pad * 2f, lineH);
    }

    private void RegisterPanel(Vector2 tl, float w, float h, float pad, float lineH, List<(string text, System.Drawing.Color color)> lines,
        System.Drawing.Color? bg = null)
    {
        frameExpeditionPanels.Add(new ExpeditionPanel { TopLeft = tl, Width = w, Height = h, Pad = pad, LineH = lineH, Lines = lines,
            Bg = bg ?? OverlayBg });
        cachedExcludeRects.Add(new RectangleF(tl.X, tl.Y, w, h));
    }

    private void DrawExpeditions()
    {
        if (frameExpeditionIcons.Count == 0 && frameExpeditionPanels.Count == 0) return;
        try
        {
            var fullUV = new RectangleF(0, 0, 1, 1);
            foreach (var (rect, tex, tint) in frameExpeditionIcons)
                Graphics.DrawImage(tex, rect, fullUV, tint);

            foreach (var p in frameExpeditionPanels)
            {
                Graphics.DrawBox(p.TopLeft, new Vector2(p.TopLeft.X + p.Width, p.TopLeft.Y + p.Height), p.Bg, 5f);
                float cy = p.TopLeft.Y + p.Pad;
                foreach (var (text, color) in p.Lines)
                {
                    Graphics.DrawText(text, new Vector2(p.TopLeft.X + p.Pad, cy), color);
                    cy += p.LineH;
                }
            }
        }
        catch (Exception e) { LogError($"DrawExpeditions failed: {e.Message}"); }
    }

    private bool IsExpeditionHighlighted(Classes.Expedition e)
    {
        foreach (var c in e.MapCoords)
            if (!highlightedExpeditionCoords.Contains(c)) return false;
        return e.MapCoords.Count > 0;
    }

    private void SetExpeditionHighlight(Classes.Expedition e, bool on)
    {
        foreach (var c in e.MapCoords)
            if (on) highlightedExpeditionCoords.Add(c);
            else highlightedExpeditionCoords.Remove(c);
    }

    private Node NearestNodeInExpedition(Classes.Expedition e)
    {
        try
        {
            if (e == null || e.MapCoords.Count == 0) return null;
            var steps = ComputeStepCounts();

            Vector2i best = e.MapCoords[0];
            int bestSteps = int.MaxValue;
            foreach (var c in e.MapCoords)
            {
                int s = steps.TryGetValue(c, out var v) ? v : int.MaxValue;
                if (s < bestSteps) { bestSteps = s; best = c; }
            }
            if (bestSteps == int.MaxValue)
                LogError($"NearestNodeInExpedition: no map in this expedition is reachable from the explored frontier, falling back to first map at {best}");

            Node node;
            lock (mapCacheLock)
                if (!mapCache.TryGetValue(best, out node)) node = null;

            if (node == null) LogError($"NearestNodeInExpedition: no cached node at {best}");
            return node;
        }
        catch (Exception ex) { LogError($"NearestNodeInExpedition failed: {ex.Message}"); return null; }
    }

    private void WaypointNearestInExpedition(Classes.Expedition e)
    {
        var node = NearestNodeInExpedition(e);
        if (node != null) AddWaypoint(node);
    }

    #endregion

    #region Rumour Popup Decode

    private void ScanExpeditionButtons()
    {
        frameLogbookPopup = null;
        frameVisibleExpeditionButtonCoords.Clear();
        frameHoverButtonRegion = null;
        try
        {
            var buttons = AtlasPanel?.Buttons;
            ScanAtlasButtonDebug(buttons);
            if (buttons == null) return;
            var mouse = ImGui.GetMousePos();
            foreach (var b in buttons)
            {
                if (b == null || !b.IsVisible) continue;
                var kind = b.ButtonType?.Id;
                if (kind != ExpeditionKind && kind != RitualKind) continue;
                frameVisibleExpeditionButtonCoords.Add(b.Coordinate);

                var btnRect = b.GetClientRect();
                if (btnRect.Width <= 0 || !btnRect.Contains(mouse)) continue;

                frameHoverButtonRegion = (b.RegionCoordinate, kind);
                if (kind != ExpeditionKind || frameLogbookPopup != null) continue;

                var children = b.Children;
                var visual = children != null && children.Count > 0 ? children[0] : null;
                var tip = visual?.Tooltip;
                if (tip == null) continue;
                var r = tip.GetClientRect();
                if (r.Width <= 0 || r.Height <= 0) continue;
                frameLogbookPopup = tip;
            }
        }
        catch (Exception e) { LogError($"ScanExpeditionButtons failed: {e.Message}"); }
    }

    private void ReadPopupRumors(ExileCore2.PoEMemory.Element popup, List<string> into, int depth = 0)
    {
        if (popup == null || depth > 6 || into.Count > 40) return;
        var t = popup.Text;
        if (!string.IsNullOrWhiteSpace(t)) into.Add(t);
        foreach (var ch in popup.Children)
            ReadPopupRumors(ch, into, depth + 1);
    }

    private void LayoutPopupOverlay()
    {
        try
        {
            var popup = frameLogbookPopup;
            if (popup == null) return;
            RectangleF prect = popup.GetClientRect();
            if (prect.Width <= 0 || prect.Height <= 0) return;

            var texts = new List<string>();
            ReadPopupRumors(popup, texts);

            var rows = new List<(string content, string hint, string desc, float w)>();
            var seen = new HashSet<string>();
            foreach (var t in texts)
            {
                if (!seen.Add(t)) continue;
                if (Settings.GameData.Rumors.TryGetValue(t, out var info))
                    rows.Add((info.Content, info.Text, info.Description, Settings.RumorWeight(t)));
            }
            if (rows.Count == 0) return;
            rows.Sort((a, b) => b.w.CompareTo(a.w));

            System.Drawing.Color fontColor = OverlayText;

            var lines = new List<(string text, System.Drawing.Color color)>();
            lines.Add(("Rumours", fontColor));
            foreach (var (content, hint, desc, w) in rows)
            {
                lines.Add((RumorRow(content, hint), RumorTextColor(w, fontColor)));
                if (!string.IsNullOrEmpty(desc))
                {
                    var sub = System.Drawing.Color.FromArgb(180, 180, 180, 180);
                    lines.Add(("    " + desc, sub));
                }
            }
            const float pad = 8f;
            var (boxW, boxH, lineH) = MeasurePanel(lines, pad);

            float x = prect.Right + 8f;
            var screen = GameController.Window.GetWindowRectangleTimeCache.Size;
            if (x + boxW > screen.X) x = prect.Left - 8f - boxW;
            float y = prect.Top;
            y = MathF.Min(y, screen.Y - boxH);

            RegisterPanel(new Vector2(x, y), boxW, boxH, pad, lineH, lines);
        }
        catch (Exception e) { LogError($"LayoutPopupOverlay failed: {e.Message}"); }
    }

    #endregion

    #region Expeditions Panel

    private void DrawExpeditionsBody()
    {
        try
        {
            {

                string filter = expSearchText;
                ImGui.SetNextItemWidth(260);
                if (ImGui.InputTextWithHint("##expsearch", "Search rumors/content...", ref filter, 100))
                    expSearchText = filter;
                ImGui.SameLine();
                if (ImGui.Button("Clear##expsearchclear")) expSearchText = "";
                ImGui.Separator();
                ImGui.TextDisabled("Possible rumours for the region. Actual roll shows on hover on the atlas.");

                List<Classes.Expedition> snapshot;
                snapshot = expeditions;

                if (snapshot.Count == 0)
                    ImGui.TextDisabled("No expeditions loaded. Open the atlas.");

                foreach (var e in snapshot.OrderByDescending(ExpeditionScore))
                {
                    if (e.Kind != ExpeditionKind) continue;
                    if (!ExpeditionMatchesSearch(e, expSearchText)) continue;

                    ImGui.PushID($"exp_{e.RegionCoord.X}_{e.RegionCoord.Y}");

                    bool hl = IsExpeditionHighlighted(e);
                    if (ImGui.Checkbox("##hl", ref hl)) SetExpeditionHighlight(e, hl);
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip("Highlight this expedition's maps on the atlas.");
                    ImGui.SameLine();

                    if (ImGui.SmallButton("WP##expwp")) WaypointNearestInExpedition(e);
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip("Waypoint the nearest map in this expedition (fewest steps from your explored frontier).");
                    ImGui.SameLine();

                    if (HacksCameraPanReady) {
                        if (ImGui.SmallButton("Goto##expgoto")) GotoNode(NearestNodeInExpedition(e));
                        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Pan the atlas to the nearest map in this expedition.");
                        ImGui.SameLine();
                    }

                    if (ImGui.CollapsingHeader(ExpeditionLabel(e)))
                    {
                        if (ImGui.BeginTable($"rumor_rows_{e.RegionCoord.X}_{e.RegionCoord.Y}", 4, ImGuiTableFlags.Borders | ImGuiTableFlags.SizingStretchProp))
                        {
                            ImGui.TableSetupColumn("Possible Rumor", ImGuiTableColumnFlags.WidthFixed, 200);
                            ImGui.TableSetupColumn("x", ImGuiTableColumnFlags.WidthFixed, 30);
                            ImGui.TableSetupColumn("Content", ImGuiTableColumnFlags.WidthFixed, 160);
                            ImGui.TableSetupColumn("Description", ImGuiTableColumnFlags.WidthStretch);
                            ImGui.TableHeadersRow();

                            foreach (var (text, count) in e.Rumors.OrderByDescending(kv => Settings.RumorWeight(kv.Key)))
                            {
                                string content, desc;
                                if (Settings.GameData.Rumors.TryGetValue(text, out var info))
                                { content = info.Content; desc = info.Description; }
                                else { content = "(unknown content)"; desc = ""; }

                                ImGui.TableNextRow();
                                ImGui.TableNextColumn();
                                ImGui.TextUnformatted($"\"{text}\"");
                                ImGui.TableNextColumn();
                                ImGui.TextUnformatted(count > 1 ? $"x{count}" : "");
                                ImGui.TableNextColumn();
                                ImGui.TextUnformatted(content);
                                ImGui.TableNextColumn();
                                ImGui.TextDisabled(desc);
                            }
                            ImGui.EndTable();
                        }
                    }
                    ImGui.PopID();
                }

            }
        }
        catch (Exception ex)
        {
            LogError("Error drawing expeditions panel: " + ex.Message);
        }
    }

    #endregion

}
