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

using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace GS.TestHarness.Engine;

/// <summary>
/// GS.Mounts' mount API (<c>GS.MountN.MountApi</c>), read only, for the link figures before the <c>gs.*</c> actions exist. It answers while
/// the API object itself isn't connected, so it is never connected or disconnected here. Late bound, so the harness needs no type library.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class MountApiLink : IDisposable
{
    private object? _api;
    private readonly IReadOnlyList<string> _progIds;

    public MountApiLink(IReadOnlyList<string> progIds) => _progIds = progIds;

    /// <summary>Whether any of the ProgIDs is registered on this PC.</summary>
    public bool IsRegistered => _progIds.Any(id => Type.GetTypeFromProgID(id) is not null);

    // One read at a time, and no release during a read: two reads at once would each make the object, and a release would pull it from under a read.
    private readonly object _gate = new();
    private bool _released;

    public Task<LinkFigures?> ReadAsync() => Task.Run<LinkFigures?>(() =>
    {
        lock (_gate)
        {
            if (_released) throw new ObjectDisposedException(nameof(MountApiLink));
            if (_api is null)
            {
                var type = _progIds.Select(Type.GetTypeFromProgID).FirstOrDefault(t => t is not null)
                           ?? throw new InvalidOperationException($"{_progIds.FirstOrDefault()} isn't registered.");
                _api = Activator.CreateInstance(type) ?? throw new InvalidOperationException("The mount API couldn't be created.");
            }
            dynamic api = _api;
            dynamic stats = api.GetLinkStatistics();
            return new LinkFigures { Express = Lane(stats.Express), Normal = Lane(stats.Normal) };
        }
    });

    private static LaneFigures Lane(dynamic lane) => new()
    {
        AverageQueueWaitMs = (double)lane.AverageQueueWaitMs, MaximumQueueWaitMs = (double)lane.MaximumQueueWaitMs,
        AverageRoundTripMs = (double)lane.AverageRoundTripMs, Percentile95RoundTripMs = (double)lane.Percentile95RoundTripMs,
        MaximumRoundTripMs = (double)lane.MaximumRoundTripMs, Timeouts = (int)lane.Timeouts, Resyncs = (int)lane.Resyncs,
        Retries = (int)lane.Retries, LateReplies = (int)lane.LateReplies
    };

    public void Dispose()
    {
        // A read that hangs in the server mustn't hang the release as well: after a short wait the object is left to the runtime.
        if (!Monitor.TryEnter(_gate, TimeSpan.FromSeconds(5))) return;
        try
        {
            _released = true;
            if (_api is not null && Marshal.IsComObject(_api)) Marshal.ReleaseComObject(_api);
            _api = null;
        }
        finally { Monitor.Exit(_gate); }
    }
}
