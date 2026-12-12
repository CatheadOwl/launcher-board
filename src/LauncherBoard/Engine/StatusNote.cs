namespace LauncherBoard.Engine;

/* Status notes speak codes too, like Failure -
 * but a status note is not a failure, so it gets its own code enum and record rather
 * than being stuffed into FailureCode. Language is an adapter property: the UI renders
 * its own text from the code (UI/StatusText); Arg/Detail carry data and foreign text
 * (ports, names, exception messages) the core does not own. */
public enum StatusNoteCode
{
    // StatusService probe outcomes
    NotConfigured,      // item has no status block
    PortUp,             // Arg = port
    PortDown,           // Arg = port
    ProcessUp,          // Arg = process name
    ProcessDown,        // Arg = process name
    CmdlineUp,          // Arg = "name *cmdline*"
    CmdlineDown,        // Arg = "name *cmdline*"
    TasklistFailed,
    CimFailed,
    ProbeError,         // Detail = exception message

    // EmbedRunner lifecycle (events, not polled)
    Starting,
    EmbedRunning,
    Exited,             // Arg = exit code text when nonzero (0x-prefixed for NTSTATUS)
    Stopped,
    StartFailed,        // Detail = exception message (foreign text, secondary field)

    // HostRunner lifecycle (startup hosting)
    HostRunning,        // hosted headless child, alive
    HostRestarting,     // crashed, auto-restart inside the rolling window
    GaveUp,             // restart limit exhausted - terminal state, manual start resets
    JobAssignFailed,    // degraded: alive but no kill-on-close backstop (nested-job envs)

    // Platform capability refusals (the Unsupported* stations speak, never no-op)
    EmbedUnsupported,   // embedded terminal has no implementation on this platform
    HostingUnsupported, // startup hosting has no implementation on this platform
}

public sealed record StatusNote(StatusNoteCode Code, string? Arg = null, string? Detail = null)
{
    /* Developer-facing English, Failure.Describe() precedent (CLI / logs / diagnostics). */
    public string Describe() => Code switch
    {
        StatusNoteCode.NotConfigured => "no status configured",
        StatusNoteCode.PortUp => $"port {Arg} listening",
        StatusNoteCode.PortDown => $"port {Arg} not responding",
        StatusNoteCode.ProcessUp => $"'{Arg}' running",
        StatusNoteCode.ProcessDown => $"'{Arg}' not running",
        StatusNoteCode.CmdlineUp => $"{Arg} running",
        StatusNoteCode.CmdlineDown => $"{Arg} not running",
        StatusNoteCode.TasklistFailed => "tasklist probe failed",
        StatusNoteCode.CimFailed => "CIM probe failed",
        StatusNoteCode.ProbeError => $"probe failed (detail: {Detail})",
        StatusNoteCode.Starting => "starting",
        StatusNoteCode.EmbedRunning => "embedded, running",
        StatusNoteCode.Exited => Arg is null ? "exited" : $"exited (code {Arg})",
        StatusNoteCode.Stopped => "stopped",
        StatusNoteCode.StartFailed => $"start failed (detail: {Detail})",
        StatusNoteCode.HostRunning => "hosted, running",
        StatusNoteCode.HostRestarting => "crashed, restarting inside the limit window",
        StatusNoteCode.GaveUp => "restart limit exhausted, gave up (manual start resets)",
        StatusNoteCode.JobAssignFailed => "job-object assignment failed, kill-on-close backstop disabled (nested-job environment?)",
        StatusNoteCode.EmbedUnsupported => "embedded terminal is not available on this platform",
        StatusNoteCode.HostingUnsupported => "startup hosting is not available on this platform",
        _ => Code.ToString(),
    };
}
