using System;
using System.Collections.Generic;
using Holder = ExileCore2.SettingsHolder;
using IHolder = ExileCore2.Shared.Interfaces.ISettingsHolder;
using HolderTypes = ExileCore2.Shared.Interfaces.SettingsHolderTypes;

namespace ExileImGui2;

/// <summary>
/// Registers hand-drawn widgets with ExileCore2's settings search and favorites. Both features walk the
/// plugin's <c>Drawers</c> list and only index holders that carry a draw delegate, so a widget drawn
/// from a <c>DrawSettings</c> override is invisible to them until it is wrapped in one.
/// </summary>
public static class SettingsEntries
{
    // far below the parser's own -2 counting down (content nodes skip 1000 at a time), so ids never collide
    static int _nextId = -1_000_000;

    /// <summary>
    /// Adds one searchable, favoritable entry to <paramref name="drawers"/> (the plugin's <c>Drawers</c>).
    /// <paramref name="draw"/> must be self-contained - search and favorites call it outside the plugin page,
    /// so close over the settings field and draw the whole widget, label included.
    /// <para>
    /// Call it once at load, after the settings are parsed. Adding the same (group, label) again swaps the
    /// delegate instead of duplicating the entry. The framework stores favorites as display-name paths, so
    /// renaming the group or label drops a favorite - keep both stable.
    /// </para>
    /// </summary>
    /// <param name="label">Name shown in results and matched by the search box. Unique within its group.</param>
    /// <param name="group">Optional submenu to nest under, created on first use. It shows up in the breadcrumb and is searchable.</param>
    /// <param name="tip">Tooltip text. Searchable, and shown as the framework's (?) mark on the plugin page.</param>
    public static void Add(IList<IHolder> drawers, string label, Action draw, string group = null, string tip = null)
    {
        if (drawers == null) throw new ArgumentNullException(nameof(drawers));
        if (draw == null) throw new ArgumentNullException(nameof(draw));

        var parent = drawers;
        if (!string.IsNullOrEmpty(group))
        {
            var g = FindHolder(drawers, group);
            if (g == null)
            {
                g = new Holder { Name = group, ID = _nextId--, Type = HolderTypes.Submenu };
                drawers.Add(g);
            }
            parent = g.Children;
        }

        var existing = FindHolder(parent, label);
        if (existing != null)
        {
            existing.DrawDelegate = draw;
            existing.Tooltip = tip ?? "";
            return;
        }

        parent.Add(new Holder
        {
            Name = label,
            Tooltip = tip ?? "",
            ID = _nextId--,
            Type = HolderTypes.Custom,
            DrawDelegate = draw,
        });
    }

    /// <summary>The holder with this name directly in the list, or null.</summary>
    internal static IHolder FindHolder(IList<IHolder> holders, string name)
    {
        foreach (var h in holders)
            if (h.Name == name) return h;
        return null;
    }
}
