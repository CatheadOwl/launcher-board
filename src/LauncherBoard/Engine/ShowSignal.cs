using System.IO.Pipes;

namespace LauncherBoard.Engine;

/* Show signal: a second board instance (same profile) pings the running one and leaves,
 * the running one shows its panel. One named pipe carries it: one connection = one ping,
 * no payload. Named EventWaitHandle used to carry this signal but exists on Windows only
 * (the Unix runtimes throw PlatformNotSupportedException for named events), while named
 * pipes have implementations on every supported platform - so both sides of the signal
 * share one mechanism and the adapter carries no OS branch. The pipe name follows the
 * Mutex profile-suffix convention (AppConfig.ShowEventName), so dev/release boards
 * coexist without crosstalk. Transport only: the caller decides what "show" means.
 *
 * Transport note: on Unix a ping that queues behind a ping still being handled dies
 * with the old listener when the loop re-creates the server. Harmless here - the panel
 * showed for the first ping and showing is idempotent - so the loop stays
 * one-instance-at-a-time instead of growing an acknowledgement protocol. */
public static class ShowSignal
{
    /// <summary>Board side: accept loop, each connection invokes show once. Runs until
    /// cancelled; a broken connection is dropped and the loop keeps serving.</summary>
    public static async Task ServeAsync(string pipeName, Action show, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                server.Dispose();
                server = null;
                show();
            }
            catch (OperationCanceledException) { break; }
            catch
            {
                // Listen-socket style setback (HostingBridge precedent): a bad pipe name must not spin hot
                try { await Task.Delay(500, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
            }
            finally
            {
                server?.Dispose();
            }
        }
    }

    /// <summary>
    /// Launcher side (second instance): connect and hang up = one ping. Throws when no
    /// board answers within the timeout - the caller decides whether that matters.
    /// </summary>
    public static void Ping(string pipeName, int timeoutMs = 2000)
    {
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
        client.Connect(timeoutMs);
    }
}
