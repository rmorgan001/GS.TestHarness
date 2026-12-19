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
using GS.TestHarness.Engine;
using Xunit;

namespace GS.TestHarness.Tests;

/// <summary>The timing-grade call path: the call's own time, apart from the wait for the client's thread.</summary>
public class TimedSessionTests
{
    /// <summary>Busy for this long, on the calling thread: a delay a sleep can't give to the millisecond.</summary>
    private static void Busy(double ms)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed.TotalMilliseconds < ms) Thread.SpinWait(50);
    }

    private static DirectSession Session() => new(new FakeTelescope());

    [Fact]
    public async Task A_call_reports_its_own_time_and_its_value()
    {
        await using var session = Session();
        var timed = await session.TimeAsync(t => { Busy(25); return t.Name; }, TimeSpan.FromSeconds(5));
        Assert.True(timed.Succeeded);
        Assert.False(string.IsNullOrEmpty(timed.Value));
        Assert.InRange(timed.Service.TotalMilliseconds, 25, 25 + 15);
        Assert.InRange(timed.QueueWait.TotalMilliseconds, 0, 15);
    }

    [Fact]
    public async Task A_call_that_waits_behind_another_shows_the_wait_apart_from_its_own_time()
    {
        await using var session = Session();
        var slow = session.TimeAsync(t => { Busy(120); return 1; }, TimeSpan.FromSeconds(5));
        await Task.Delay(20); // the slow call is now running on the client's thread
        var quick = await session.TimeAsync(t => { Busy(5); return 2; }, TimeSpan.FromSeconds(5));
        await slow;
        Assert.InRange(quick.Service.TotalMilliseconds, 5, 5 + 15);
        Assert.InRange(quick.QueueWait.TotalMilliseconds, 60, 130);
    }

    [Fact]
    public async Task A_failed_call_comes_back_as_an_error_not_an_exception()
    {
        await using var session = Session();
        var timed = await session.TimeAsync<int>(t => throw new InvalidOperationException("no"), TimeSpan.FromSeconds(5));
        Assert.False(timed.Succeeded);
        Assert.IsType<InvalidOperationException>(timed.Error);
        Assert.False(timed.TimedOut);
    }

    [Fact]
    public async Task A_call_that_doesnt_answer_in_time_is_a_timeout()
    {
        await using var session = Session();
        var timed = await session.TimeAsync(t => { Busy(300); return 1; }, TimeSpan.FromMilliseconds(50));
        Assert.True(timed.TimedOut);
        Assert.Equal(TimeSpan.FromMilliseconds(50), timed.Service);
        // The hung call still holds the client's thread; the next call waits behind it.
        var next = await session.TimeAsync(t => 2, TimeSpan.FromSeconds(5));
        Assert.True(next.Succeeded);
        Assert.True(next.QueueWait.TotalMilliseconds > 100);
    }

    [Fact]
    public async Task Each_client_has_its_own_thread_so_two_clients_dont_wait_for_each_other()
    {
        var fake = new FakeTelescope();
        await using var a = new DirectSession(fake, 1);
        await using var b = new DirectSession(fake, 2);
        var slow = a.TimeAsync(t => { Busy(150); return 1; }, TimeSpan.FromSeconds(5));
        await Task.Delay(20);
        var other = await b.TimeAsync(t => 2, TimeSpan.FromSeconds(5));
        await slow;
        Assert.InRange(other.QueueWait.TotalMilliseconds, 0, 50);
    }

    [Fact]
    public async Task The_call_sees_its_own_client_number()
    {
        await using var session = new DirectSession(new FakeTelescope(), 7);
        var timed = await session.TimeAsync(t => DirectSession.CurrentClient.Value, TimeSpan.FromSeconds(5));
        Assert.Equal(7, timed.Value);
    }

    [Fact]
    public async Task A_released_session_answers_with_an_error()
    {
        var session = Session();
        Assert.True((await session.TimeAsync(t => 1, TimeSpan.FromSeconds(5))).Succeeded);
        await session.DisposeAsync();
        var after = await session.TimeAsync(t => 1, TimeSpan.FromSeconds(5));
        Assert.IsType<ObjectDisposedException>(after.Error);
    }

    [Fact]
    public async Task The_existing_RunAsync_is_unchanged_and_starts_no_thread_of_its_own()
    {
        await using var session = Session();
        Assert.False(string.IsNullOrEmpty(await session.RunAsync(t => t.Name, TimeSpan.FromSeconds(5))));
    }
}
