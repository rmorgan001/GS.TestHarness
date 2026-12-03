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

using System.Text;
using System.Text.RegularExpressions;

namespace GS.TestHarness.Engine.Checks;

/// <summary>
/// Tier 2 for a lost connection ({group}.CommunicationLost) and for calls that never answered (Performance.Hangs):
/// the tier 1 checks involved are run again, narrowed to the members concerned (<see cref="CheckContext.ReplayAsync"/>),
/// to see whether it happens again and at which call, and those members' code is reviewed. The replayed checks' own
/// findings aren't kept: tier 1 made them already. Both can take the server down, so they run after the other diagnoses.
/// </summary>
public static partial class AreaDiagnostics
{
    public const string LostConnection = "LostConnection";
    public const string Hangs = "Hangs";

    /// <summary>Lines that can keep a call from coming back.</summary>
    private const string Waits = @"\bwhile\s*\(|\.Wait\(|\.Result\b|WaitOne|WaitAll|WaitAny|\block\s*\(|Thread\.Sleep|ReadLine|\bReceive\w*\(";

    /// <summary>Lines that can take the whole server down: work whose exception nobody catches, or an exit.</summary>
    private const string Fatal = @"async\s+void|new\s+Thread\b|ThreadPool\.|Task\.Run|Environment\.(Exit|FailFast)|Application\.Exit|\bthrow\b";

    /// <summary>The group with this name, if its checks can be run again inside a diagnosis.</summary>
    private static ICheckGroup? Replayable(string name)
        => TestRunner.Groups.FirstOrDefault(g => g.Name == name && g is not (DiagnoseChecks or ConformUChecks or PerformanceChecks or DisconnectedChecks));

    /// <summary>The members' lines that match <paramref name="pattern"/>; <paramref name="at"/> is where to start looking.</summary>
    private static string Review(CheckContext ctx, IEnumerable<string> members, string pattern, string looksFor, out SourceLine? at)
    {
        at = null;
        var text = new StringBuilder();
        foreach (var member in members)
        {
            if (Code(ctx, member) is not { } body) continue;
            var lines = Lines(body, pattern, comments: false);
            text.AppendLine($"Code reviewed, {member} ({body[0].Location}): " + (lines.Count == 0 ? $"no {looksFor} in it (look in what it calls)." : $"{looksFor}:"));
            if (lines.Count > 0) text.AppendLine(Quote(lines.Take(5)));
            at ??= lines.FirstOrDefault() ?? body[0];
        }
        if (text.Length == 0) text.AppendLine(ctx.Locator.RootOf(ctx.Target.Codebase) is null ? NoSource(ctx) : "Code not reviewed: the members weren't found in the source.");
        return text.ToString().TrimEnd();
    }

    /// <summary>The call that was in flight, as recorded with a lost device ("Call: Tracking = False"), or null.</summary>
    private static string? CallIn(string? diagnostics)
        => Regex.Match(diagnostics ?? "", @"^Call: (.+?)\r?$", RegexOptions.Multiline) is { Success: true } m ? m.Groups[1].Value : null;

    // ---------- A lost connection ----------

    private static async Task LostConnectionAsync(CheckContext ctx, List<CheckResult> found, string said)
    {
        const string id = LostConnection;
        var lost = found.FirstOrDefault();
        if (lost is null || ctx.FollowsUp is not { } from || Replayable(lost.Member) is not { } group)
        {
            ctx.Report(id, "Connected", Outcome.Error,
                "The lost connection can't be tried again: the run followed up doesn't name checks that can be run again here.", expected: said);
            return;
        }

        // Narrowed to the member in flight (recorded with the loss) and the one checked just before it. An older report
        // has no record of the call, and the finding before may be from another section: then the whole group runs again.
        var inFlight = CallIn(lost.Actual) is { } call ? Regex.Match(call, @"^\w+").Value : null;
        var before = from.Results.TakeWhile(r => r.Id != lost.Id).LastOrDefault(r => r.Group == group.Name)?.Member;
        List<string> members = inFlight is null ? [] : [.. new[] { before, inFlight }.OfType<string>().Where(x => x.Length > 0).Distinct()];
        var member = inFlight ?? before ?? group.Name;
        var which = members.Count > 0 ? List(members) : "every member";

        var replay = await ctx.ReplayAsync(group, members.Count > 0 ? members : null);
        if (replay.Skipped is { } why)
        {
            ctx.Report(id, member, Outcome.Skipped, $"The {group.Name} checks couldn't be run again: {why}.", expected: said);
            return;
        }

        var reviewed = members.Count > 0 ? members : [.. new[] { before }.OfType<string>()];
        var review = Review(ctx, reviewed, Fatal, "lines that could end the server", out var at);
        var actual = new StringBuilder($"Ran the {group.Name} checks again for {which}.\n");
        if (replay.Found.LastOrDefault() is { } last) actual.AppendLine($"Last check finished: {last.Id} ({last.Outcome}): {last.Message}");
        if (replay.Lost is { } again) actual.AppendLine(again.Diagnostics);
        actual.Append(review);
        var expected = said + "\n\nExpected: every call answers, with a value or an ASCOM error, and the server keeps running.";

        if (replay.Lost is null)
        {
            ctx.Report(id, member, Outcome.Info,
                $"The device wasn't lost this time: the {group.Name} checks for {which} ran and the server kept answering. It may be intermittent, " +
                "depend on what the whole group did first, or be fixed since.",
                expected: expected, actual: actual.ToString());
            return;
        }

        var failed = CallIn(replay.Lost.Diagnostics) ?? "a call";
        ctx.Report(id, member, Outcome.Fail, $"The device was lost again running the {group.Name} checks for {which}, at: {failed}.",
            expected: expected, actual: actual.ToString(),
            fix: $"The server stops, or stops answering, at or just before {failed}. Read its log (and for COM the Windows event log) for the " +
                 $"unhandled exception at this time{(at is null ? "" : $", starting at {at.Location}")}. Catch errors on every thread the member " +
                 "starts, and give the client an ASCOM exception instead of letting the process end.");
        // The device is gone: the run stops here, as in any other check.
        throw replay.Lost;
    }

    // ---------- Calls that never answered ----------

    private static async Task HangsAsync(CheckContext ctx, string said)
    {
        const string id = Hangs;
        const string all = "all members";
        var earlier = ctx.FollowsUp?.Results.Where(PerformanceChecks.IsHang).ToList() ?? [];
        if (earlier.Count == 0)
        {
            ctx.Report(id, all, Outcome.Error, "The run followed up doesn't say which calls never answered, so none can be tried again.", expected: said);
            return;
        }

        var actual = new StringBuilder();
        var hung = new List<CheckResult>();
        var ran = new List<string>();
        CommunicationLostException? lost = null;
        foreach (var g in earlier.GroupBy(r => r.Group))
        {
            var members = g.Select(r => r.Member).Distinct().ToList();
            if (Replayable(g.Key) is not { } group)
            {
                actual.AppendLine($"{g.Key} ({List(members)}): these checks can't be run again here.");
                continue;
            }
            var replay = await ctx.ReplayAsync(group, members);
            if (replay.Skipped is { } why)
            {
                actual.AppendLine($"{g.Key} ({List(members)}): not run again: {why}.");
                continue;
            }
            ran.AddRange(members);
            var again = replay.Found.Where(PerformanceChecks.IsHang).ToList();
            hung.AddRange(again);
            actual.AppendLine($"{g.Key} ({List(members)}): ran again, {(again.Count == 0 ? "no check timed out" : $"{again.Count} call(s) never answered")}.");
            foreach (var r in again) actual.AppendLine($"  {r.Id}: {r.Message}");
            if (replay.Lost is { } gone)
            {
                actual.AppendLine(gone.Diagnostics);
                lost = gone;
                break;
            }
        }

        var stuck = hung.Select(r => r.Member).Distinct().ToList();
        var look = stuck.Count > 0 ? stuck : [.. earlier.Select(r => r.Member).Distinct().Take(5)];
        actual.Append(Review(ctx, look, Waits, "waits and loops", out var at));
        var expected = said + $"\n\nExpected: every call answers, with a value or an error, within {ctx.Options.CallTimeoutSeconds} s.";

        if (stuck.Count > 0)
            ctx.Report(id, all, Outcome.Fail, $"Hung again: {List(stuck)} didn't answer within {ctx.Options.CallTimeoutSeconds} s.",
                expected: expected, actual: actual.ToString(),
                fix: $"Bound every wait in {List(stuck)}{(at is null ? "" : $" (start at {at.Location})")}: give serial reads, locks and wait loops a " +
                     "timeout, and raise an ASCOM exception when it passes.");
        else if (lost is not null)
            ctx.Report(id, all, Outcome.Error, "The device was lost while the checks that hung were being run again (see Actual).",
                expected: expected, actual: actual.ToString());
        else if (ran.Count > 0)
            ctx.Report(id, all, Outcome.Info,
                $"Nothing hung this time running the checks for {List(ran.Distinct())} again. It may be intermittent, depend on the mount's state then, or be fixed since.",
                expected: expected, actual: actual.ToString());
        else
            ctx.Report(id, all, Outcome.Skipped, "None of the calls that hung could be tried again (see Actual).", expected: expected, actual: actual.ToString());

        if (lost is not null) throw lost;
    }
}
