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

using System.Collections.Concurrent;
using System.Diagnostics;
using ASCOM.Common.DeviceInterfaces;

namespace GS.TestHarness.Engine;

/// <summary>
/// One call, timed from inside: <see cref="Service"/> is the driver call alone (from the moment the client's own thread
/// began it to the moment it returned), and <see cref="QueueWait"/> is the time the call waited for that thread first (a
/// call still in progress ahead of it). Neither includes the harness's task hand-offs. A call that failed carries its
/// <see cref="Error"/> instead of throwing: a load run expects errors and counts them.
/// </summary>
public readonly record struct TimedCall<T>(T? Value, Exception? Error, TimeSpan Service, TimeSpan QueueWait)
{
    public bool Succeeded => Error is null;

    /// <summary>The call didn't answer within its timeout (the harness stopped waiting; the call may still be running).</summary>
    public bool TimedOut => Error is CallTimeoutException;
}

/// <summary>
/// A session that can time a call from inside. <see cref="ITelescopeSession.RunAsync{T}"/> can't be used for timing: over
/// Alpaca it goes through <c>Task.Run</c> and <c>WaitAsync</c>, and over COM it queues onto the STA thread, so the time
/// it takes includes the harness's own hand-offs. Each client of a load run has its own thread, and the stopwatch is read on it,
/// around the one driver call.
/// </summary>
public interface ITimedTelescopeSession : ITelescopeSession
{
    Task<TimedCall<T>> TimeAsync<T>(Func<ITelescopeV4, T> call, TimeSpan timeout);
}

internal static class TimedRun
{
    private readonly record struct Raw<T>(T? Value, Exception? Error, long Start, long End);

    private static TimeSpan Between(long from, long to) => TimeSpan.FromSeconds((to - from) / (double)Stopwatch.Frequency);

    /// <summary>
    /// Runs <paramref name="call"/> where <paramref name="schedule"/> puts it (the client's own thread) and times it there. The
    /// wait for an answer is the harness's, so a timeout is returned as an error, not the call's own time.
    /// </summary>
    public static async Task<TimedCall<T>> TimeAsync<T>(Func<Func<object?>, Task<object?>> schedule, Func<T> call, TimeSpan timeout)
    {
        var queuedAt = Stopwatch.GetTimestamp();
        var work = schedule(() =>
        {
            var start = Stopwatch.GetTimestamp();
            try
            {
                var value = call();
                return new Raw<T>(value, null, start, Stopwatch.GetTimestamp());
            }
            catch (Exception ex)
            {
                return new Raw<T>(default, ex, start, Stopwatch.GetTimestamp());
            }
        });
        TimedCall<T> Answered(Raw<T> raw) => new(raw.Value, raw.Error, Between(raw.Start, raw.End), Between(queuedAt, raw.Start));
        try
        {
            return Answered((Raw<T>)(await work.WaitAsync(timeout))!);
        }
        catch (TimeoutException)
        {
            // The call can answer in the moment after the wait gave up: that is an answer, and it mustn't leave as an exception.
            if (work.IsCompletedSuccessfully) return Answered((Raw<T>)work.Result!);
            if (work.IsFaulted) return new TimedCall<T>(default, work.Exception!.GetBaseException(), TimeSpan.Zero, TimeSpan.Zero);
            return new TimedCall<T>(default, new CallTimeoutException(timeout), timeout, TimeSpan.Zero);
        }
        catch (ObjectDisposedException ex)
        {
            return new TimedCall<T>(default, ex, TimeSpan.Zero, TimeSpan.Zero);
        }
    }
}

/// <summary>
/// One background thread that runs queued work one item at a time: a client's own thread over Alpaca (a COM client has its STA
/// thread). Work still running when the owner lets go is left to finish; the thread then ends.
/// </summary>
internal sealed class DedicatedThread : IDisposable
{
    private readonly BlockingCollection<Action> _work = [];

    public DedicatedThread(string name)
    {
        new Thread(() =>
        {
            foreach (var item in _work.GetConsumingEnumerable()) item();
        })
        { IsBackground = true, Name = name }.Start();
    }

    public Task<object?> Run(Func<object?> work)
    {
        var result = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _work.Add(() =>
            {
                try { result.SetResult(work()); }
                catch (Exception ex) { result.SetException(ex); }
            });
        }
        catch (InvalidOperationException) // adding is complete: the session was released
        {
            result.SetException(new ObjectDisposedException("The session was released."));
        }
        return result.Task;
    }

    public void Dispose() => _work.CompleteAdding();
}
