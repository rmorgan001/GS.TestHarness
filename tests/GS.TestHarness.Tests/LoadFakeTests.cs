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

using ASCOM.Common.DeviceInterfaces;
using GS.TestHarness.Engine;
using Xunit;

namespace GS.TestHarness.Tests;

/// <summary>The fake mount's delays, lock and thread per pulse, which the Load test's own tests depend on.</summary>
public class LoadFakeTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <summary>The quickest of several timings of one call: a busy PC can hold any single call up, so "it is quick" is judged on the best of them.</summary>
    private static async Task<double> QuickestMs(Func<Task<double>> once, int attempts = 20)
    {
        var best = double.MaxValue;
        for (var i = 0; i < attempts; i++) best = Math.Min(best, await once());
        return best;
    }

    private static async Task<DirectSession> Connected(FakeTelescope fake, int client = 0)
    {
        var session = new DirectSession(fake, client);
        await session.RunAsync(t => t.Connect(), Timeout);
        return session;
    }

    [Fact]
    public async Task A_fake_with_no_delays_answers_at_once_and_starts_no_threads()
    {
        var fake = new FakeTelescope();
        await using var session = await Connected(fake);
        await session.TimeAsync(t => t.RightAscension, Timeout); // the first call warms things up
        var get = await session.TimeAsync(t => t.RightAscension, Timeout);
        var pulse = await session.TimeAsync(t => { t.PulseGuide(GuideDirection.East, 50); return 0; }, Timeout);
        Assert.True(get.Succeeded && pulse.Succeeded);
        // Several attempts, and one quick one shows it: a busy PC can hold any single call up.
        var quickest = await QuickestMs(async () => (await session.TimeAsync(t => t.RightAscension, Timeout)).Service.TotalMilliseconds);
        Assert.True(quickest < 5, $"{quickest} ms");
        Assert.Equal(0, fake.PulseThreadsStarted);
    }

    [Fact]
    public async Task A_delay_on_every_call_is_measured_by_each_one()
    {
        var fake = new FakeTelescope { Delays = { Every = TimeSpan.FromMilliseconds(30) } };
        await using var session = await Connected(fake);
        var get = await session.TimeAsync(t => t.Declination, Timeout);
        var slewing = await session.TimeAsync(t => t.Slewing, Timeout);
        // A lower limit only: the delay is the least a call can take, and a busy PC can add any amount.
        Assert.True(get.Service.TotalMilliseconds >= 30, $"{get.Service.TotalMilliseconds} ms");
        Assert.True(slewing.Service.TotalMilliseconds >= 30, $"{slewing.Service.TotalMilliseconds} ms");
    }

    [Fact]
    public async Task A_delay_on_one_member_slows_only_that_member()
    {
        var fake = new FakeTelescope { Delays = { Members = { ["RightAscension"] = TimeSpan.FromMilliseconds(40) } } };
        await using var session = await Connected(fake);
        var ra = await session.TimeAsync(t => t.RightAscension, Timeout);
        Assert.True(ra.Service.TotalMilliseconds >= 40, $"{ra.Service.TotalMilliseconds} ms");
        // The other member isn't slowed: the quickest of several reads is well under the 40 ms.
        var dec = await QuickestMs(async () => (await session.TimeAsync(t => t.Declination, Timeout)).Service.TotalMilliseconds);
        Assert.True(dec < 10, $"{dec} ms");
    }

    [Fact]
    public async Task A_one_millisecond_reply_is_one_millisecond()
    {
        var fake = new FakeTelescope { Delays = { Every = TimeSpan.FromMilliseconds(1) } };
        await using var session = await Connected(fake);
        await session.TimeAsync(t => t.RightAscension, Timeout);
        // Never under the 1 ms, and the quickest of several is close to it (a busy PC can hold any single call up).
        var all = new List<double>();
        var quickest = await QuickestMs(async () =>
        {
            var ms = (await session.TimeAsync(t => t.RightAscension, Timeout)).Service.TotalMilliseconds;
            all.Add(ms);
            return ms;
        });
        Assert.All(all, ms => Assert.True(ms >= 1, $"{ms} ms"));
        Assert.True(quickest < 4, $"{quickest} ms");
    }

    [Fact]
    public async Task A_pulse_during_a_sync_waits_for_the_servers_lock()
    {
        // The sync holds the lock until this test lets it go, so nothing here depends on how fast the PC is.
        using var release = new ManualResetEventSlim(false);
        var fake = new FakeTelescope(Defect.SyncHoldsPulseLock) { SyncRelease = release };
        await using var imaging = await Connected(fake, 1);
        await using var guider = await Connected(fake, 2);
        var ra = (await imaging.RunAsync(t => t.RightAscension, Timeout));
        var dec = (await imaging.RunAsync(t => t.Declination, Timeout));
        var sync = imaging.TimeAsync(t => { t.SyncToCoordinates(ra, dec); return 0; }, Timeout);
        try
        {
            Assert.True(await Task.Run(() => fake.SyncEntered.Wait(Timeout)), "the sync never took the lock");
            var pulse = guider.TimeAsync(t => { t.PulseGuide(GuideDirection.East, 50); return 0; }, Timeout);
            // The pulse can't finish while the sync holds the lock. Without the defect it finishes at once, well inside this wait.
            Assert.NotSame(pulse, await Task.WhenAny(pulse, Task.Delay(TimeSpan.FromSeconds(1))));
            release.Set();
            var done = await pulse;
            await sync;
            Assert.True(done.Succeeded);
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task Without_the_defect_a_pulse_during_a_sync_doesnt_wait()
    {
        var fake = new FakeTelescope { Delays = { SyncLockHold = TimeSpan.FromMilliseconds(200) } };
        await using var imaging = await Connected(fake, 1);
        await using var guider = await Connected(fake, 2);
        var ra = (await imaging.RunAsync(t => t.RightAscension, Timeout));
        var dec = (await imaging.RunAsync(t => t.Declination, Timeout));
        // Several attempts, and one quick pulse during a sync shows it: with the defect every one waits for the rest of the 200 ms.
        var quickest = await QuickestMs(async () =>
        {
            var sync = imaging.TimeAsync(t => { t.SyncToCoordinates(ra, dec); return 0; }, Timeout);
            var pulse = await guider.TimeAsync(t => { t.PulseGuide(GuideDirection.East, 50); return 0; }, Timeout);
            await sync;
            return pulse.Service.TotalMilliseconds;
        }, attempts: 5);
        Assert.True(quickest < 50, $"{quickest} ms");
    }

    [Fact]
    public async Task A_thread_per_pulse_is_counted_and_starts_the_pulse_late()
    {
        var fake = new FakeTelescope(Defect.PulseOnNewThread) { Delays = { PulseThreadStart = TimeSpan.FromMilliseconds(80) } };
        await using var session = await Connected(fake);
        for (var i = 0; i < 3; i++)
            Assert.True((await session.TimeAsync(t => { t.PulseGuide(GuideDirection.North, 20); return 0; }, Timeout)).Succeeded);
        Assert.Equal(3, fake.PulseThreadsStarted);
        // The call returns at once and the mount reports pulse-guiding from the call, but the pulse begins after the thread's start.
        var pulse = await session.TimeAsync(t => { t.PulseGuide(GuideDirection.South, 20); return t.IsPulseGuiding; }, Timeout);
        Assert.True(pulse.Value);
        // The call doesn't wait for the thread's 80 ms start: the quickest of several shows it (a busy PC can hold any one up).
        var quickest = await QuickestMs(async () =>
            (await session.TimeAsync(t => { t.PulseGuide(GuideDirection.South, 20); return 0; }, Timeout)).Service.TotalMilliseconds, attempts: 5);
        Assert.True(Math.Min(quickest, pulse.Service.TotalMilliseconds) < 40, $"{quickest} ms");
        // The pulses end: wait for that, however long this PC takes.
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (await session.RunAsync(t => t.IsPulseGuiding, Timeout))
        {
            Assert.True(waited.Elapsed < Timeout, "the pulse never ended");
            await Task.Delay(20);
        }
    }
}
