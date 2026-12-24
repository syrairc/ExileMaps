using System;
using System.Collections.Generic;
using System.Text;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Windows.Forms;
using GameOffsets2.Native;
using RectangleF = ExileCore2.Shared.RectangleF;
using ExileMaps.Classes;
using ExileImGui2;

namespace ExileMaps;

public partial class ExileMapsCore
{
    #region Path Drawing

    private void DrawWaypointPath(Waypoint waypoint)
    {
        DrawPath(waypoint.PathFromStart, waypoint.Color);
        
    }

    private static Vector2 HopPoint(Vector2[] curve, bool reversed, int hops, int k, Vector2 start, Vector2 end)
    {
        if (k == 0) return start;
        if (k == hops - 1) return end;
        return curve[reversed ? hops - 1 - k : k];
    }

    private void DrawPath(IReadOnlyList<Node> path, Color color)
    {
        if (path == null || path.Count <= 1)
            return;

        var g = Settings.Graphics;
        float dashLen = g.WaypointDashLength;
        float period = dashLen + g.WaypointDashGap;
        bool dashed = dashLen > 0f && period > 0f;
        float width = g.WaypointLineWidth;
        Color outline = Color.FromArgb(color.A, color.R / 4, color.G / 4, color.B / 4);

        float arc = 0f;

        for (int i = 0; i < path.Count - 1; i++)
        {
            var currentNode = path[i];
            var nextNode = path[i + 1];

            if (currentNode?.MapNode?.Element == null || nextNode?.MapNode?.Element == null)
                continue;

            var startRect = GetNodeRect(currentNode);
            var endRect = GetNodeRect(nextNode);
            if (startRect.Width <= 0 || endRect.Width <= 0)
                continue;

            Vector2 startPt = startRect.Center, endPt = endRect.Center;
            bool reversed = false;
            Vector2[] curve = g.UseGameConnectionCurves
                ? GetCurveScreenPoints(currentNode.Coordinates, nextNode.Coordinates, out reversed)
                : null;
            int hops = curve == null || curve.Length < 2 ? 2 : curve.Length;

            float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
            for (int k = 0; k < hops; k++) {
                var p = HopPoint(curve, reversed, hops, k, startPt, endPt);
                if (p.X < minX) minX = p.X;
                if (p.X > maxX) maxX = p.X;
                if (p.Y < minY) minY = p.Y;
                if (p.Y > maxY) maxY = p.Y;
            }
            CollectExcludes(minX, minY, maxX, maxY, excludeScratch);

            for (int k = 0; k < hops - 1; k++)
            {
                Vector2 start = HopPoint(curve, reversed, hops, k, startPt, endPt);
                Vector2 end = HopPoint(curve, reversed, hops, k + 1, startPt, endPt);

                float segArcStart = arc;
                arc += (end - start).Length();

                if (!ClipLineToScreen(start, end, out Vector2 clippedStart, out Vector2 clippedEnd))
                    continue;
                if (CrossesExcluded(clippedStart, clippedEnd, excludeScratch))
                    continue;

                if (!dashed) {
                    DrawStyledSegment(clippedStart, clippedEnd, width, color, outline);
                    continue;
                }

                float clipArcStart = segArcStart + (clippedStart - start).Length();
                float clipArcEnd = segArcStart + (clippedEnd - start).Length();
                DrawDashedSegment(clippedStart, clippedEnd, clipArcStart, clipArcEnd, width, color, outline, dashLen, period);
            }
        }
    }

    private void DrawDashedSegment(Vector2 a, Vector2 b, float arcStart, float arcEnd,
        float width, Color color, Color outline, float dashLen, float period)
    {
        float span = arcEnd - arcStart;
        if (span <= 0.01f)
            return;

        Vector2 dir = (b - a) / span;

        float firstDash = MathF.Floor(arcStart / period) * period;
        for (float dashStart = firstDash; dashStart < arcEnd; dashStart += period)
        {
            float on0 = MathF.Max(dashStart, arcStart);
            float on1 = MathF.Min(dashStart + dashLen, arcEnd);
            if (on1 <= on0)
                continue;
            DrawStyledSegment(a + dir * (on0 - arcStart), a + dir * (on1 - arcStart), width, color, outline);
        }
    }

    private void DrawStyledSegment(Vector2 a, Vector2 b, float width, Color color, Color outline)
    {
        Graphics.DrawLine(a, b, width + 2f, outline);
        Graphics.DrawLine(a, b, width, color);
    }

    #endregion

    #region Waypoint Panel

    private int wpMaxSteps = 0;
    private string wpFilter = "";

    private void RebuildTours()
    {
        foreach (var t in Settings.Tours.Tours.Values) t.BuiltVersion = -1;
    }

    private void DrawWaypointBody() {
        if (ImGui.BeginTable("waypoint_top_table", 2, ImGuiTableFlags.NoBordersInBody|ImGuiTableFlags.PadOuterX))
        {
            ImGui.TableSetupColumn("Check", ImGuiTableColumnFlags.WidthFixed, 60);
            ImGui.TableSetupColumn("Option", ImGuiTableColumnFlags.WidthStretch, 300);

            ImGui.TableNextRow();

            ImGui.TableNextColumn();
            bool _show = Settings.Waypoints.ShowWaypoints;
            if(ImGui.Checkbox($"##show_waypoints", ref _show))
                Settings.Waypoints.ShowWaypoints = _show;

            ImGui.TableNextColumn();
            ImGui.Text("Show Waypoints on Atlas");

            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            bool _showArrows = Settings.Waypoints.ShowWaypointArrows;
            if(ImGui.Checkbox($"##show_arrows", ref _showArrows))
                Settings.Waypoints.ShowWaypointArrows = _showArrows;

            ImGui.TableNextColumn();
            ImGui.Text("Show Waypoint Arrows on Atlas");

            ImGui.TableNextRow();
        }
        ImGui.EndTable();

        ImGui.Spacing();

        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(0, 10));
        ImGui.Text("Waypoints");
        ImGui.PopStyleVar();
        ImGui.Separator();

        #region Waypoints Table
        if (ImGui.CollapsingHeader("Waypoints", ImGuiTreeNodeFlags.DefaultOpen))
        {
            string[] wpFilters = { "All", "Manual", "Auto" };
            ImGui.Text("Show:");
            ImGui.SameLine();
            ImGui.SetNextItemWidth(120);
            ImGui.Combo("##wpListFilter", ref waypointListFilter, wpFilters, wpFilters.Length);
            ImGui.SameLine();
            ImGui.Spacing();
            ImGui.SameLine();
            if (ImGui.Button("Clear Auto")) {
                foreach (var k in Settings.Waypoints.Waypoints.Where(x => x.Value.AutoCreated).Select(x => x.Key).ToList())
                    Settings.Waypoints.Waypoints.Remove(k);
                UpdateWaypointPaths();
            }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Remove all auto-created (favorite) waypoints. Manual ones are kept.");
            ImGui.SameLine();
            if (ImGui.Button("Clear All")) {
                Settings.Waypoints.Waypoints.Clear();
                UpdateWaypointPaths();
            }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Remove every waypoint, manual and auto.");
            ImGui.Spacing();

            var flags = ImGuiTableFlags.BordersInnerH;
            ImGui.PushStyleColor(ImGuiCol.FrameBg, new Vector4(0, 0, 0, 0));
            float wpActionBtnWidth = Math.Max(ImGui.CalcTextSize("Goto").X, ImGui.CalcTextSize("Del").X) + ImGui.GetStyle().FramePadding.X * 2;
            float wpActionColWidth = wpActionBtnWidth * 2 + ImGui.GetStyle().ItemSpacing.X + 10;
            if (ImGui.BeginTable("waypoint_list_table", 6, flags))
            {
                ImGui.TableSetupColumn("Enable", ImGuiTableColumnFlags.WidthFixed, 50);
                ImGui.TableSetupColumn("Waypoint Name", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("Status", ImGuiTableColumnFlags.WidthFixed, 90);
                ImGui.TableSetupColumn("Steps", ImGuiTableColumnFlags.WidthFixed, 40);
                ImGui.TableSetupColumn("Color", ImGuiTableColumnFlags.WidthFixed, 40);
                ImGui.TableSetupColumn("Action", ImGuiTableColumnFlags.WidthFixed, wpActionColWidth);
                ImGui.TableHeadersRow();

                var wpRows = Settings.Waypoints.Waypoints.Values.Where(w =>
                    waypointListFilter == 0
                    || (waypointListFilter == 1 && !w.AutoCreated)
                    || (waypointListFilter == 2 && w.AutoCreated)).ToList();
                foreach (var waypoint in wpRows) {
                    string id = waypoint.Coordinates.ToString();
                    ImGui.PushID(id);

                    ImGui.TableNextRow();

                    ImGui.TableNextColumn();
                    ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (ImGui.GetContentRegionAvail().X - 30.0f) / 2.0f);
                    bool _show = waypoint.Show;
                    if (ImGui.Checkbox($"##{id}_enabled", ref _show)) {
                        waypoint.Show = _show;
                    }

                    ImGui.TableNextColumn();
                    ImGui.SetNextItemWidth(300);
                    string _name = waypoint.Name;
                    if (ImGui.InputText($"##{id}_name", ref _name, 32)) {
                        waypoint.Name = _name;
                    }

                    ImGui.TableNextColumn();
                    var (statusText, statusColor, statusTip) = WaypointStatus(waypoint);
                    ImGui.PushStyleColor(ImGuiCol.Text,
                        new Vector4(statusColor.R / 255f, statusColor.G / 255f, statusColor.B / 255f, 1f));
                    ImGui.TextUnformatted(statusText);
                    ImGui.PopStyleColor();
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip(statusTip);

                    ImGui.TableNextColumn();
                    int steps = waypoint.PathFromStart?.Count > 0 ? waypoint.PathFromStart.Count - 1 : -1;
                    if (steps >= 0)
                    {
                        Color stepsColor = steps <= 3 ? Color.Green : (steps <= 7 ? Color.Yellow : Color.Red);
                        Vector4 stepsColorVector = new Vector4(stepsColor.R / 255.0f, stepsColor.G / 255.0f, stepsColor.B / 255.0f, stepsColor.A / 255.0f);
                        ImGui.PushStyleColor(ImGuiCol.Text, stepsColorVector);
                        ImGui.Text(steps.ToString());
                        ImGui.PopStyleColor();
                    }
                    else
                    {
                        ImGui.Text("-");
                    }

                    ImGui.TableNextColumn();
                    ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (ImGui.GetContentRegionAvail().X - 30.0f) / 2.0f);
                    Color _color = waypoint.Color;
                    Vector4 _vector = new Vector4(_color.R / 255.0f, _color.G / 255.0f, _color.B / 255.0f, _color.A / 255.0f);
                    if(ImGui.ColorEdit4($"##{id}_nodecolor", ref _vector, ImGuiColorEditFlags.AlphaBar | ImGuiColorEditFlags.AlphaPreviewHalf | ImGuiColorEditFlags.NoInputs))
                        waypoint.Color = Color.FromArgb((int)(_vector.W * 255), (int)(_vector.X * 255), (int)(_vector.Y * 255), (int)(_vector.Z * 255));

                    ImGui.TableNextColumn();
                    if (ImGui.Button("Del", new Vector2(wpActionBtnWidth, 0))) {
                        RemoveWaypoint(waypoint);
                    }
                    if (HacksCameraPanReady) {
                        ImGui.SameLine();
                        if (ImGui.Button("Goto", new Vector2(wpActionBtnWidth, 0))) GotoNode(NodeAtCoords(waypoint.Coordinates));
                        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Pan the atlas to this waypoint.");
                    }
                    ImGui.PopID();
                }
                ImGui.EndTable();
                ImGui.PopStyleColor();
            }
            #endregion

        }

    }

    private void DrawMapsBody()
    {
        ImGui.Text("Max Steps:");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(100);
        if (ImGui.InputInt("##maxSteps", ref wpMaxSteps))
            wpMaxSteps = Math.Max(0, wpMaxSteps);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Only show maps within this many steps of the explored region. 0 = unlimited.");

        var stepCounts = ComputeStepCounts();
        int GetSteps(Node n) => stepCounts.TryGetValue(n.Coordinates, out var s) ? s : int.MaxValue;

        var atlasList = UnvisitedNodes("", wpMaxSteps) ?? [];

        ImGui.SameLine();
        ImGui.TextDisabled(atlasList.Count == 1 ? "1 map" : $"{atlasList.Count} maps");

        var cols = new[] {
            new TableColumn<Node> {
                Header = "Map Name", Width = 190f, SortKey = n => n.Name,
                Draw = (n, _) => { ImGui.AlignTextToFramePadding(); ImGui.TextUnformatted(n.Name); },
            },
            new TableColumn<Node> {
                Header = "Content", SortKey = ContentSummary,
                Draw = (n, _) => {
                    ImGui.AlignTextToFramePadding();
                    bool first = true;
                    foreach (var (_, c) in n.Content) {
                        if (!first) { ImGui.SameLine(0, 0); ImGui.TextUnformatted(", "); ImGui.SameLine(0, 0); }
                        var col = ContentDefaultColor(c.Id);
                        ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(col.R / 255f, col.G / 255f, col.B / 255f, col.A / 255f));
                        ImGui.TextUnformatted(c.Name);
                        ImGui.PopStyleColor();
                        first = false;
                    }
                    if (n.Recruit != null) {
                        if (!first) { ImGui.SameLine(0, 0); ImGui.TextUnformatted(", "); ImGui.SameLine(0, 0); }
                        var col = ContentDefaultColor(RecruitAreaId);
                        ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(col.R / 255f, col.G / 255f, col.B / 255f, col.A / 255f));
                        ImGui.TextUnformatted(n.Recruit);
                        ImGui.PopStyleColor();
                        first = false;
                    }
                    var modCol = new Vector4(AtlasModTextColor.R / 255f, AtlasModTextColor.G / 255f, AtlasModTextColor.B / 255f, 1f);
                    foreach (var m in n.AtlasMods) {
                        if (!first) { ImGui.SameLine(0, 0); ImGui.TextUnformatted(", "); ImGui.SameLine(0, 0); }
                        ImGui.PushStyleColor(ImGuiCol.Text, modCol);
                        ImGui.TextUnformatted(m.Text);
                        ImGui.PopStyleColor();
                        first = false;
                    }
                    if (!string.IsNullOrEmpty(n.HideoutReward)) {
                        if (!first) { ImGui.SameLine(0, 0); ImGui.TextUnformatted(", "); ImGui.SameLine(0, 0); }
                        Color rc = Settings.Graphics.HideoutRewardColor;
                        ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(rc.R / 255f, rc.G / 255f, rc.B / 255f, 1f));
                        ImGui.TextUnformatted(n.HideoutReward);
                        ImGui.PopStyleColor();
                        first = false;
                    }
                    if (first) ImGui.TextUnformatted("");
                },
            },
            new TableColumn<Node> {
                Header = "Steps", Width = 50f, SortKey = n => GetSteps(n),
                Draw = (n, _) => {
                    ImGui.AlignTextToFramePadding();
                    int steps = GetSteps(n);
                    if (steps < 0 || steps == int.MaxValue) { ImGui.TextUnformatted("-"); return; }
                    Color sc = steps <= 3 ? Color.Green : steps <= 7 ? Color.Yellow : Color.Red;
                    ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(sc.R / 255f, sc.G / 255f, sc.B / 255f, 1f));
                    ImGui.TextUnformatted(steps.ToString());
                    ImGui.PopStyleColor();
                },
            },
            new TableColumn<Node> {
                Header = "Weight", Width = 60f, SortKey = n => n.Weight,
                Draw = (n, _) => {
                    ImGui.AlignTextToFramePadding();
                    var wc = WeightRampColor(n.Weight);
                    ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(wc.R / 255f, wc.G / 255f, wc.B / 255f, wc.A / 255f));
                    ImGui.TextUnformatted(n.Weight.ToString("0.0"));
                    ImGui.PopStyleColor();
                },
            },
            new TableColumn<Node> {
                Header = "Unlocked", Width = 60f, SortKey = n => n.IsUnlocked,
                Draw = (n, _) => {
                    bool unlocked = n.IsUnlocked;
                    ImGui.BeginDisabled();
                    ImGui.Checkbox("##unlocked", ref unlocked);
                    ImGui.EndDisabled();
                },
            },
            new TableColumn<Node> {
                Header = "Waypoint", Width = 65f, SortKey = n => HasWaypoint(n),
                Draw = (n, _) => {
                    bool wp = HasWaypoint(n);
                    if (ImGui.Checkbox("##wp", ref wp)) {
                        if (wp) AddWaypoint(n); else RemoveWaypoint(n);
                    }
                    Controls.Tip(wp ? "Remove waypoint" : "Add waypoint");
                },
            },
        };

        if (HacksCameraPanReady) {
            cols = cols.Append(new TableColumn<Node> {
                Header = "Goto", Width = 50f,
                Draw = (n, _) => {
                    if (ImGui.SmallButton("Goto")) GotoNode(n);
                    Controls.Tip("Pan the atlas to this map.");
                },
            }).ToArray();
        }

        SortableTable.Draw("atlas_list", atlasList, cols, ref wpFilter, MapSearchText,
            Math.Max(120f, ImGui.GetContentRegionAvail().Y));
    }

    private bool HasWaypoint(Node n) =>
        Settings.Waypoints.Waypoints.ContainsKey(n.Coordinates.ToString());

    private Node NodeAtCoords(Vector2i coords)
    {
        lock (mapCacheLock)
            return mapCache.TryGetValue(coords, out var node) ? node : null;
    }

    private static string ContentSummary(Node n) =>
        string.Join(", ", n.Recruit == null ? n.Content.Values.Select(c => c.Name) : n.Content.Values.Select(c => c.Name).Append(n.Recruit));

    private static string MapSearchText(Node n)
    {
        var sb = new StringBuilder(160);
        void Tag(string prefix, string value) {
            if (string.IsNullOrWhiteSpace(value)) return;
            sb.Append(' ').Append(value).Append(' ').Append(prefix).Append(':').Append(value);
        }

        Tag("map", n.Name);
        foreach (var c in n.Content.Values)
            Tag("content", c?.Name);
        Tag("content", n.Recruit);
        foreach (var b in n.Biomes.Values)
            Tag("biome", b?.Name);
        foreach (var m in n.SpecialModifiers)
            Tag("mod", m);
        foreach (var d in n.ModifierDetails)
            Tag("mod", d);
        foreach (var m in n.AtlasMods)
            Tag("mod", m.Text);
        Tag("reward", n.HideoutReward);
        return sb.ToString();
    }

    #endregion

    #region Waypoints

    private void DrawWaypoint(Waypoint waypoint, Node node) {
        if (!Settings.Waypoints.ShowWaypoints || node?.MapNode?.Element == null || !waypoint.Show)
            return;

        if (Settings.Graphics.ShowPaths)
            DrawWaypointPath(waypoint);

        RectangleF nodeRect = GetNodeRect(node);
        if (nodeRect.Width <= 0 || !cachedScreenRect.Contains(nodeRect.Center))
            return;

        Vector2 waypointSize = new Vector2(48, 48);

        Vector2 iconPosition = nodeRect.Center - new Vector2(0, nodeRect.Height / 2);

        var element = node.MapNode.Element;
        var child = element.ChildCount > 0 ? element.GetChildAtIndex((int)element.ChildCount - 1) : null;
        if (child != null)
            iconPosition -= new Vector2(0, child.GetClientRect().Height);

        iconPosition -= new Vector2(0, 20);
        Vector2 waypointTextPosition = iconPosition - new Vector2(0, 10);
        string displayText = waypoint.StepCount >= 0
            ? $"{waypoint.Name} ({waypoint.StepCount} steps)"
            : waypoint.Name;

        DrawCenteredTextWithBackground(displayText, waypointTextPosition, OverlayText, OverlayBg, true, 10, 4);

        iconPosition -= new Vector2(waypointSize.X / 2, 0);
        RectangleF iconSize = new RectangleF(iconPosition.X, iconPosition.Y, waypointSize.X, waypointSize.Y);
        DrawNodeSprite(iconSize.Center, iconSize.Width, iconSize.Height, SpriteIcon.TriangleDown, waypoint.Color, allowFlatten: false);
    }

    private static readonly Random paletteRng = new();

    private static Color NextDistinctColor(IEnumerable<Color> taken)
    {
        var used = new HashSet<int>();
        foreach (var c in taken) used.Add(c.ToArgb());

        for (int tier = 0; tier < 6; tier++) {
            int count = 8 + tier * 8;
            float sat = (tier % 2 == 0) ? 0.85f : 0.6f;
            float val = (tier < 2) ? 1.0f : 0.8f;
            float hueOffset = tier * 15f;

            var candidates = new List<Color>();
            for (int i = 0; i < count; i++) {
                var c = ColorUtils.ColorFromHSV((360f * i / count) + hueOffset, sat, val);
                if (!used.Contains(c.ToArgb()))
                    candidates.Add(c);
            }
            if (candidates.Count > 0)
                return candidates[paletteRng.Next(candidates.Count)];
        }
        return ColorUtils.ColorFromHSV(paletteRng.Next(360), 0.8f, 1.0f);
    }

    private Color GetNextWaypointColor() => NextDistinctColor(Settings.Waypoints.Waypoints.Values.Select(w => w.Color));

    private void AddWaypoint(Node cachedNode) {
        if (Settings.Waypoints.Waypoints.ContainsKey(cachedNode.Coordinates.ToString()))
            return;

        Waypoint newWaypoint = cachedNode.ToWaypoint();
        newWaypoint.Color = GetNextWaypointColor();

        Settings.Waypoints.Waypoints.Add(cachedNode.Coordinates.ToString(), newWaypoint);
        UpdateWaypointPaths();
    }

    private void SyncFavoriteWaypoints() {
        try {
            List<Node> favorited;
            lock (mapCacheLock)
                favorited = mapCache.Values.Where(x => x.IsFavorited && !x.IsDone).ToList();

            if (Settings.Waypoints.AutoWaypointNearestOnly && favorited.Count > 1) {
                var steps = ComputeStepCounts();
                int Steps(Node n) => steps.TryGetValue(n.Coordinates, out var s) ? s : int.MaxValue;
                favorited = favorited
                    .GroupBy(FavoriteTypeKey)
                    .Select(g => g.OrderBy(Steps)
                                  .ThenBy(n => n.Coordinates.X)
                                  .ThenBy(n => n.Coordinates.Y)
                                  .First())
                    .ToList();
            }

            var favorites = favorited.ToDictionary(n => n.Coordinates.ToString(), n => n);

            if (!Settings.Waypoints.AutoWaypointFavorites) {
                foreach (var key in Settings.Waypoints.Waypoints.Where(x => x.Value.AutoCreated).Select(x => x.Key).ToList())
                    Settings.Waypoints.Waypoints.Remove(key);
                return;
            }

            foreach (var (key, node) in favorites) {
                if (Settings.Waypoints.Waypoints.ContainsKey(key))
                    continue;

                Waypoint newWaypoint = node.ToWaypoint();
                newWaypoint.Color = GetNextWaypointColor();
                newWaypoint.AutoCreated = true;
                Settings.Waypoints.Waypoints.Add(key, newWaypoint);
            }

            foreach (var key in Settings.Waypoints.Waypoints
                .Where(x => x.Value.AutoCreated && !favorites.ContainsKey(x.Key))
                .Select(x => x.Key).ToList())
                Settings.Waypoints.Waypoints.Remove(key);
        } catch (Exception e) {
            LogError("Error syncing favorite waypoints: " + e.Message);
        }
    }

    private static string FavoriteTypeKey(Node node) {
        var id = node.MapType?.ShortestId;
        if (!string.IsNullOrEmpty(id))
            return id;
        return string.IsNullOrEmpty(node.Name) ? "@" + node.Coordinates : node.Name;
    }

    private void RemoveCompletedWaypoints() {
        if (!Settings.Waypoints.AutoRemoveCompletedWaypoints)
            return;

        try {
            HashSet<string> completed;
            lock (mapCacheLock)
                completed = mapCache.Values
                    .Where(x => x.IsDone)
                    .Select(x => x.Coordinates.ToString())
                    .ToHashSet();

            foreach (var key in Settings.Waypoints.Waypoints
                .Where(x => completed.Contains(x.Value.Coordinates.ToString()))
                .Select(x => x.Key).ToList())
                Settings.Waypoints.Waypoints.Remove(key);
        } catch (Exception e) {
            LogError("Error removing completed waypoints: " + e.Message);
        }
    }

    private (string text, Color color, string tip) WaypointStatus(Waypoint waypoint)
    {
        Node node;
        lock (mapCacheLock)
            mapCache.TryGetValue(waypoint.Coordinates, out node);

        if (node == null)
            return ("Unknown", Color.Gray, "This map is not in the cache right now - pan to it.");

        if (node.IsDone)
            return ("Complete", Color.LimeGreen, "Already run.");

        if (!(waypoint.PathFromStart?.Count > 0))
            return ("Inaccessible", Color.OrangeRed, "No route from the explored region reaches this map.");

        if (node.IsUnlocked)
            return ("Incomplete", Color.Gold, "Reachable and not run yet.");

        return ("Locked", Color.SandyBrown, "On a route, but still fogged - the maps before it have to be run first.");
    }

    private void RemoveWaypoint(Node cachedNode) {
        if (!Settings.Waypoints.Waypoints.ContainsKey(cachedNode.Coordinates.ToString()))
            return;

        Settings.Waypoints.Waypoints.Remove(cachedNode.Coordinates.ToString());
        UpdateWaypointPaths();
    }
    private void RemoveWaypoint(Waypoint waypoint) {
        Settings.Waypoints.Waypoints.Remove(waypoint.Coordinates.ToString());
        UpdateWaypointPaths();
    }

    private void DrawWaypointArrow(Waypoint waypoint, Node node) {
        if (!Settings.Waypoints.ShowWaypointArrows || node?.MapNode?.Element == null)
            return;

        Vector2 waypointPosition = GetNodeRect(node).Center;

        float distance = Vector2.Distance(screenCenter, waypointPosition);

        if (distance < Settings.Graphics.WaypointArrowMinDistance)
            return;

        Vector2 arrowSize = new(64, 64);
        Vector2 arrowPosition = waypointPosition;
        arrowPosition.X = Math.Clamp(arrowPosition.X, 0, GameController.Window.GetWindowRectangleTimeCache.Size.X);
        arrowPosition.Y = Math.Clamp(arrowPosition.Y, 0, GameController.Window.GetWindowRectangleTimeCache.Size.Y);
        arrowPosition = Vector2.Lerp(screenCenter, arrowPosition, 0.80f);
        arrowPosition -= new Vector2(arrowSize.X / 2, arrowSize.Y / 2);

        Vector2 direction = waypointPosition - screenCenter;
        float phi = (float)Math.Atan2(direction.Y, direction.X) + (float)(Math.PI / 2);

        Color color = Color.FromArgb(255, waypoint.Color);
        if (!Blocked(new RectangleF(arrowPosition.X, arrowPosition.Y, arrowSize.X, arrowSize.Y)))
            DrawRotatedImage(arrowId, arrowPosition, arrowSize, phi, color);
         Vector2 textPosition = arrowPosition + new Vector2(arrowSize.X / 2, arrowSize.Y / 2);
        textPosition = Vector2.Lerp(textPosition, screenCenter, 0.10f);
        if (Settings.Waypoints.InverWaypointArrowsColors)
        {
            DrawCenteredTextWithBackground($"{waypoint.Name} ({waypoint.StepCount:0})", textPosition,  OverlayBg, color, true, 10, 4);
        }
        else
        {
            DrawCenteredTextWithBackground($"{waypoint.Name} ({waypoint.StepCount:0})", textPosition, color, OverlayBg, true, 10, 4);
        }
    }

    private bool buildModeActive = false;

    #endregion

    #region Panel Chrome

    private ExileImGui2.NavItem[] navItems;

    private IntPtr LoadPanelTexture(string file, bool required = true)
    {
        try
        {
            var full = Path.Combine(DirectoryFullName, "textures", "nav", file);
            if (!File.Exists(full)) {
                if (required) LogError($"Panel button texture missing: {file}");
                return IntPtr.Zero;
            }
            Graphics.InitImage(file, full);
            return Graphics.GetTextureId(file);
        }
        catch (Exception e) { LogError($"Error loading panel texture {file}: {e.Message}"); return IntPtr.Zero; }
    }

    private void LoadPanelButtonTextures()
    {
        IntPtr Art(string k) => LoadPanelTexture($"rail-{k}.png", required: false);

        var wp = Art("wp");
        var tours = Art("tours");
        var maps = Art("maps");
        var atlas = Art("atlas");
        var exped = Art("expeditions");

        foreach (var k in MarkerArtKinds)
        {
            LoadPanelTexture(MarkerArt(k, false), required: false);
            LoadPanelTexture(MarkerArt(k, true), required: false);
        }

        navItems =
        [
            new ExileImGui2.NavItem {
                Key = "wp", Label = "Waypoints",
                Icon = wp,
                Badge = () => Settings.Waypoints.Waypoints.Count is var c && c > 0 ? c.ToString() : null,
                Body = () => { DrawWaypointBody(); return false; },
            },
            new ExileImGui2.NavItem {
                Key = "tours", Label = "Tours",
                Icon = tours,
                Body = () => { DrawToursBody(); return false; },
            },
            new ExileImGui2.NavItem {
                Key = "maps", Label = "Maps",
                Icon = maps,
                Body = () => { DrawMapsBody(); return false; },
            },
            new ExileImGui2.NavItem {
                Key = "atlas", Label = "Atlas Overview",
                Icon = atlas,
                Body = () => { DrawAtlasOverviewBody(); return false; },
            },
            new ExileImGui2.NavItem {
                Key = "progress", Label = "Atlas Progress",
                Icon = LoadPanelTexture("rail-progress.png", required: false) is var pi && pi != IntPtr.Zero ? pi : atlas,
                Badge = () => progressPlan.Count > 0 ? progressPlan[^1].CumPoints.ToString() : null,
                Body = () => { DrawProgressBody(); return false; },
            },
            new ExileImGui2.NavItem {
                Key = "rite", Label = "Rite of the Nameless",
                Icon = LoadPanelTexture("rail-rite.png", required: false),
                Body = () => { DrawRitualBody(); return false; },
            },
            new ExileImGui2.NavItem {
                Key = "expeditions", Label = "Expeditions",
                Icon = exped,
                Visible = ExpeditionsLoaded,
                Body = () => { DrawExpeditionsBody(); return false; },
            },
        ];
    }

    #endregion

    #region Tours

    private Node ResolveStop(TourStop s)
    {
        lock (mapCacheLock)
            return mapCache.TryGetValue(new Vector2i(s.X, s.Y), out var node) ? node : null;
    }

    private int tourVersion => mapCacheVersion + weightsRecalcVersion;

    private void BuildTour(Tour t)
    {
        long t0 = Stopwatch.GetTimestamp();
        t.Segments = new();
        t.ResolvedStops = new();
        t.Skipped = new();
        try
        {
            t.Stops.RemoveAll(s =>
            {
                var n = ResolveStop(s);
                return n != null && n.IsDone;
            });

            var nodes = new List<Node>();
            foreach (var s in t.Stops)
            {
                var node = ResolveStop(s);
                if (node != null) nodes.Add(node);
                else t.Skipped.Add($"({s.X},{s.Y})");
            }
            if (nodes.Count == 0) { t.BuiltVersion = tourVersion; return; }

            var first = nodes[0];
            var (incoming, _) = FindPathToNearestCompleted(first, TourExtraMapCost);
            t.Segments.Add(incoming ?? new List<Node> { first });
            t.ResolvedStops.Add(first);

            var done = new HashSet<Vector2i>(t.Segments[0].Select(n => n.Coordinates));
            Node anchor = first;
            for (int i = 1; i < nodes.Count; i++)
            {
                var (path, _) = FindPath(anchor, nodes[i], done);
                if (path == null) { t.Skipped.Add(nodes[i].Name ?? $"(stop {i + 1})"); continue; }
                t.Segments.Add(path);
                t.ResolvedStops.Add(nodes[i]);
                done.UnionWith(path.Select(n => n.Coordinates));
                anchor = nodes[i];
            }

            t.BuiltVersion = tourVersion;
        }
        catch (Exception e)
        {
            LogError("Error building tour: " + e.Message);
            t.Segments = new();
            t.ResolvedStops = new();
            t.BuiltVersion = tourVersion;
        }
        PerfMonitor.Record("Memo.BuildTour", Stopwatch.GetTimestamp() - t0);
    }

    private void OptimizeTour(Tour t)
    {
        try
        {
            var resolvable = new List<Node>();
            var unresolved = new List<TourStop>();
            foreach (var s in t.Stops)
            {
                var node = ResolveStop(s);
                if (node != null) resolvable.Add(node);
                else unresolved.Add(s);
            }
            if (resolvable.Count <= 1) { t.BuiltVersion = -1; BuildTour(t); return; }

            var stepCounts = ComputeStepCounts();
            int Steps(Node n) => stepCounts.TryGetValue(n.Coordinates, out var s) ? s : int.MaxValue;

            var remaining = resolvable.OrderBy(Steps).ToList();
            var ordered = new List<Node>();

            Node current = remaining.FirstOrDefault(n => Steps(n) != int.MaxValue) ?? remaining[0];
            ordered.Add(current);
            remaining.Remove(current);

            var done = new HashSet<Vector2i>();
            while (remaining.Count > 0)
            {
                List<Node> bestPath = null;
                int bestCost = int.MaxValue;
                Node bestNode = null;
                foreach (var cand in remaining)
                {
                    var (path, cost) = FindPath(current, cand, done);
                    if (path == null) continue;
                    if (cost < bestCost) { bestPath = path; bestCost = cost; bestNode = cand; }
                }
                if (bestNode == null) bestNode = remaining.OrderBy(Steps).First();
                else done.UnionWith(bestPath.Select(n => n.Coordinates));
                ordered.Add(bestNode);
                remaining.Remove(bestNode);
                current = bestNode;
            }

            t.Stops = ordered.Select(n => new TourStop { X = n.Coordinates.X, Y = n.Coordinates.Y }).ToList();
            t.Stops.AddRange(unresolved);
            t.BuiltVersion = -1;
            BuildTour(t);
        }
        catch (Exception e) { LogError("Error optimizing tour: " + e.Message); }
    }

    private void DrawTours()
    {
        if (!Settings.Tours.ShowTours) return;

        foreach (var t in Settings.Tours.Tours.Values)
        {
            if (!t.Show || t.Stops.Count == 0) continue;

            if (t.BuiltVersion != tourVersion) BuildTour(t);

            try
            {
                foreach (var seg in t.Segments)
                    DrawPath(seg, t.Color);

                Node nextStop = Settings.Tours.ShowNextStopTarget
                    ? t.ResolvedStops.FirstOrDefault(n => n != null && !n.IsDone)
                    : null;

                if (nextStop != null)
                    DrawOffscreenArrow(nextStop, t.Color, $"{t.Name}: {nextStop.Name}");

                for (int i = 0; i < t.ResolvedStops.Count; i++)
                {
                    var node = t.ResolvedStops[i];
                    if (node?.MapNode?.Element == null) continue;
                    Vector2 center; float width, height;
                    var rect = GetNodeRect(node);
                    if (rect.Width <= 0) continue;
                    center = rect.Center; width = rect.Width; height = rect.Height;

                    if (ReferenceEquals(node, nextStop))
                    {
                        float baseSize = width * 0.9f * Settings.Graphics.NodeRadius;
                        double secs = AnimSeconds;
                        float pulse = 1f + 0.18f * (float)Math.Sin(secs * (Math.PI * 2.0 / 1.1));
                        float size = baseSize * pulse;
                        float topY = center.Y - height / 2f - baseSize / 2f - 4f;
                        if (node.Content.Count > 0)
                            topY -= height;
                        DrawNodeSprite(new Vector2(center.X, topY), size, size, SpriteIcon.Target, t.Color, allowFlatten: false);
                    }

                    DrawCenteredTextWithBackground((i + 1).ToString(), center,
                        OverlayText, OverlayBg, true, 8, 4);
                }
            }
            catch (Exception e) { DebugSwallow("DrawTours", e); }
        }
    }

    private void HandleBuildMode()
    {
        try
        {
            var cursor = ImGui.GetMousePos();

            bool hasBest = false;
            Vector2i bestCoord = default;
            ExileCore2.Shared.RectangleF bestRect = default;
            float bestDistSq = float.MaxValue;
            foreach (var d in AtlasPanel.Descriptions)
            {
                ExileCore2.Shared.RectangleF r;
                try { r = WorldAlignedRect(d, d.Element.GetClientRectCache); } catch { continue; }
                float distSq = Vector2.DistanceSquared(cursor, r.Center);
                if (distSq < bestDistSq) { bestDistSq = distSq; bestCoord = d.Coordinate; bestRect = r; hasBest = true; }
            }
            if (!hasBest) return;

            float margin = bestRect.Width * 0.35f;
            bool near = cursor.X >= bestRect.Left - margin && cursor.X <= bestRect.Right + margin
                     && cursor.Y >= bestRect.Top - margin && cursor.Y <= bestRect.Bottom + margin;
            if (!near) return;

            Node node;
            lock (mapCacheLock)
                mapCache.TryGetValue(bestCoord, out node);
            if (node == null) return;

            var active = GetActiveTour();
            bool isStop = active != null &&
                active.Stops.FindIndex(s => s.X == node.Coordinates.X && s.Y == node.Coordinates.Y) >= 0;
            Color ringColor = isStop ? Color.FromArgb(255, 235, 80, 80) : Color.FromArgb(255, 80, 230, 120);
            Graphics.DrawCircle(bestRect.Center, bestRect.Width * 0.6f, ringColor, 3f, 32);

            var flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove
                      | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoBackground
                      | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing;

            Vector2 winPos = new(bestRect.Left - margin, bestRect.Top - margin);
            Vector2 winSize = new(bestRect.Width + margin * 2f, bestRect.Height + margin * 2f);
            ImGui.SetNextWindowPos(winPos, ImGuiCond.Always);
            ImGui.SetNextWindowSize(winSize, ImGuiCond.Always);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(0, 0));
            if (ImGui.Begin("##buildmodecapture", flags))
            {
                ImGui.InvisibleButton("##buildmodenode", winSize);
                if (ImGui.IsItemHovered()) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                if (ImGui.IsItemClicked(ImGuiMouseButton.Left)) AddStopToActiveTourIfAbsent(node);
                if (ImGui.IsItemClicked(ImGuiMouseButton.Right)) RemoveStopFromActiveTour(node);
            }
            ImGui.End();
            ImGui.PopStyleVar();
        }
        catch (Exception e) { DebugSwallow("HandleBuildMode", e); }
    }

    private void DrawBuildModeIndicator()
    {
        try
        {
            var active = GetActiveTour();
            string tourName = active?.Name ?? "(new tour)";
            string exitKey = Keys.Tab.ToString();
            string text = $"BUILD MODE  -  {tourName}    L-click add  |  R-click remove  |  {exitKey} exit";
            Color accent = active != null ? active.Color : Color.FromArgb(255, 80, 230, 120);

            var size = ImGui.CalcTextSize(text);
            const float padX = 12f, padY = 6f;
            Vector2 boxSize = new(size.X + padX * 2f, size.Y + padY * 2f);
            var r = cachedScreenRect;
            Vector2 pos = new(r.Center.X - boxSize.X / 2f, r.Top + 48f);

            Graphics.DrawBox(pos, pos + boxSize, Color.FromArgb(210, 0, 0, 0), 5f);
            Graphics.DrawBox(pos, new Vector2(pos.X + 4f, pos.Y + boxSize.Y), accent, 0f);
            Graphics.DrawText(text, pos + new Vector2(padX, padY), Color.White);
        }
        catch (Exception e) { DebugSwallow("DrawBuildModeIndicator", e); }
    }

    private Tour GetActiveTour()
    {
        var id = Settings.Tours.ActiveTourId;
        if (!string.IsNullOrEmpty(id) && Settings.Tours.Tours.TryGetValue(id, out var t)) return t;
        return null;
    }

    private Tour AddTour()
    {
        var t = new Tour
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = $"Tour {Settings.Tours.Tours.Count + 1}",
            Color = GetNextTourColor(),
        };
        Settings.Tours.Tours.Add(t.Id, t);
        Settings.Tours.ActiveTourId = t.Id;
        return t;
    }

    private void RemoveTour(Tour t)
    {
        if (t == null) return;
        Settings.Tours.Tours.Remove(t.Id);
        if (Settings.Tours.ActiveTourId == t.Id)
            Settings.Tours.ActiveTourId = Settings.Tours.Tours.Keys.FirstOrDefault() ?? "";
    }

    private void AddStopToActiveTour(Node node)
    {
        if (node == null) return;
        var t = GetActiveTour() ?? AddTour();
        int x = node.Coordinates.X, y = node.Coordinates.Y;
        int idx = t.Stops.FindIndex(s => s.X == x && s.Y == y);
        if (idx >= 0) t.Stops.RemoveAt(idx);
        else t.Stops.Add(new TourStop { X = x, Y = y });
        t.BuiltVersion = -1;
    }

    private void AddStopToActiveTourIfAbsent(Node node)
    {
        if (node == null) return;
        var t = GetActiveTour() ?? AddTour();
        int x = node.Coordinates.X, y = node.Coordinates.Y;
        if (t.Stops.FindIndex(s => s.X == x && s.Y == y) >= 0) return;
        t.Stops.Add(new TourStop { X = x, Y = y });
        t.BuiltVersion = -1;
    }

    private void RemoveStopFromActiveTour(Node node)
    {
        if (node == null) return;
        var t = GetActiveTour();
        if (t == null) return;
        int x = node.Coordinates.X, y = node.Coordinates.Y;
        int idx = t.Stops.FindIndex(s => s.X == x && s.Y == y);
        if (idx < 0) return;
        t.Stops.RemoveAt(idx);
        t.BuiltVersion = -1;
    }

    private Color GetNextTourColor() => NextDistinctColor(Settings.Tours.Tours.Values.Select(t => t.Color));

    private static bool NodeMatchesContent(Node node, HashSet<string> selected)
    {
        if (node.Recruit != null && selected.Contains(node.Recruit)) return true;
        foreach (var c in node.Content.Values)
            if (c.Name != null && selected.Contains(c.Name)) return true;
        return false;
    }

    private static bool CenterInBounds(Node node, float minX, float minY, float maxX, float maxY)
    {
        try
        {
            var el = node.MapNode?.Element;
            if (el == null) return false;
            var ctr = el.GetClientRect().Center;
            return ctr.X >= minX && ctr.X <= maxX && ctr.Y >= minY && ctr.Y <= maxY;
        }
        catch { return false; }
    }

    private static string AutoTourName(List<string> selected)
    {
        string joined = string.Join(", ", selected.Take(3));
        if (selected.Count > 3) joined += $" +{selected.Count - 3}";
        return $"Auto: {joined}";
    }

    private void AutoCreateTour()
    {
        try
        {
            var selected = new HashSet<string>(Settings.Tours.AutoTourContent ?? new List<string>());
            if (selected.Count == 0) return;

            int n = Settings.Tours.AutoTourReach;
            const float marginPct = 11 / 100f;
            var r = cachedScreenRect;
            float mx = r.Width * marginPct, my = r.Height * marginPct;
            float minX = r.Left - mx, maxX = r.Right + mx, minY = r.Top - my, maxY = r.Bottom + my;

            var stepCounts = ComputeStepCounts();
            int Steps(Node node) => stepCounts.TryGetValue(node.Coordinates, out var s) ? s : int.MaxValue;

            const bool onlyAtlasPoints = false;
            List<Node> candidates;
            lock (mapCacheLock)
            {
                candidates = mapCache.Values
                    .Where(x => !x.IsDone
                                && (!onlyAtlasPoints || x.GivesAtlasPoint)
                                && NodeMatchesContent(x, selected)
                                && CenterInBounds(x, minX, minY, maxX, maxY))
                    .ToList();
            }
            if (candidates.Count == 0) { LogMessage("Auto Tour: no matching on-screen content."); return; }

            var start = candidates.Where(c => Steps(c) != int.MaxValue).OrderBy(Steps).FirstOrDefault()
                        ?? candidates.OrderBy(Steps).First();

            var chain = new List<Node> { start };
            var remaining = candidates.Where(c => !ReferenceEquals(c, start)).ToList();
            Node current = start;
            var done = new HashSet<Vector2i>();
            while (remaining.Count > 0)
            {
                Node best = null;
                List<Node> bestPath = null;
                int bestSteps = int.MaxValue;
                foreach (var cand in remaining)
                {
                    var (path, steps) = FindPath(current, cand, done);
                    if (path == null) continue;
                    if (steps > n) continue;
                    if (steps < bestSteps) { bestSteps = steps; best = cand; bestPath = path; }
                }
                if (best == null) break;
                done.UnionWith(bestPath.Select(x => x.Coordinates));
                chain.Add(best);
                remaining.Remove(best);
                current = best;
            }

            var tour = new Tour
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = AutoTourName(selected.ToList()),
                Color = GetNextTourColor(),
                Stops = chain.Select(node => new TourStop { X = node.Coordinates.X, Y = node.Coordinates.Y }).ToList(),
            };
            Settings.Tours.Tours.Add(tour.Id, tour);
            Settings.Tours.ActiveTourId = tour.Id;
            BuildTour(tour);
            OpenPanelSection("tours");
        }
        catch (Exception e) { LogError("Error auto-creating tour: " + e.Message); }
    }

    private string StopLabel(TourStop s)
    {
        var node = ResolveStop(s);
        if (node != null && !string.IsNullOrEmpty(node.Name)) return $"{node.Name} ({s.X},{s.Y})";
        return $"({s.X},{s.Y})";
    }

    private void DrawAutoTourSection()
    {
        if (!ImGui.CollapsingHeader("Auto Create Tour")) return;

        var stats = ComputeAtlasStats();
        if (stats.ContentCounts.Count == 0)
        {
            ImGui.TextDisabled("No reachable content. Open the atlas or widen the\nReachable Step Window in Atlas Overview.");
            ImGui.Separator();
            return;
        }

        var sel = Settings.Tours.AutoTourContent;
        ImGui.TextDisabled("Pick content to route through:");
        foreach (var kv in stats.ContentCounts.OrderByDescending(x => x.Value.count))
        {
            var c = kv.Value.color;
            ImGui.ColorButton($"##auc_{kv.Key}", new Vector4(c.R / 255f, c.G / 255f, c.B / 255f, 1f),
                ImGuiColorEditFlags.NoTooltip | ImGuiColorEditFlags.NoInputs, new Vector2(14, 14));
            ImGui.SameLine();
            bool on = sel.Contains(kv.Key);
            if (ImGui.Checkbox($"{kv.Key} ({kv.Value.count})##autosel_{kv.Key}", ref on))
            {
                if (on) { if (!sel.Contains(kv.Key)) sel.Add(kv.Key); }
                else sel.Remove(kv.Key);
            }
        }

        var orphaned = sel.Where(k => !stats.ContentCounts.ContainsKey(k)).ToList();
        foreach (var key in orphaned)
        {
            bool on = true;
            if (ImGui.Checkbox($"{key} (unavailable)##autosel_{key}", ref on))
            {
                if (!on) sel.Remove(key);
            }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("No longer reachable on the atlas. Uncheck to remove.");
        }

        ImGui.Spacing();
        int n = Settings.Tours.AutoTourReach;
        ImGui.SetNextItemWidth(160);
        if (ImGui.SliderInt("Max steps between stops", ref n, 1, 10)) Settings.Tours.AutoTourReach = n;

        if (ImGui.Button("Create Auto Tour")) AutoCreateTour();
        ImGui.SameLine();
        ImGui.TextDisabled($"{sel.Count} selected");
        ImGui.Separator();
    }

    private void DrawToursBody()
    {
        try
        {
            {
                bool showAll = Settings.Tours.ShowTours;
                if (ImGui.Checkbox("Show Tours", ref showAll)) Settings.Tours.ShowTours = showAll;
                ImGui.SameLine();
                if (ImGui.Button("Add Tour")) AddTour();
                ImGui.SameLine();
                if (buildModeActive) ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.16f, 0.55f, 0.30f, 1f));
                if (ImGui.Button(buildModeActive ? $"Building... ({Keys.Tab})" : "Build Mode")) buildModeActive = !buildModeActive;
                if (buildModeActive) ImGui.PopStyleColor();
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Left-click atlas nodes to add stops to the active tour; right-click removes. Press the Build Mode exit key (default Tab) to exit.");

                ImGui.Separator();

                DrawAutoTourSection();

                if (Settings.Tours.Tours.Count == 0)
                    ImGui.TextDisabled("No tours yet. Add one, then add stops with the Add Tour Stop hotkey\n(hover a node) or the active tour's controls.");

                Tour toDelete = null;
                foreach (var t in Settings.Tours.Tours.Values.ToList())
                {
                    ImGui.PushID(t.Id);

                    bool show = t.Show;
                    if (ImGui.Checkbox("##show", ref show)) { t.Show = show; t.BuiltVersion = -1; }
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip("Show this tour's route on the atlas.");
                    ImGui.SameLine();

                    var col = new Vector4(t.Color.R / 255f, t.Color.G / 255f, t.Color.B / 255f, 1f);
                    if (ImGui.ColorEdit4("##color", ref col, ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.NoAlpha))
                        t.Color = Color.FromArgb(255, (int)(col.X * 255), (int)(col.Y * 255), (int)(col.Z * 255));
                    ImGui.SameLine();

                    bool active = Settings.Tours.ActiveTourId == t.Id;
                    if (ImGui.RadioButton("##active", active)) Settings.Tours.ActiveTourId = t.Id;
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip("Active tour: the Add Tour Stop hotkey targets this one.");
                    ImGui.SameLine();

                    ImGui.SetNextItemWidth(170);
                    string name = t.Name ?? "";
                    if (ImGui.InputText("##name", ref name, 32)) t.Name = name;
                    ImGui.SameLine();
                    ImGui.TextDisabled($"{t.Stops.Count} stops");

                    if (ImGui.Button("Optimize")) OptimizeTour(t);
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip("Reorder stops by shortest route from your explored frontier, then rebuild.");
                    ImGui.SameLine();
                    if (ImGui.Button("Delete")) toDelete = t;
                    if (HacksCameraPanReady) {
                        ImGui.SameLine();
                        if (ImGui.Button("Goto"))
                            GotoNode(t.ResolvedStops.FirstOrDefault(n => n != null && !n.IsDone));
                        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Pan the atlas to the next incomplete map in this tour.");
                    }

                    if (t.Skipped.Count > 0)
                        ImGui.TextDisabled($"Skipped: {string.Join(", ", t.Skipped)}");

                    if (t.Stops.Count > 0 && ImGui.TreeNode($"Stops##{t.Id}"))
                    {
                        int moveFrom = -1, moveTo = -1, removeAt = -1;
                        for (int i = 0; i < t.Stops.Count; i++)
                        {
                            ImGui.PushID(i);
                            if (ImGui.SmallButton("^")) { moveFrom = i; moveTo = i - 1; }
                            ImGui.SameLine();
                            if (ImGui.SmallButton("v")) { moveFrom = i; moveTo = i + 1; }
                            ImGui.SameLine();
                            if (ImGui.SmallButton("x")) removeAt = i;
                            ImGui.SameLine();
                            ImGui.TextUnformatted($"{i + 1}. {StopLabel(t.Stops[i])}");
                            ImGui.PopID();
                        }
                        if (moveFrom >= 0 && moveTo >= 0 && moveTo < t.Stops.Count)
                        {
                            var tmp = t.Stops[moveFrom];
                            t.Stops.RemoveAt(moveFrom);
                            t.Stops.Insert(moveTo, tmp);
                            t.BuiltVersion = -1;
                        }
                        if (removeAt >= 0) { t.Stops.RemoveAt(removeAt); t.BuiltVersion = -1; }
                        ImGui.TreePop();
                    }

                    ImGui.Separator();
                    ImGui.PopID();
                }
                if (toDelete != null) RemoveTour(toDelete);
            }
        }
        catch (Exception e)
        {
            LogError("Error drawing tours panel: " + e.Message);
        }
    }

    #endregion

    #region Atlas Button Debug

    private readonly List<(Vector2i coord, List<(string text, System.Drawing.Color color)> lines)> frameButtonDebug = new();

    private const int RegionSize = 16;

    private static Vector2i RegionOf(Vector2i coord) => new(
        (int)MathF.Floor(coord.X / (float)RegionSize),
        (int)MathF.Floor(coord.Y / (float)RegionSize));

    private static System.Drawing.Color ButtonKindColor(string kind) => kind switch
    {
        ExpeditionKind => System.Drawing.Color.FromArgb(255, 120, 200, 255),
        RitualKind => System.Drawing.Color.FromArgb(255, 255, 152, 105),
        BreachKind => System.Drawing.Color.FromArgb(255, 200, 145, 255),
        TowerKind => System.Drawing.Color.FromArgb(255, 255, 210, 120),
        _ => OverlayText,
    };

    private string ButtonTooltipText(ExileCore2.PoEMemory.Elements.AtlasElements.AtlasButtonNode b)
    {
        try
        {
            var children = b.Children;
            var visual = children != null && children.Count > 0 ? children[0] : null;
            var tip = visual?.Tooltip;
            if (tip == null || !tip.IsVisible) return null;
            var texts = new List<string>();
            ReadPopupRumors(tip, texts);
            return texts.Count == 0 ? null : string.Join("\n", texts);
        }
        catch { return null; }
    }

    private void ScanAtlasButtonDebug(IList<ExileCore2.PoEMemory.Elements.AtlasElements.AtlasButtonNode> buttons)
    {
        frameButtonDebug.Clear();
        if (!Settings.Features.DebugAtlasButtons || buttons == null) return;
        try
        {
            int i = -1;
            foreach (var b in buttons)
            {
                i++;
                if (b == null) continue;

                var kind = b.ButtonType?.Id ?? "(null)";
                var c = b.Coordinate;
                var r = b.RegionCoordinate;

                int bx0 = r.X * RegionSize, bx1 = bx0 + RegionSize - 1;
                int by0 = r.Y * RegionSize, by1 = by0 + RegionSize - 1;

                var nodes = b.RegionNodes;
                int n = nodes?.Count ?? 0;
                string ext = "-";
                int outside = 0;
                if (n > 0)
                {
                    int x0 = int.MaxValue, x1 = int.MinValue, y0 = int.MaxValue, y1 = int.MinValue;
                    foreach (var nd in nodes)
                    {
                        var q = nd.Coordinate;
                        if (q.X < x0) x0 = q.X;
                        if (q.X > x1) x1 = q.X;
                        if (q.Y < y0) y0 = q.Y;
                        if (q.Y > y1) y1 = q.Y;
                        if (q.X < bx0 || q.X > bx1 || q.Y < by0 || q.Y > by1) outside++;
                    }
                    ext = $"x {x0}..{x1}  y {y0}..{y1}";
                }

                bool formulaOk = RegionOf(c).Equals(r);
                string verdict = n == 0 ? "no nodes"
                    : outside == 0 ? "FITS region block"
                    : $"OUTSIDE block: {outside}/{n} nodes";
                if (!formulaOk) verdict += "  (region formula mismatch!)";
                var verdictColor = n == 0 ? OverlayText
                    : outside == 0 ? System.Drawing.Color.FromArgb(255, 130, 230, 130)
                    : System.Drawing.Color.FromArgb(255, 255, 140, 140);

                int rum = 0;
                try { rum = b.Rumors?.Count ?? 0; } catch { }

                var col = ButtonKindColor(kind);
                var lines = new List<(string, System.Drawing.Color)>
                {
                    ($"#{i} {kind}{(b.IsVisible ? "  VISIBLE" : "")}", col),
                    ($"at {c.X},{c.Y}   region {r.X},{r.Y}", OverlayText),
                    ($"nodes {n}   rumors {rum}", OverlayText),
                    ($"extent {ext}", OverlayText),
                    ($"block  x {bx0}..{bx1}  y {by0}..{by1}", OverlayText),
                    (verdict, verdictColor),
                };

                if (b.IsVisible)
                {
                    var kids = b.Children;
                    var vis0 = kids != null && kids.Count > 0 ? kids[0] : null;
                    var tt = vis0?.Tooltip;
                    var tr = tt?.GetClientRect() ?? default;
                    lines.Add(($"shiny {(vis0?.HasShinyHighlight ?? false)}   tipVis {(tt?.IsVisible ?? false)}   tipRect {tr.Width:0}x{tr.Height:0}", OverlayText));

                    var tip = ButtonTooltipText(b);
                    if (!string.IsNullOrWhiteSpace(tip))
                        foreach (var ln in tip.Split('\n'))
                            if (!string.IsNullOrWhiteSpace(ln)) lines.Add(("  " + ln.Trim(), col));
                }

                frameButtonDebug.Add((c, lines));
            }
        }
        catch (Exception e) { LogError($"ScanAtlasButtonDebug failed: {e.Message}"); }
    }

    private void LayoutAtlasButtonDebug()
    {
        if (frameButtonDebug.Count == 0) return;
        try
        {
            const float pad = 5f;
            var screen = GameController.Window.GetWindowRectangleTimeCache.Size;
            foreach (var (coord, lines) in frameButtonDebug)
            {
                Node node;
                lock (mapCacheLock)
                    if (!mapCache.TryGetValue(coord, out node)) node = null;
                if (node == null) continue;

                var rect = GetNodeRect(node);
                if (rect.IsEmpty || rect.Width <= 0) continue;
                if (!IsOnScreen(rect.Center)) continue;

                var (boxW, boxH, lineH) = MeasurePanel(lines, pad);
                float x = Math.Clamp(rect.Center.X - boxW / 2f, 0f, MathF.Max(0f, screen.X - boxW));
                float y = rect.Bottom + 4f;
                if (y + boxH > screen.Y) y = MathF.Max(0f, rect.Top - boxH - 4f);

                RegisterPanel(new Vector2(x, y), boxW, boxH, pad, lineH, lines);
            }
        }
        catch (Exception e) { LogError($"LayoutAtlasButtonDebug failed: {e.Message}"); }
    }

    #endregion

}
