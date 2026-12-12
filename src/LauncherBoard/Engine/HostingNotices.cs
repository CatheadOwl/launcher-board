namespace LauncherBoard.Engine;

/* Notice sequencing, pure core (probed): turns the HostRunner StateChanged
 * stream into the two notice moments the PRD wants on screen - a crash followed by
 * a successful respawn (light) and the restart limiter giving up (strong). The
 * sequencer owns the "restart-pending" arming so a plain first HostRunning never
 * notifies; the adapter (App wiring + UI.HostingNotifier) owns rendering, the mute
 * gate, and the actual toast - swapping the toast base never touches
 * this file.
 *
 * Out of scope by PRD wording: StartFailed never notifies (a manual start's
 * feedback is the in-page state; a respawn that fails to spawn lands as StartFailed
 * too - the sequencer names only restart-success and gave-up). */

public enum HostingNoticeKind { Restarted, GaveUp }

public sealed class HostingNotices
{
    readonly HashSet<string> _restartArmed = new(StringComparer.Ordinal);

    /// <summary>Feed one StateChanged code; the return value = the notice this event
    /// completes (null = nothing to say). HostRestarting arms, the next HostRunning
    /// fires Restarted, GaveUp fires directly; every other code disarms - a stop or
    /// a clean exit while a restart was pending ends the story without telling it.</summary>
    public HostingNoticeKind? Feed(string id, StatusNoteCode code)
    {
        switch (code)
        {
            case StatusNoteCode.HostRestarting:
                _restartArmed.Add(id);
                return null;
            case StatusNoteCode.HostRunning:
                return _restartArmed.Remove(id) ? HostingNoticeKind.Restarted : null;
            case StatusNoteCode.GaveUp:
                _restartArmed.Remove(id);
                return HostingNoticeKind.GaveUp;
            default:
                _restartArmed.Remove(id);
                return null;
        }
    }
}
