using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Media;
using LauncherBoard.Engine;
using LauncherBoard.Model;

namespace LauncherBoard.UI;

/* 列表行 VM:主面板行共用,INPC 原位更新——状态轮询每 5s 调 Update,
 * 只在值真变了时才发 PropertyChanged,列表不换 ItemsSource、滚动位置不动。
 * 状态用 FontIcon + Segoe Fluent Icons 字形(SymbolThemeFontFamily):
 *   running → \uE73E CheckMark(绿)/ stopped → \uE711 Cancel(灰)/ unknown → \uE946 Info(灰) */
public sealed class GroupHeaderRow
{
    public GroupHeaderRow(string header) => Header = header;
    public string Header { get; }
}

public sealed class ItemRow : INotifyPropertyChanged
{
    const string OnColor = "#3fb950";
    const string OffColor = "#8b95a3";
    static readonly IBrush OnBrush = new SolidColorBrush(Color.Parse(OnColor));
    static readonly IBrush OffBrush = new SolidColorBrush(Color.Parse(OffColor));
    // Shared Segoe Fluent glyphs: E768 Play / E71A Stop (same pair the card buttons use)
    internal const string PlayGlyph = "\uE768";
    internal const string StopGlyph = "\uE71A";

    public ItemRow(FlatItem item, ItemStatus? status)
    {
        Item = item;
        Apply(status);
    }

    public FlatItem Item { get; }
    public string Name => Item.Name;
    public string? Desc => Item.Desc;
    public bool HasDesc => !string.IsNullOrEmpty(Desc);

    /* Hosting face (declared identity, static per item): the badge chips and the
     * start/stop button replace the external-launch Play button (hosted entries never
     * take the external-window path). */
    public bool IsHosted => Item.Hosting is not null;

    /// <summary>Startup hosting exists on this platform (a core capability fact). False =
    /// the hosting controls are disabled and their label states the reason, so a hosted
    /// entry reads as "not possible here" rather than as a button that does nothing.
    /// Static twins serve code-behind and the overview-page rows; the instance
    /// properties exist for XAML binding.</summary>
    public static readonly StatusNote HostingUnsupported = new(StatusNoteCode.HostingUnsupported);
    public static readonly StatusNote EmbedUnsupported = new(StatusNoteCode.EmbedUnsupported);
    public static bool HostingSupportedOnThisPlatform => PlatformCapabilities.Hosting;
    public static string? HostingUnsupportedReasonText =>
        HostingSupportedOnThisPlatform ? null : StatusText.Text(HostingUnsupported);
    public bool HostingSupported => HostingSupportedOnThisPlatform;
    public string? HostingUnsupportedReason => HostingUnsupportedReasonText;

    public string Glyph { get; private set; } = "";
    public IBrush DotBrush { get; private set; } = OffBrush;
    public string? Note { get; private set; }
    public bool HasNote => !string.IsNullOrEmpty(Note);
    public bool IsPinned { get; private set; }
    public string ModeBadge { get; private set; } = "";
    public string HostName { get; private set; } = "";
    public bool IsGaveUp { get; private set; }
    public string HostActionGlyph { get; private set; } = "";
    public string HostActionLabel { get; private set; } = "";

    public event PropertyChangedEventHandler? PropertyChanged;

    /* Called by the poll tick: fire notifications only on real changes (zero visual
     * churn). Property names must be passed explicitly - [CallerMemberName] would
     * resolve to "Update" here and the bindings would never see them.
     * hostRunning = engine truth (IsRunning) for the hosted start/stop button face;
     * the tri-state snapshot (restarting = null) would flip the button mid-cycle. */
    public void Update(ItemStatus? status, bool hostRunning = false)
    {
        var (glyph, brush) = Shape(status);
        var note = Render(status);
        if (Glyph != glyph) { Glyph = glyph; Fire(nameof(Glyph)); }
        if (!ReferenceEquals(DotBrush, brush)) { DotBrush = brush; Fire(nameof(DotBrush)); }
        if (Note != note) { Note = note; Fire(nameof(Note)); Fire(nameof(HasNote)); }
        var gaveUp = status?.Note.Code == StatusNoteCode.GaveUp;
        if (IsGaveUp != gaveUp) { IsGaveUp = gaveUp; Fire(nameof(IsGaveUp)); }
        // Localized constants recomputed so a language hot-swap refreshes chips/labels
        // (the values only change when CurrentUICulture does).
        var badge = Strings.HostingBadgeSession;
        if (ModeBadge != badge) { ModeBadge = badge; Fire(nameof(ModeBadge)); }
        var host = Strings.HostingHostBoard;
        if (HostName != host) { HostName = host; Fire(nameof(HostName)); }
        var actionGlyph = hostRunning ? StopGlyph : PlayGlyph;
        if (HostActionGlyph != actionGlyph) { HostActionGlyph = actionGlyph; Fire(nameof(HostActionGlyph)); }
        var actionLabel = HostingSupported ? Strings.T(hostRunning ? "Hosting.Stop" : "Hosting.Start") : HostingUnsupportedReason!;
        if (HostActionLabel != actionLabel) { HostActionLabel = actionLabel; Fire(nameof(HostActionLabel)); }
    }

    /* pin 态变化(RenderRows 时对齐 PinStore):值变了才发通知,行卡上的 pin 字形跟随显隐 */
    public void SetPinned(bool pinned)
    {
        if (IsPinned == pinned) return;
        IsPinned = pinned;
        Fire(nameof(IsPinned));
    }

    /* 内嵌终端槽:每张卡自己的槽位——open = 卡下展开终端,host = 终端控件。
     * 同一控件实例不能挂两个可视父:ItemsSource 换装前后由 MainWindow 先 SetTerm(null) 清场再回填。 */
    public void SetTerm(Avalonia.Controls.Control? host, bool open)
    {
        if (!ReferenceEquals(TermHost, host)) { TermHost = host; Fire(nameof(TermHost)); }
        if (TermOpen != open) { TermOpen = open; Fire(nameof(TermOpen)); }
    }

    public bool TermOpen { get; private set; }
    public Avalonia.Controls.Control? TermHost { get; private set; }

    void Apply(ItemStatus? status)
    {
        (Glyph, DotBrush) = Shape(status);
        Note = Render(status);
    }

    /* Core speaks codes; the row displays adapter-rendered text. */
    static string? Render(ItemStatus? status) => status is null ? null : StatusText.Text(status.Note);

    static (string Glyph, IBrush Brush) Shape(ItemStatus? status) => status?.Running switch
    {
        true => ("\uE73E", OnBrush),
        false => ("\uE711", OffBrush),
        _ => ("\uE946", OffBrush),
    };

    void Fire(string name) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/* Overview-page row (the hosting nav page): one hosted entry = mode badge + host
 * name + state (GAVE UP red) + restart count + start/stop + tail slot. The same
 * in-place INPC discipline as ItemRow - the page re-renders only on enter / structure /
 * language; ticks call Update. Tail text: the engine buffer dies with the child
 * (Tail(id) = null after exit), so the VM caches the last capture and shows the final
 * lines - a stopped entry keeps its recent tail instead of blanking out. */
public sealed class HostingRow : INotifyPropertyChanged
{
    /// <summary>Display cap for the tail slot: the last N captured lines (the ring keeps
    /// 32KB; the slot shows the end, which is what "tail" means).</summary>
    public const int TailLines = 20;

    public HostingRow(FlatItem item) => Item = item;

    public FlatItem Item { get; }
    public string Id => Item.Id;
    public string Name => Item.Name;

    public string ModeBadge { get; private set; } = "";
    public string HostName { get; private set; } = "";
    public string StateText { get; private set; } = "";
    public bool IsGaveUp { get; private set; }
    public string? RestartText { get; private set; }
    public bool HasRestarts => !string.IsNullOrEmpty(RestartText);
    public string ActionGlyph { get; private set; } = "";
    public string ActionLabel { get; private set; } = "";
    public bool TailOpen { get; private set; }
    public string TailText { get; private set; } = "";
    public bool HasTail => !string.IsNullOrEmpty(TailText);

    // Capability facts, shared with the main-panel card (ItemRow): false = the page's
    // start/stop and tail buttons are disabled and the action label states the reason
    public bool HostingSupported => ItemRow.HostingSupportedOnThisPlatform;
    public string? HostingUnsupportedReason => ItemRow.HostingUnsupportedReasonText;

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Update(ItemStatus? status, bool running, int restartCount)
    {
        Set(status is null ? Strings.HostingNotStarted : StatusText.Text(status.Note),
            status?.Note.Code == StatusNoteCode.GaveUp,
            running,
            restartCount > 0 ? Strings.T("Hosting.Restarts", restartCount) : null,
            Strings.HostingBadgeSession, Strings.HostingHostBoard);
    }

    void Set(string state, bool gaveUp, bool running, string? restarts, string badge, string host)
    {
        if (StateText != state) { StateText = state; Fire(nameof(StateText)); }
        if (IsGaveUp != gaveUp) { IsGaveUp = gaveUp; Fire(nameof(IsGaveUp)); }
        if (RestartText != restarts) { RestartText = restarts; Fire(nameof(RestartText)); Fire(nameof(HasRestarts)); }
        if (ModeBadge != badge) { ModeBadge = badge; Fire(nameof(ModeBadge)); }
        if (HostName != host) { HostName = host; Fire(nameof(HostName)); }
        var glyph = running ? ItemRow.StopGlyph : ItemRow.PlayGlyph;
        if (ActionGlyph != glyph) { ActionGlyph = glyph; Fire(nameof(ActionGlyph)); }
        var label = HostingSupported ? Strings.T(running ? "Hosting.Stop" : "Hosting.Start") : HostingUnsupportedReason!;
        if (ActionLabel != label) { ActionLabel = label; Fire(nameof(ActionLabel)); }
    }

    public void SetTail(bool open)
    {
        if (TailOpen == open) return;
        TailOpen = open;
        Fire(nameof(TailOpen));
    }

    /// <summary>null keeps the cache (entry exited / nothing captured yet); a capture is
    /// trimmed to the last TailLines lines for display.</summary>
    public void SetTailText(string? captured)
    {
        if (captured is null) return;
        var text = TrimTail(captured);
        if (TailText != text) { TailText = text; Fire(nameof(TailText)); Fire(nameof(HasTail)); }
    }

    internal static string TrimTail(string captured)
    {
        // keep the LAST TailLines lines; a trailing newline (the common case) must not
        // create a phantom empty final line
        var body = captured.EndsWith('\n') ? captured[..^1] : captured;
        var start = 0;
        var seen = 0;
        for (var i = body.Length - 1; i >= 0; i--)
        {
            if (body[i] != '\n') continue;
            seen++;
            if (seen == TailLines) { start = i + 1; break; }
        }
        return body[start..];
    }

    void Fire(string name) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
