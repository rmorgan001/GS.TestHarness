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

using GS.TestHarness.Engine;
using GS.TestHarness.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace GS.TestHarness.Tests;

/// <summary>A run belongs to the app, not to the page that started it: a long Load run goes on when the browser tab closes.</summary>
public sealed class RunLifetimeTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "GS.TestHarness.RunLifetimeTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
    }

    private (RunService Run, ServerEntry Server, ReportStore Store) Create()
    {
        var store = new ReportStore(Path.Combine(_folder, "Reports"));
        var servers = new ServerList(Path.Combine(_folder, "servers.json"), null, NullLogger<ServerList>.Instance);
        var fake = new FakeTelescope();
        var clients = 0;
        var run = new RunService(new TestRunner(SourceLocator.None), store, new HomeService(NullLogger<HomeService>.Instance),
            new SuggestionStore(store), new ConnectionService(NullLogger<ConnectionService>.Instance), servers, NullLogger<RunService>.Instance)
        {
            OpenSession = (_, _) => Task.FromResult<ITelescopeSession>(new DirectSession(fake, ++clients))
        };
        return (run, servers.Items[0], store);
    }

    /// <summary>Starts a run and waits for it to finish; <paramref name="subscribers"/> are hooked to Changed first, as open pages are.</summary>
    private static async Task<RunReport> RunAsync(RunService run, TestTarget target, params Action[] subscribers)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Done()
        {
            if (!run.IsRunning && run.StartedAt is not null) finished.TrySetResult();
        }
        foreach (var s in subscribers) run.Changed += s;
        run.Changed += Done;
        try
        {
            Assert.True(run.Start(target, new RunOptions { Groups = ["Connection"], IncludeDisconnected = false }));
            await finished.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            run.Changed -= Done;
            foreach (var s in subscribers) run.Changed -= s;
        }
        return Assert.IsType<RunReport>(run.LastReport);
    }

    [Fact]
    public async Task A_page_whose_circuit_has_closed_and_throws_doesnt_stop_the_run()
    {
        var (run, server, store) = Create();
        var otherPageHeard = 0;
        // A closed circuit's handler throws when the run tells it something changed (it is meant to have been unsubscribed).
        var report = await RunAsync(run, server.Target,
            () => throw new ObjectDisposedException("Circuit"),
            () => otherPageHeard++);

        Assert.False(report.Cancelled);
        Assert.False(report.CommunicationLost);
        Assert.Contains(report.Results, r => r.Outcome == Outcome.Pass);
        Assert.NotNull(await store.LoadAsync(report.Id)); // saved
        Assert.False(run.IsRunning);
        // The other open page still hears every change: one bad listener doesn't silence the rest.
        Assert.True(otherPageHeard > 0);
    }

    [Fact]
    public async Task A_run_with_no_page_open_at_all_finishes_and_is_saved()
    {
        var (run, server, store) = Create();
        var report = await RunAsync(run, server.Target);
        Assert.NotNull(await store.LoadAsync(report.Id));
        Assert.False(run.IsRunning);
    }
}
