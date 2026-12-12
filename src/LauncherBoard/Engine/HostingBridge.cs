using System.IO.Pipes;
using LauncherBoard.Model;

namespace LauncherBoard.Engine;

/* Hosting control bridge: the hosting runtime state lives only in the board
 * process (kill-on-close jobs die with their owning handle; the board's HostRunner is the
 * sole holder), so external clients - the CLI verb family - FORWARD commands over a named
 * pipe instead of spawning anything locally. Transport + dispatch live here in Engine
 * (the verb dispatch IS the hosting use-case face, not an adapter semantic); App supplies
 * the runner/store instances and hosts the server loop; the CLI edge only maps the reply
 * to exit codes.
 *
 * Protocol (agent-facing, ASCII, one line each way):
 *   request:  "start <group/name>" | "stop <group/name>" | "restart <group/name>"
 *   reply:    "ok" | "err <reason>"
 * Pipe name follows the Mutex/ShowEvent profile-suffix convention, so dev/release boards
 * coexist without crosstalk. */

public static class HostingBridge
{
    /// <summary>Pipe name for a profile (pure, probed): Local\launcher-board.hosting[.&lt;profile&gt;].</summary>
    public static string PipeNameFor(string? profile) => @"Local\launcher-board.hosting" + (profile is { } p ? $".{p}" : "");

    /// <summary>Convenience overload for the board wiring (App passes its live store).</summary>
    public static string Handle(IHostRunner runner, ConfigStore store, string command) =>
        Handle(runner, store.Get, command);

    /// <summary>
    /// Verb dispatch (the use-case face): resolve the id against a live manifest snapshot,
    /// guard hosting-declared, route to the runner. Restart = stop + start (Start resets a
    /// GAVE UP limiter - the reset-failed twin). Never throws - every outcome is a reply.
    /// The snapshot seam (not a hard ConfigStore reference) keeps the dispatch probeable;
    /// hostingSupported is the same kind of seam for the platform fact (null = the live
    /// PlatformCapabilities.Hosting), so the dispatch table can be probed on any OS.
    /// </summary>
    public static string Handle(IHostRunner runner,
        Func<(Settings Settings, IReadOnlyList<FlatItem> Items, IReadOnlyList<Failure> Errors)> snapshot,
        string command, bool? hostingSupported = null)
    {
        var parts = command.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || parts[1].Trim().Length == 0)
            return "err usage: hosting start|stop|restart <group/name>";
        var verb = parts[0].ToLowerInvariant();
        var id = parts[1].Trim();
        if (verb is not ("start" or "stop" or "restart"))
            return $"err unknown verb '{parts[0]}' (start|stop|restart)";
        // Capability refusal is the platform's answer, not the entry's: it comes before
        // any id lookup, so a board without hosting can never answer "ok" to a start
        if (!(hostingSupported ?? PlatformCapabilities.Hosting))
            return "err " + new StatusNote(StatusNoteCode.HostingUnsupported).Describe();

        var (settings, items, _) = snapshot();
        var item = EntryAddressing.Resolve(items, id); // uuid or alias, one law
        if (item is null) return $"err entry '{id}' not found";
        var key = item.Id; // runner state rides the stable uuid - a rename never detaches it
        if (item.Hosting is null) return $"err entry '{id}' has no hosting declaration";
        if (!item.Enabled) return $"err entry '{id}' is disabled";

        switch (verb)
        {
            case "start":
                if (runner.IsRunning(key)) return $"err '{id}' is already running";
                runner.Start(item, settings);
                return "ok";
            case "stop":
                if (!runner.IsRunning(key)) return $"err '{id}' is not running";
                runner.StopAsync(key).Wait(3000); // TerminateJobObject sweep, 2ms - 3s belt
                return "ok";
            default: // restart
                if (runner.IsRunning(key)) runner.StopAsync(key).Wait(3000);
                runner.Start(item, settings); // resets the limiter window (manual path)
                return "ok";
        }
    }

    /// <summary>
    /// Accept loop for the board side: one connection = one command = one reply line, then
    /// the client hangs up. Runs until cancelled; failures inside a connection answer err
    /// and keep the server alive (a bad client must not kill the bridge).
    /// </summary>
    public static async Task ServeAsync(string pipeName, Func<string, string> handle, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                using (server)
                {
                    using var reader = new StreamReader(server);
                    using var writer = new StreamWriter(server) { AutoFlush = true, NewLine = "\n" };
                    var command = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    if (command is null) continue; // client hung up before speaking: next connection
                    var reply = handle(command);
                    await writer.WriteLineAsync(reply).ConfigureAwait(false);
                }
                server = null;
            }
            catch (OperationCanceledException) { break; }
            catch
            {
                // Listen-socket style setback: brief pause so a broken pipe name does not spin hot
                try { await Task.Delay(500, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
            }
        }
    }

    /// <summary>
    /// Client side (CLI): send one command, read one reply. Null = nobody answered the pipe
    /// (board not running) - the caller maps that to its own refusal semantics.
    /// </summary>
    public static (bool Ok, string Reply)? Call(string pipeName, string command, int timeoutMs = 2000)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
            client.Connect(timeoutMs); // throws TimeoutException when the board is not running
            using var reader = new StreamReader(client);
            using var writer = new StreamWriter(client) { AutoFlush = true, NewLine = "\n" };
            writer.WriteLine(command);
            var reply = reader.ReadLine();
            if (reply is null) return (false, "err empty reply from board");
            return reply.StartsWith("ok", StringComparison.Ordinal) ? (true, reply) : (false, reply);
        }
        catch (TimeoutException)
        {
            return null;
        }
        catch (Exception e)
        {
            return (false, $"err bridge call failed (detail: {e.Message})");
        }
    }
}
