using System.Reflection;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;

namespace LauncherBoard.UI;

/* Accessibility isolation for the third-party item repeaters: the hosts inside
 * the FANavigationView pane template and the child repeater every navigation
 * item carries in its own template.
 *
 * FluentAvaloniaUI 3.1.0's FAItemsRepeaterAutomationPeer.GetChildrenCore reads
 * Count on the list its Avalonia base returns, and that base returns null when
 * the owner has no visual children. The pane repeater is empty for a moment on
 * every group-list rebuild: it drops its items one by one, each drop raises a
 * children-changed notification, and an accessibility client that is connected
 * re-reads on every notification - the re-read after the last drop lands on the
 * empty repeater and gets a NullReferenceException. The ask arrives through a
 * native callback: nothing managed sits above it (Dispatcher.UIThread.
 * UnhandledException never fires) and the runtime aborts the whole tray
 * process. On Windows the same exception only fails that one UIA call.
 *
 * Avalonia creates a control's peer lazily (on its first accessibility read)
 * through the protected virtual OnCreateAutomationPeer, which only a subclass
 * of the control can override - and these repeaters are instantiated by the
 * FluentAvalonia templates, not by this project. The one seam left is the
 * private field Control caches the peer in: seeded there before the first
 * read, the guarded peer is what the platform gets.
 *
 * When to seed: after every layout pass of the panel (GuardTree from the
 * window's LayoutUpdated). The repeaters are template parts and join the tree
 * on their own schedule inside a pass - a pane host is only a Content value
 * until a content presenter materialises it, a navigation item's child
 * repeater is created with that item's template - and an accessibility read
 * is serviced only between dispatcher operations, never while a pass runs.
 * So nothing a read could reach is left unseeded. Not covered: repeaters
 * outside the panel window (popups have their own layout root) and repeaters
 * attached outside a layout pass; the panel has neither.
 *
 * The guard must never be a crash source of its own: every path here either
 * succeeds or leaves the repeaters as they were and says so on stderr.
 *
 * Upstream fix: amwx/FluentAvalonia#773 (coalesces the same null). Drop this
 * class once a release carries it. */
static class RepeaterPeerGuard
{
    // Where Control caches its lazily created automation peer (Avalonia 12.1.4). Kept as a
    // reflected name on purpose: a renamed or removed field means the Avalonia contract
    // this guard was written against has changed, and the guard must say so (Available
    // turns false, the self-test goes red) instead of guessing at another field.
    static readonly FieldInfo? PeerField =
        typeof(Control).GetField("_automationPeer", BindingFlags.NonPublic | BindingFlags.Instance);

    static bool _reportedUnavailable, _reportedUnguarded, _reportedFailure;

    /// <summary>
    /// True when the peer cache is where this guard expects it. False means this Avalonia
    /// build is not the one the guard was written against and repeaters stay unguarded.
    /// </summary>
    public static bool Available => PeerField is not null;

    /// <summary>
    /// Guards every repeater at or below <paramref name="root"/>. Both trees are walked: a
    /// repeater that is a template part is a logical child of its host before a content
    /// presenter makes it a visual one. A failed pass leaves the repeaters as they were.
    /// </summary>
    public static void GuardTree(Control root)
    {
        try
        {
            if (PeerField is null)
            {
                Report(ref _reportedUnavailable, "[launcher-board] accessibility guard unavailable: Control._automationPeer was not found on this Avalonia build, an accessibility read of an empty item list can still crash the board");
                return;
            }

            foreach (var repeater in new[] { root }
                         .Concat(root.GetVisualDescendants().OfType<Control>())
                         .Concat(root.GetLogicalDescendants().OfType<Control>())
                         .OfType<FAItemsRepeater>()
                         .Distinct())
                Guard(repeater);
        }
        catch (Exception e)
        {
            Report(ref _reportedFailure, $"[launcher-board] accessibility guard pass failed, item lists stay as they were: {e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>
    /// Gives <paramref name="repeater"/> the guarded peer, unless the platform has already
    /// created a peer for it. Returns true when the repeater answers through the guarded
    /// peer.
    /// </summary>
    public static bool Guard(Control repeater)
    {
        if (PeerField?.GetValue(repeater) is { } existing)
        {
            if (existing is GuardedPeer) return true;
            Report(ref _reportedUnguarded, "[launcher-board] accessibility guard skipped an item list: the platform had created its peer before the guard ran, that list stays unguarded");
            return false;
        }

        PeerField!.SetValue(repeater, new GuardedPeer(repeater));
        return true;
    }

    // Each condition is reported once per process: the situations are permanent and the
    // calls repeat on every layout pass and every accessibility read.
    static void Report(ref bool reported, string line)
    {
        if (reported) return;
        reported = true;
        Console.Error.WriteLine(line);
    }

    /* Answers like the third-party peer while that one can, and like the upstream
     * fix where it cannot: an empty repeater has no children. */
    internal sealed class GuardedPeer : FAItemsRepeaterAutomationPeer
    {
        public GuardedPeer(Control owner) : base(owner) { }

        protected override IReadOnlyList<AutomationPeer> GetChildrenCore()
        {
            // Children is the repeater's visual children (it is a Panel), the same list the
            // Avalonia base reads to decide between a peer list and null.
            if (Owner.Children.Count == 0) return Array.Empty<AutomationPeer>();

            // The catch stays on purpose next to the check above: inside an accessibility
            // callback every exception is fatal, so a failure inside the third-party
            // call degrades to an empty answer instead.
            try { return base.GetChildrenCore(); }
            catch (Exception e)
            {
                Report(ref _reportedFailure, $"[launcher-board] accessibility read of an item list failed, answered empty: {e.GetType().Name}: {e.Message}");
                return Array.Empty<AutomationPeer>();
            }
        }
    }
}
