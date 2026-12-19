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

namespace GS.TestHarness.Engine;

/// <summary>One prompt of a guided run: what the user was asked, when it was shown and when they said it was done (seconds into the run).</summary>
public sealed record LoadPromptRecord(string Text, string? Expect, double ShownSeconds, double? DoneSeconds)
{
    /// <summary>The user didn't say it was done in time, so what it was for isn't judged.</summary>
    public bool Missed => DoneSeconds is null;
}

/// <summary>A stretch in which one client's calls were failing, from its first failed call to its next good one (null: still failing at the end).</summary>
public sealed record LoadOutage(string Client, double StartSeconds, double? EndSeconds);

/// <summary>Asks the user to do something only a person can (unplug a lead, start exposures) and waits for them to say it's done.</summary>
public interface ILoadPrompter
{
    /// <summary>Shows <paramref name="text"/> and waits up to <paramref name="wait"/> for Done. True if the user said it was done.</summary>
    Task<bool> AskAsync(string text, TimeSpan wait, CancellationToken token);
}

/// <summary>Prompts at the console of <c>--run Load</c>: the text, then Enter when done. With no one to answer (input redirected), every prompt is missed.</summary>
public sealed class ConsolePrompter : ILoadPrompter
{
    public async Task<bool> AskAsync(string text, TimeSpan wait, CancellationToken token)
    {
        Console.WriteLine();
        Console.WriteLine($"  >>> {text}");
        if (Console.IsInputRedirected)
        {
            Console.WriteLine("  (no one to answer: input is redirected, so this step is missed)");
            return false;
        }
        Console.WriteLine($"  Press Enter when it's done (within {wait.TotalSeconds:0} s).");
        try
        {
            await Task.Run(() => Console.In.ReadLine(), CancellationToken.None).WaitAsync(wait, token);
            return true;
        }
        catch (TimeoutException) { Console.WriteLine("  Missed."); return false; }
        catch (OperationCanceledException) { return false; }
    }
}

/// <summary>What a guided run needs before it begins (a real mount's USB topology and cameras), and how its prompts are judged.</summary>
public static class LoadGuided
{
    /// <summary>The user has this long to say a prompt is done.</summary>
    public static readonly TimeSpan PromptWait = TimeSpan.FromSeconds(60);

    /// <summary>After the user says the lead is out, calls must have started to fail within this long.</summary>
    public const double ReportWithin = 2;

    /// <summary>After the user says the lead is back, the calls must be answering again within this long.</summary>
    public const double ReconnectWithin = 30;

    /// <summary>Parses "imaging1=ZWO ASI2600; guide=ASI120" into roles and names; text with no "=" is a problem.</summary>
    public static (Dictionary<string, string> Cameras, string? Problem) ParseCameras(string? text)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in (text ?? "").Split([';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var at = part.IndexOf('=');
            if (at <= 0 || at == part.Length - 1) return (map, $"\"{part}\" isn't a camera: write role=name, such as imaging1=ZWO ASI2600.");
            map[part[..at].Trim()] = part[(at + 1)..].Trim();
        }
        return (map, null);
    }

    /// <summary>Why a guided run can't start yet: the setup that has to be filled in first, or null.</summary>
    public static string? SetupProblem(LoadScenario scenario, string? usbTopology, IReadOnlyDictionary<string, string>? cameras)
    {
        // A camera the harness drives needs its device named, on any mount.
        foreach (var c in scenario.Clients.Where(c => c.Camera is not null))
        {
            if (cameras is null || !cameras.TryGetValue(c.Camera!.Role, out var device) || string.IsNullOrWhiteSpace(device))
                return $"{scenario.Id} takes exposures with the {c.Camera!.Role} camera: name its ASCOM driver first (--camera {c.Camera.Role}=ASCOM.YourCamera.Camera, or the Cameras field).";
            if (CameraDevices.Problem(device) is { } bad) return $"the {c.Camera.Role} camera: {bad}";
        }
        if (scenario.Needs.Mount != "real") return null;
        if (string.IsNullOrWhiteSpace(usbTopology))
            return $"{scenario.Id} runs on a real mount: say how it is connected first (USB topology: the hub, powered or not, which port each device uses, the serial adapter and its latency timer).";
        var missing = scenario.Needs.Cameras.Where(role => cameras is null || !cameras.TryGetValue(role, out var name) || string.IsNullOrWhiteSpace(name)).ToList();
        return missing.Count == 0 ? null : $"{scenario.Id} needs each camera's role filled in first: {string.Join(", ", missing)} (such as {missing[0]}=ZWO ASI2600).";
    }

    /// <summary>The findings a guided run's prompts and outages give: one for every prompt that says what it expects.</summary>
    public static IEnumerable<(string Member, Outcome Outcome, string Message, string? Fix)> Judge(IReadOnlyList<LoadPromptRecord> prompts, IReadOnlyList<LoadOutage> outages)
    {
        foreach (var p in prompts.Where(p => p.Expect is "outage" or "recovery"))
        {
            var label = $"{p.Expect} at {p.ShownSeconds:0} s";
            if (p.DoneSeconds is not { } done)
            {
                yield return (label, Outcome.Skipped, $"\"{p.Text}\" wasn't done in {PromptWait.TotalSeconds:0} s, so what it was for isn't judged.", null);
                continue;
            }
            if (p.Expect == "outage")
            {
                var first = outages.Where(o => o.StartSeconds <= done + ReportWithin && (o.EndSeconds is null || o.EndSeconds >= p.ShownSeconds)).OrderBy(o => o.StartSeconds).FirstOrDefault();
                yield return first is null
                    ? (label, Outcome.Fail, $"After \"{p.Text}\" was done at {done:0.#} s, no call failed within {ReportWithin:0} s: the server didn't report the loss, or answered from stale state.",
                        "A lost link must fail the calls that need the mount (NotConnected or a driver error) within 2 seconds, not answer with the last known values.")
                    : (label, Outcome.Pass, $"{first.Client}'s calls began failing at {first.StartSeconds:0.0#} s, {Math.Max(0, first.StartSeconds - done):0.0#} s after the step was done (limit {ReportWithin:0} s).", null);
            }
            else
            {
                var open = outages.Where(o => o.StartSeconds <= done && (o.EndSeconds is null || o.EndSeconds >= done)).ToList();
                if (open.Count == 0) { yield return (label, Outcome.Pass, $"Nothing was failing when \"{p.Text}\" was done at {done:0.#} s.", null); continue; }
                var never = open.Where(o => o.EndSeconds is null).ToList();
                var slowest = open.Where(o => o.EndSeconds is not null).Select(o => o.EndSeconds!.Value - done).DefaultIfEmpty(0).Max();
                yield return never.Count > 0
                    ? (label, Outcome.Fail, $"{string.Join(", ", never.Select(o => o.Client).Distinct())} never recovered after \"{p.Text}\" was done at {done:0.#} s.",
                        "After the lead is back the server must reconnect on its own and answer again, without restarting the client or the server.")
                    : slowest <= ReconnectWithin
                        ? (label, Outcome.Pass, $"Calls answered again {slowest:0.0#} s after the step was done (limit {ReconnectWithin:0} s).", null)
                        : (label, Outcome.Fail, $"Calls took {slowest:0.#} s to answer again after the step was done (limit {ReconnectWithin:0} s).", "Make the server reconnect to the mount sooner after the link comes back.");
            }
        }
        if (prompts.Any(p => p.Expect == "outage"))
            yield return ("safe-stop", Outcome.Skipped, "Not measured: whether the mount was left safe needs the server's own report of the mount's state, which the harness can't read once the link is gone.", null);
    }
}
