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

using System.IO.Ports;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;

namespace GS.MountEmulator;

/// <summary>The far end of a link: commands come in with the time they arrived, replies go back.</summary>
public interface IEmulatorLink : IAsyncDisposable
{
    /// <summary>Starts listening; each command is passed on with its arrival time (clock ticks) and a way to answer it.</summary>
    void Start(Func<string, long, Func<string, Task>, Task> onCommand);

    /// <summary>Goes silent for good, as if the lead had been pulled out.</summary>
    void Unplug();

    string Describe { get; }
}

/// <summary>Commands are handled one at a time in the order they arrived, each stamped when its last byte was read, not when it came to be handled.</summary>
public abstract class LinkBase : IEmulatorLink
{
    private readonly Channel<(string Command, long Arrival, Func<string, Task> Reply)> _queue = Channel.CreateUnbounded<(string, long, Func<string, Task>)>();
    private readonly CancellationTokenSource _stop = new();
    private Task? _worker;

    public abstract string Describe { get; }

    public void Start(Func<string, long, Func<string, Task>, Task> onCommand)
    {
        _worker = Task.Run(async () =>
        {
            try
            {
                await foreach (var (command, arrival, reply) in _queue.Reader.ReadAllAsync(_stop.Token))
                {
                    // One command that fails (a reply that couldn't be written, text the mount can't read) goes unanswered,
                    // as on a real link; the commands after it are still handled.
                    try { await onCommand(command, arrival, reply); }
                    catch (Exception ex) when (ex is not OperationCanceledException || !_stop.IsCancellationRequested) { }
                }
            }
            catch (OperationCanceledException) { }
        });
        Open(_stop.Token);
    }

    protected abstract void Open(CancellationToken token);
    protected abstract void Close();

    /// <summary>Called by the link as each whole command is read.</summary>
    protected void Arrived(string command, Func<string, Task> reply)
        => _queue.Writer.TryWrite((command, System.Diagnostics.Stopwatch.GetTimestamp(), reply));

    /// <summary>Splits text into commands: each begins with a colon and ends with a carriage return.</summary>
    protected static IEnumerable<string> Commands(StringBuilder pending)
    {
        while (true)
        {
            var text = pending.ToString();
            var end = text.IndexOf('\r');
            if (end < 0) yield break;
            pending.Remove(0, end + 1);
            var start = text.LastIndexOf(':', end);
            if (start >= 0) yield return text[start..end];
        }
    }

    public void Unplug()
    {
        _stop.Cancel();
        Close();
    }

    public async ValueTask DisposeAsync()
    {
        Unplug();
        if (_worker is not null) { try { await _worker; } catch (OperationCanceledException) { } }
    }
}

/// <summary>A serial port: one end of a virtual pair (com0com) for a USB-serial mount.</summary>
public sealed class SerialLink(string portName, int baud) : LinkBase
{
    private SerialPort? _port;
    public override string Describe => $"{portName} at {baud} baud";

    protected override void Open(CancellationToken token)
    {
        _port = new SerialPort(portName, baud, Parity.None, 8, StopBits.One) { ReadTimeout = SerialPort.InfiniteTimeout, WriteTimeout = 2000 };
        _port.Open();
        _ = Task.Run(async () =>
        {
            var buffer = new byte[256];
            var pending = new StringBuilder();
            try
            {
                while (!token.IsCancellationRequested && _port is { IsOpen: true } port)
                {
                    var n = await port.BaseStream.ReadAsync(buffer, token);
                    if (n <= 0) continue;
                    pending.Append(Encoding.ASCII.GetString(buffer, 0, n));
                    foreach (var command in Commands(pending))
                        Arrived(command, text => { var bytes = Encoding.ASCII.GetBytes(text); return port.BaseStream.WriteAsync(bytes, token).AsTask(); });
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException or ObjectDisposedException) { }
        }, token);
    }

    protected override void Close()
    {
        try { _port?.Close(); } catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
    }

    public static bool Exists(string name) => SerialPort.GetPortNames().Contains(name, StringComparer.OrdinalIgnoreCase);
}

/// <summary>A UDP endpoint (Sky-Watcher's Wi-Fi mounts listen on port 11880): a datagram holds a command, and the reply goes back to its sender.</summary>
public sealed class UdpLink(int port) : LinkBase
{
    private UdpClient? _udp;
    public override string Describe => $"UDP port {port}";

    protected override void Open(CancellationToken token)
    {
        _udp = new UdpClient(new IPEndPoint(IPAddress.Any, port));
        var udp = _udp;
        _ = Task.Run(async () =>
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    var received = await udp.ReceiveAsync(token);
                    var from = received.RemoteEndPoint;
                    var pending = new StringBuilder(Encoding.ASCII.GetString(received.Buffer));
                    foreach (var command in Commands(pending))
                        Arrived(command, text => { var bytes = Encoding.ASCII.GetBytes(text); return udp.SendAsync(bytes, bytes.Length, from); });
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
        }, token);
    }

    protected override void Close() => _udp?.Dispose();
}
