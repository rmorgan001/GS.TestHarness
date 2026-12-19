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
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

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
        Assert.True(get.Service.TotalMilliseconds < 5, $"{get.Service.TotalMilliseconds} ms");
        Assert.Equal(0, fake.PulseThreadsStarted);
    }

    [Fact]
    public async Task A_delay_on_every_call_is_measured_by_each_one()
    {
        var fake = new FakeTelescope { Delays = { Every = TimeSpan.FromMilliseconds(30) } };
        await using var session = await Connected(fake);
        var get = await session.TimeAsync(t => t.Declination, Timeout);
        var slewing = await session.TimeAsync(t => t.Slewing, Timeout);
        Assert.InRange(get.Service.TotalMilliseconds, 30, 60);
        Assert.InRange(slewing.Service.TotalMilliseconds, 30, 60);
    }

    [Fact]
    public async Task A_delay_on_one_member_slows_only_that_member()
    {
        var fake = new FakeTelescope { Delays = { Members = { ["RightAscension"] = TimeSpan.FromMilliseconds(40) } } };
        await using var session = await Connected(fake);
        var ra = await session.TimeAsync(t => t.RightAscension, Timeout);
        var dec = await session.TimeAsync(t => t.Declination, Timeout);
        Assert.InRange(ra.Service.TotalMilliseconds, 40, 70);
        Assert.True(dec.Service.TotalMilliseconds < 10);
    }

    [Fact]
    public async Task A_one_millisecond_reply_is_one_millisecond()
    {
        var fake = new FakeTelescope { Delays = { Every = TimeSpan.FromMilliseconds(1) } };
        await using var session = await Connected(fake);
        await session.TimeAsync(t => t.RightAscension, Timeout);
        var get = await session.TimeAsync(t => t.RightAscension, Timeout);
        Assert.InRange(get.Service.TotalMilliseconds, 1, 4);
    }

    [Fact]
    public async Task A_pulse_during_a_sync_waits_for_the_servers_lock()
    {
        var fake = new FakeTelescope(Defect.SyncHoldsPulseLock) { Delays = { SyncLockHold = TimeSpan.FromMilliseconds(200) } };
        await using var imaging = await Connected(fake, 1);
        await using var guider = await Connected(fake, 2);
        var ra = (await imaging.RunAsync(t => t.RightAscension, Timeout));
        var dec = (await imaging.RunAsync(t => t.Declination, Timeout));
        var sync = imaging.TimeAsync(t => { t.SyncToCoordinates(ra, dec); return 0; }, Timeout);
        await Task.Delay(100); // the sync now holds the lock (a loaded CI runner can be slow to start it, so give it time)
        var pulse = await guider.TimeAsync(t => { t.PulseGuide(GuideDirection.East, 50); return 0; }, Timeout);
        await sync;
        Assert.True(pulse.Succeeded);
        Assert.InRange(pulse.Service.TotalMilliseconds, 30, 260); // it waited for the rest of the 200 ms; without the defect it takes about 0
    }

    [Fact]
    public async Task Without_the_defect_a_pulse_during_a_sync_doesnt_wait()
    {
        var fake = new FakeTelescope { Delays = { SyncLockHold = TimeSpan.FromMilliseconds(200) } };
        await using var imaging = await Connected(fake, 1);
        await using var guider = await Connected(fake, 2);
        var ra = (await imaging.RunAsync(t => t.RightAscension, Timeout));
        var dec = (await imaging.RunAsync(t => t.Declination, Timeout));
        var sync = imaging.TimeAsync(t => { t.SyncToCoordinates(ra, dec); return 0; }, Timeout);
        var pulse = await guider.TimeAsync(t => { t.PulseGuide(GuideDirection.East, 50); return 0; }, Timeout);
        await sync;
        Assert.True(pulse.Service.TotalMilliseconds < 50);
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
        Assert.True(pulse.Service.TotalMilliseconds < 40);
        Assert.True(pulse.Value);
        await Task.Delay(300);
        Assert.False(await session.RunAsync(t => t.IsPulseGuiding, Timeout));
    }
}
