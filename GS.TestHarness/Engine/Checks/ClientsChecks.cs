/* Copyright(C) 2026  Rob Morgan (robert.morgan.e@gmail.com)

    This program is free software: you can redistribute it and/or modify
    it under the terms of the GNU General Public License as published
    by the Free Software Foundation, either version 3 of the License, or
    (at your option) any later version.

    This program is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with this program.  If not, see <https://www.gnu.org/licenses/>.
 */

using System.Diagnostics;
using ASCOM.Common.DeviceInterfaces;

namespace GS.TestHarness.Engine.Checks;

/// <summary>
/// Several clients at once (extended): one disconnecting mustn't cut off another; reads from several clients in
/// parallel all answer correctly; and connecting and disconnecting quickly, over and over, leaves no trouble.
/// The run's own client stays connected throughout.
/// </summary>
public sealed class ClientsChecks : ICheckGroup
{
    public string Name => "Clients";
    public string Description => "Extended: two more clients connect and one disconnects (the other must keep working), parallel reads from four clients, ten quick connect/disconnect cycles, a Disconnect from a client that never connected or that disconnects twice, and a client released without Disconnect.";

    public string? SkipReason(CheckContext ctx)
        => !ctx.Options.Extended ? "extended checks are turned off for this run"
            : ctx.OpenSession is null ? "another client can't be opened here" : null;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public async Task RunAsync(CheckContext ctx)
    {
        await TwoClientsAsync(ctx);
        await ParallelReadsAsync(ctx);
        await ConnectCyclesAsync(ctx);
        await UnbalancedDisconnectsAsync(ctx);
        await ReleaseWithoutDisconnectAsync(ctx);
        await ConnectedMeansAnswersAsync(ctx);
    }

    /// <summary>
    /// A client that joins a device another client already holds, and reads Connected true without ever connecting itself:
    /// its calls must be answered. (A driver bug seen in the wild: Connected reads true, but every call is refused until
    /// the client sets Connected = true, even to the value it already reads.)
    /// </summary>
    private static async Task ConnectedMeansAnswersAsync(CheckContext ctx)
    {
        ITelescopeSession? s = null;
        try
        {
            s = await ctx.OpenSession!();
            var connected = await Try(() => s.RunAsync(t => t.Connected, Timeout));
            if (connected.Error is not null)
            {
                ctx.Report("ConnectedMeansAnswers", "Connected", Outcome.Fail, "A client that hadn't connected couldn't read Connected.",
                    actual: AscomError.Describe(connected.Error), fix: "Connected must always be readable, by every client.",
                    sourceMember: "Connected");
                return;
            }
            if (!connected.Value)
            {
                ctx.Report("ConnectedMeansAnswers", "Connected", Outcome.Info,
                    "A client that hadn't connected reads Connected false (its own state): nothing to check.",
                    expected: "if Connected reads true, calls are answered", actual: "Connected false");
                return;
            }
            var ra = await Try(() => s.RunAsync(t => t.RightAscension, Timeout));
            var ok = ra.Error is null;
            string? workaround = null;
            if (!ok)
            {
                // Does setting Connected to the value it already reads put it right?
                var set = await Try(() => s.RunAsync(t => { t.Connected = true; return true; }, Timeout));
                var again = set.Error is null ? await Try(() => s.RunAsync(t => t.RightAscension, Timeout)) : (default, set.Error);
                workaround = again.Error is null ? "after Connected = true was set (to the value it already read), the call was answered"
                    : $"setting Connected = true didn't help either: {AscomError.Describe(again.Error)}";
            }
            ctx.Report("ConnectedMeansAnswers", "Connected", ok ? Outcome.Pass : Outcome.Fail,
                ok ? "A client that never connected itself reads Connected true and its calls are answered."
                    : "A client that never connected itself reads Connected true, but its calls are refused until it sets Connected = true.",
                expected: "Connected true means calls are answered",
                actual: ok ? $"Connected true; RightAscension {CheckContext.Show(ra.Value)}"
                    : $"Connected true; RightAscension: {AscomError.Describe(ra.Error!)}; {workaround}",
                fix: "Connected and the members must agree: a client that reads Connected true must be able to call the device. " +
                     "Either answer calls from every client while the hardware is connected, or report Connected false for a " +
                     "client that hasn't connected itself.",
                sourceMember: "Connected");
        }
        catch (Exception ex)
        {
            ctx.Report("ConnectedMeansAnswers", "Connected", Outcome.Error, $"Couldn't set up another client: {AscomError.Describe(ex)}");
        }
        finally
        {
            if (s is not null) await ReleaseClientAsync(ctx, s);
        }
    }

    /// <summary>Whether the run's own client is still connected and answering, and what it said.</summary>
    private static async Task<(bool Ok, string Text)> MainClientAsync(CheckContext ctx)
    {
        var connected = await ctx.TryAsync(t => t.Connected);
        var ra = await ctx.TryAsync(t => t.RightAscension);
        var ok = connected is { Ok: true, Value: true } && ra.Ok;
        return (ok, $"Connected: {(connected.Ok ? connected.Value.ToString() : connected.ErrorText)}; " +
                    $"RightAscension: {(ra.Ok ? CheckContext.Show(ra.Value) : ra.ErrorText)}");
    }

    /// <summary>Puts the run's own client back if a check cut it off, so the next check starts from a known state.</summary>
    private static async Task RestoreMainClientAsync(CheckContext ctx)
    {
        if ((await MainClientAsync(ctx)).Ok) return;
        try { await ConnectAsync(ctx.Session); }
        catch { /* the next check reports it */ }
    }

    /// <summary>
    /// Disconnects that don't match a Connect. A device that counts its clients must count each client once: a client that
    /// never connected, or that disconnects twice, must not take away a connection that belongs to another client.
    /// </summary>
    private static async Task UnbalancedDisconnectsAsync(CheckContext ctx)
    {
        ITelescopeSession? s = null;
        try
        {
            s = await ctx.OpenSession!();

            // 1. Disconnect from a client that never connected.
            var never = await Try(() => s.RunAsync(t => { t.Disconnect(); return true; }, Timeout));
            var main = await MainClientAsync(ctx);
            ctx.Report("DisconnectNeverConnected", "Disconnect", main.Ok ? Outcome.Pass : Outcome.Fail,
                main.Ok ? "A client that never connected called Disconnect: the run's own client was not affected."
                    : "A client that never connected called Disconnect, and the run's own client was cut off.",
                expected: "the run's own client still Connected and answering",
                actual: main.Text + (never.Error is null ? "" : $"; the Disconnect itself raised: {AscomError.Describe(never.Error)}"),
                fix: "Disconnect from a client that isn't connected must do nothing. Only remove a client's connection if that " +
                     "client holds one; don't just decrement a counter.",
                sourceMember: "Disconnect", sourcePatterns: ["SetConnected", "clientKey"]);
            await RestoreMainClientAsync(ctx);

            // 2. Connect once, Disconnect twice.
            await ConnectAsync(s);
            await s.RunAsync(t => t.Disconnect(), Timeout);
            var second = await Try(() => s.RunAsync(t => { t.Disconnect(); return true; }, Timeout));
            main = await MainClientAsync(ctx);
            ctx.Report("DisconnectTwice", "Disconnect", main.Ok ? Outcome.Pass : Outcome.Fail,
                main.Ok ? "A client that disconnected twice left the run's own client connected and answering."
                    : "A client that disconnected twice took the run's own connection with it.",
                expected: "the run's own client still Connected and answering",
                actual: main.Text + (second.Error is null ? "" : $"; the second Disconnect raised: {AscomError.Describe(second.Error)}"),
                fix: "A second Disconnect from the same client must do nothing. Count each client once: the first Disconnect " +
                     "removes its connection and a repeat finds none to remove.",
                sourceMember: "Disconnect", sourcePatterns: ["SetConnected", "clientKey"]);
            await RestoreMainClientAsync(ctx);
        }
        catch (Exception ex)
        {
            ctx.Report("DisconnectTwice", "Disconnect", Outcome.Error, $"Couldn't set up another client: {AscomError.Describe(ex)}");
        }
        finally
        {
            if (s is not null) await ReleaseClientAsync(ctx, s);
        }
    }

    /// <summary>
    /// A client that goes away without calling Disconnect (its program crashed, or it just let go of the driver). The
    /// device must carry on for the other clients; it should also drop that client's connection.
    /// </summary>
    private static async Task ReleaseWithoutDisconnectAsync(CheckContext ctx)
    {
        ITelescopeSession? r = null;
        try
        {
            r = await ctx.OpenSession!();
            await ConnectAsync(r);
            // This client never disconnects: a device that counts clients still holds its connection afterwards.
            ctx.Facts["ReleasedWithoutDisconnect"] = true;
            var gone = r;
            r = null;
            try { await gone.DisposeAsync(); }
            catch (Exception ex)
            {
                ctx.Report("Cleanup", "Disconnect", Outcome.Error,
                    $"An extra client could not be released: {AscomError.Describe(ex)}. A connection may still be active.",
                    actual: ex.ToString(), fix: "Check the driver's connection count and log; cleanup must disconnect and release every client.");
            }
            var main = await MainClientAsync(ctx);
            ctx.Report("ReleaseWithoutDisconnect", "Disconnect", main.Ok ? Outcome.Pass : Outcome.Fail,
                main.Ok ? "A client released without Disconnect left the run's own client connected and answering."
                    : "A client released without calling Disconnect took the run's own connection with it.",
                expected: "the run's own client still Connected and answering",
                actual: main.Text,
                fix: "When a client lets go of the driver without Disconnect, drop only that client's connection (in a COM " +
                     "server, when its object is released) and leave the other clients connected.",
                sourceMember: "Disconnect", sourcePatterns: ["SetConnected", "clientKey"]);
            await RestoreMainClientAsync(ctx);
        }
        catch (Exception ex)
        {
            ctx.Report("ReleaseWithoutDisconnect", "Connect", Outcome.Error, $"Couldn't set up another client: {AscomError.Describe(ex)}");
        }
        finally
        {
            if (r is not null) await ReleaseClientAsync(ctx, r);
        }
    }

    internal static async Task ConnectAsync(ITelescopeSession s)
    {
        await s.RunAsync(t => t.Connect(), Timeout);
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < Timeout && await s.RunAsync(t => t.Connecting, Timeout)) await Task.Delay(50);
    }

    internal static async Task DisconnectAsync(ITelescopeSession s)
        => await s.DisconnectClientAsync(Timeout);

    /// <summary>Client B and client C connect; B disconnects; C must still be connected and answering.</summary>
    private static async Task TwoClientsAsync(CheckContext ctx)
    {
        ITelescopeSession? b = null, c = null;
        try
        {
            b = await ctx.OpenSession!();
            c = await ctx.OpenSession!();
            await ConnectAsync(b);
            await ConnectAsync(c);
            await DisconnectAsync(b);
            // B has disconnected while C still holds the device. Connected reports the hardware state: in a hub it stays
            // true until every client has disconnected, and the ASCOM notes say a client that set it false and still reads
            // true is "not an error". So true is allowed here, and false (B's own state) is fine too. ConformU still reports
            // "The device disconnected without error but Connected Get returned True" when another client is connected.
            var own = await Try(() => b.RunAsync(t => t.Connected, Timeout));
            ctx.Report("DisconnectedClient.Connected", "Connected", own.Error is not null ? Outcome.Fail : own.Value ? Outcome.Info : Outcome.Pass,
                own.Error is not null ? "Reading Connected on a client that disconnected raised an error."
                    : own.Value ? "A client that disconnected reads Connected true while another client keeps the hardware connected: " +
                                  "allowed, since Connected reports the hardware state (in a hub it stays true until every client has " +
                                  "disconnected). ConformU reports this as an issue whenever another client is connected during its run: " +
                                  "close the other clients before running ConformU."
                    : "A client that disconnected reads Connected false while another client is still connected.",
                expected: "false (this client's state) or true (the hardware's, still connected by the other client): both are allowed",
                actual: own.Error is null ? own.Value.ToString() : AscomError.Describe(own.Error),
                fix: "Connected must stay readable after Disconnect(): it reports whether the hardware is connected.",
                sourceMember: "Connected");
            var connected = await Try(() => c.RunAsync(t => t.Connected, Timeout));
            var ra = await Try(() => c.RunAsync(t => t.RightAscension, Timeout));
            var ok = connected is (true, null) && ra.Error is null;
            ctx.Report("OneDisconnects", "Disconnect", ok ? Outcome.Pass : Outcome.Fail,
                ok ? "One client disconnecting left the other connected and answering."
                    : "When one client disconnected, another client was cut off too.",
                expected: "the other client still Connected and answering",
                actual: $"Connected: {(connected.Error is null ? connected.Value.ToString() : AscomError.Describe(connected.Error))}; " +
                        $"RightAscension: {(ra.Error is null ? CheckContext.Show(ra.Value) : AscomError.Describe(ra.Error))}",
                fix: "A device used by several clients must count its connections: Disconnect from one client may only " +
                     "disconnect the hardware when no other client is still connected.",
                sourceMember: "Disconnect", sourcePatterns: ["SetConnected", "clientKey"]);
        }
        catch (Exception ex)
        {
            ctx.Report("OneDisconnects", "Connect", Outcome.Error, $"Couldn't set up two more clients: {AscomError.Describe(ex)}");
        }
        finally
        {
            if (c is not null) await ReleaseClientAsync(ctx, c);
            if (b is not null) await ReleaseClientAsync(ctx, b);
        }
    }

    /// <summary>Four clients read at the same time; every read must answer, quickly, and the clients must agree.</summary>
    private static async Task ParallelReadsAsync(CheckContext ctx)
    {
        var sessions = new List<ITelescopeSession>();
        try
        {
            for (var i = 0; i < 4; i++)
            {
                var s = await ctx.OpenSession!();
                sessions.Add(s);
                await ConnectAsync(s);
            }
            var errors = new List<string>();
            var times = new List<double>();
            var ras = new List<double>();
            await Task.WhenAll(sessions.Select(async s =>
            {
                for (var n = 0; n < 10; n++)
                {
                    var watch = Stopwatch.StartNew();
                    try
                    {
                        var (ra, _, _, _) = await s.RunAsync(t => (t.RightAscension, t.Declination, t.Tracking, t.Slewing), Timeout);
                        lock (times) { times.Add(watch.Elapsed.TotalMilliseconds); ras.Add(ra); }
                    }
                    catch (Exception ex)
                    {
                        lock (errors) errors.Add(AscomError.Describe(ex));
                    }
                }
            }));
            var slowest = times.Count > 0 ? times.Max() : 0;
            var spread = ras.Count > 1 ? Math.Abs(Values.HoursDiff(ras.Max(), ras.Min())) * 3600 : 0;
            var outcome = errors.Count > 0 ? Outcome.Fail : slowest > 2000 || spread > 60 ? Outcome.Warning : Outcome.Pass;
            ctx.Report("ParallelReads", "RightAscension", outcome,
                errors.Count > 0 ? $"{errors.Count} of 40 parallel reads failed."
                    : $"40 parallel reads (4 clients) all answered; slowest {slowest:0} ms, RA spread {spread:0.0} s.",
                expected: "every read answers, within 2 s, with consistent values",
                actual: errors.Count > 0 ? string.Join("; ", errors.Distinct().Take(3)) : $"slowest {slowest:0} ms, average {times.Average():0} ms",
                fix: errors.Count > 0
                    ? "Reads from several clients at once must all succeed: protect shared state with a lock, and don't let one " +
                      "client's serial command interleave with another's."
                    : "Parallel reads are slow or disagree: look for a lock held across a serial round trip.",
                sourceMember: "RightAscension");
        }
        catch (Exception ex)
        {
            ctx.Report("ParallelReads", "RightAscension", Outcome.Error, $"Couldn't open four clients: {AscomError.Describe(ex)}");
        }
        finally
        {
            foreach (var s in sessions) await ReleaseClientAsync(ctx, s);
        }
    }

    /// <summary>Ten quick connect/disconnect cycles from one more client: no errors, Connected true each time.</summary>
    private static async Task ConnectCyclesAsync(CheckContext ctx)
    {
        ITelescopeSession? s = null;
        var problems = new List<string>();
        var watch = Stopwatch.StartNew();
        try
        {
            s = await ctx.OpenSession!();
            for (var i = 1; i <= 10; i++)
            {
                try
                {
                    await ConnectAsync(s);
                    if (!await s.RunAsync(t => t.Connected, Timeout)) problems.Add($"cycle {i}: Connected false after Connect");
                    await DisconnectAsync(s);
                }
                catch (Exception ex)
                {
                    problems.Add($"cycle {i}: {AscomError.Describe(ex)}");
                }
            }
            // The run's own client must have been unaffected.
            var main = await ctx.TryAsync(t => t.Connected);
            if (main is not { Ok: true, Value: true }) problems.Add("the run's own client was disconnected by the cycles");
        }
        catch (Exception ex)
        {
            problems.Add(AscomError.Describe(ex));
        }
        finally
        {
            if (s is not null) await ReleaseClientAsync(ctx, s);
        }
        ctx.Report("ConnectCycles", "Connect", problems.Count == 0 ? Outcome.Pass : Outcome.Fail,
            problems.Count == 0 ? $"10 connect/disconnect cycles worked ({watch.Elapsed.TotalSeconds:0.0} s)." : $"Connect/disconnect cycles had {problems.Count} problem(s).",
            actual: problems.Count == 0 ? null : string.Join("; ", problems.Take(4)),
            fix: "Connecting and disconnecting repeatedly must work every time and must not affect other clients. Check that " +
                 "Disconnect releases everything Connect set up (ports, timers, threads) and that the client count stays right.",
            sourceMember: "Connect");
    }

    private static async Task<(T Value, Exception? Error)> Try<T>(Func<Task<T>> call)
    {
        try { return (await call(), null); }
        catch (Exception ex) { return (default!, AscomError.Unwrap(ex)); }
    }

    internal static async Task ReleaseClientAsync(CheckContext ctx, ITelescopeSession session)
    {
        try { await session.ReleaseAsync(Timeout); }
        catch (Exception ex)
        {
            ctx.Report("Cleanup", "Disconnect", Outcome.Error,
                $"An extra client could not be released: {AscomError.Describe(ex)}. A connection may still be active.",
                actual: ex.ToString(), fix: "Check the driver's connection count and log; cleanup must disconnect and release every client.");
        }
    }
}
