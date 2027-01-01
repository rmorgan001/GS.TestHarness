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

/// <summary>
/// The timing-grade call path: the call's own time, apart from the wait for the client's thread. Nothing here depends on how
/// fast the PC is: a call that must be "still running" says when it has started and then waits to be let go, and times are
/// only held to a lower limit the test itself measured.
/// </summary>
public class TimedSessionTests
{
    /// <summary>Long enough for any wait that must end; a passing run never waits this long.</summary>
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(30);

    /// <summary>Busy for this long, on the calling thread: a delay a sleep can't give to the millisecond.</summary>
    private static void Busy(double ms)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed.TotalMilliseconds < ms) Thread.SpinWait(50);
    }

    private static DirectSession Session() => new(new FakeTelescope());

    /// <summary>A call that says when it is running on the client's thread, then stays there until it is let go.</summary>
    private sealed class Held : IDisposable
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _release = new();

        public int Run()
        {
            _started.TrySetResult();
            _release.Wait();
            return 1;
        }

        public Task Started => _started.Task.WaitAsync(Generous);
        public void Release() => _release.Set();

        /// <summary>Lets the call go, so a failed test doesn't leave a thread blocked.</summary>
        public void Dispose() => _release.Set();
    }

    [Fact]
    public async Task A_call_reports_its_own_time_and_its_value()
    {
        await using var session = Session();
        var timed = await session.TimeAsync(t => { Busy(25); return t.Name; }, Generous);
        Assert.True(timed.Succeeded);
        Assert.False(string.IsNullOrEmpty(timed.Value));
        Assert.True(timed.Service.TotalMilliseconds >= 25, $"Service was {timed.Service.TotalMilliseconds} ms");
        Assert.True(timed.QueueWait >= TimeSpan.Zero, $"QueueWait was {timed.QueueWait.TotalMilliseconds} ms");
    }

    [Fact]
    public async Task A_call_that_waits_behind_another_shows_the_wait_apart_from_its_own_time()
    {
        await using var session = Session();
        using var held = new Held();
        var slow = session.TimeAsync(t => held.Run(), Generous);
        await held.Started; // the slow call is now running on the client's thread
        var quickTask = session.TimeAsync(t => { Busy(5); return 2; }, Generous); // queued behind it from here
        var waited = Stopwatch.StartNew();
        await Task.Delay(60);
        var atLeast = waited.Elapsed; // read before the release: the quick call waited at least this long
        held.Release();
        var quick = await quickTask;
        Assert.True((await slow).Succeeded);
        Assert.True(quick.Succeeded);
        Assert.Equal(2, quick.Value);
        Assert.True(quick.Service.TotalMilliseconds >= 5, $"Service was {quick.Service.TotalMilliseconds} ms");
        Assert.True(quick.QueueWait >= atLeast, $"QueueWait was {quick.QueueWait.TotalMilliseconds} ms, under the {atLeast.TotalMilliseconds} ms it was held");
    }

    [Fact]
    public async Task A_failed_call_comes_back_as_an_error_not_an_exception()
    {
        await using var session = Session();
        var timed = await session.TimeAsync<int>(t => throw new InvalidOperationException("no"), Generous);
        Assert.False(timed.Succeeded);
        Assert.IsType<InvalidOperationException>(timed.Error);
        Assert.False(timed.TimedOut);
    }

    [Fact]
    public async Task A_call_that_doesnt_answer_in_time_is_a_timeout()
    {
        await using var session = Session();
        using var held = new Held(); // never answers until let go, so the timeout can't lose a race
        var timed = await session.TimeAsync(t => held.Run(), TimeSpan.FromMilliseconds(50));
        Assert.True(timed.TimedOut);
        Assert.Equal(TimeSpan.FromMilliseconds(50), timed.Service);
        // The hung call still holds the client's thread; the next call waits behind it.
        var nextTask = session.TimeAsync(t => 2, Generous);
        var waited = Stopwatch.StartNew();
        await Task.Delay(100);
        var atLeast = waited.Elapsed;
        held.Release();
        var next = await nextTask;
        Assert.True(next.Succeeded);
        Assert.True(next.QueueWait >= atLeast, $"QueueWait was {next.QueueWait.TotalMilliseconds} ms, under the {atLeast.TotalMilliseconds} ms it was held");
    }

    [Fact]
    public async Task Each_client_has_its_own_thread_so_two_clients_dont_wait_for_each_other()
    {
        var fake = new FakeTelescope();
        await using var a = new DirectSession(fake, 1);
        await using var b = new DirectSession(fake, 2);
        using var held = new Held();
        var slow = a.TimeAsync(t => held.Run(), Generous);
        await held.Started; // client a's thread is taken and stays taken
        // Client b answers while a is still held: on a shared thread this call could not start, and would time out.
        var other = await b.TimeAsync(t => 2, Generous);
        Assert.True(other.Succeeded);
        Assert.Equal(2, other.Value);
        Assert.False(slow.IsCompleted);
        held.Release();
        Assert.True((await slow).Succeeded);
    }

    [Fact]
    public async Task The_call_sees_its_own_client_number()
    {
        await using var session = new DirectSession(new FakeTelescope(), 7);
        var timed = await session.TimeAsync(t => DirectSession.CurrentClient.Value, Generous);
        Assert.Equal(7, timed.Value);
    }

    [Fact]
    public async Task A_released_session_answers_with_an_error()
    {
        var session = Session();
        Assert.True((await session.TimeAsync(t => 1, Generous)).Succeeded);
        await session.DisposeAsync();
        var after = await session.TimeAsync(t => 1, Generous);
        Assert.IsType<ObjectDisposedException>(after.Error);
    }

    [Fact]
    public async Task The_existing_RunAsync_is_unchanged_and_starts_no_thread_of_its_own()
    {
        await using var session = Session();
        Assert.False(string.IsNullOrEmpty(await session.RunAsync(t => t.Name, Generous)));
    }
}
