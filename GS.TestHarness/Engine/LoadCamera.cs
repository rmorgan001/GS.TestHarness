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

using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using ASCOM.Alpaca.Clients;
using ASCOM.Common.Alpaca;
using ASCOM.Common.DeviceInterfaces;

namespace GS.TestHarness.Engine;

/// <summary>A camera the harness drives itself: it takes exposures back to back (or with a gap) so the camera's USB traffic is the same every run.</summary>
public sealed record LoadCamera
{
    /// <summary>Which of the user's cameras this is (imaging1, imaging2, guide): the Cameras setup gives its device.</summary>
    public string Role { get; init; } = "";

    /// <summary>How long each exposure is.</summary>
    public LoadDuration Exposure { get; init; } = new(TimeSpan.FromSeconds(2));

    /// <summary>The wait between one exposure's image being read and the next being started (none: back to back).</summary>
    public LoadDuration Gap { get; init; }

    /// <summary>Whether each image is read from the camera (ImageArray), as a capture program does: that is the big USB transfer.</summary>
    public bool Download { get; init; } = true;
}

/// <summary>The few things of a camera the Load test uses. Called on the camera client's own thread.</summary>
public interface ILoadCamera : IDisposable
{
    void Connect();
    void StartExposure(double seconds);
    bool ImageReady { get; }

    /// <summary>Reads the image and says how many pixels it had.</summary>
    long ReadImage();
    void Abort();
}

/// <summary>Where a camera is: "alpaca://host:port/device" or an ASCOM ProgID (COM, this PC).</summary>
public static partial class CameraDevices
{
    /// <summary>For the harness's own tests: cameras come from here instead of a driver.</summary>
    internal static Func<string, ILoadCamera>? Override { get; set; }

    [GeneratedRegex(@"^alpaca://([^:/\s]+):(\d{1,5})/(\d{1,3})$", RegexOptions.IgnoreCase)]
    private static partial Regex AlpacaUrl();

    [GeneratedRegex(@"^[A-Za-z0-9_]+(\.[A-Za-z0-9_]+)+$")]
    private static partial Regex ProgId();

    /// <summary>Why <paramref name="device"/> can't be used as a camera, or null.</summary>
    public static string? Problem(string device)
        => AlpacaUrl().IsMatch(device) || ProgId().IsMatch(device) ? null
            : $"\"{device}\" isn't a camera the harness can drive: give its ASCOM ProgID (such as ASCOM.ASICamera2.Camera) or alpaca://host:port/device.";

    public static ILoadCamera Open(string device, TimeSpan timeout)
    {
        if (Override is { } over) return over(device);
        if (AlpacaUrl().Match(device) is { Success: true } m)
            return new CameraAdapter(new AlpacaCamera(new AlpacaConfiguration
            {
                ServiceType = ServiceType.Http, IpAddressString = m.Groups[1].Value, PortNumber = int.Parse(m.Groups[2].Value), RemoteDeviceNumber = int.Parse(m.Groups[3].Value),
                EstablishConnectionTimeout = Math.Min((int)timeout.TotalSeconds, 5), StandardDeviceResponseTimeout = (int)timeout.TotalSeconds, LongDeviceResponseTimeout = Math.Max(120, (int)timeout.TotalSeconds),
                ClientNumber = (uint)Random.Shared.Next(1, 65535), StrictCasing = false, UserAgentProductName = "GS.TestHarness"
            }));
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("COM cameras need Windows.");
        return OpenCom(device);
    }

    [SupportedOSPlatform("windows")]
    private static CameraAdapter OpenCom(string progId) => new(new ASCOM.Com.DriverAccess.Camera(progId));

    private sealed class CameraAdapter(ICameraV4 camera) : ILoadCamera
    {
        public void Connect() => camera.Connected = true;
        public void StartExposure(double seconds) => camera.StartExposure(seconds, true);
        public bool ImageReady => camera.ImageReady;

        public long ReadImage()
        {
            var image = camera.ImageArray;
            return image is Array array ? array.LongLength : 0;
        }

        public void Abort() { try { camera.AbortExposure(); } catch (Exception) { /* nothing to abort, or not abortable */ } }

        public void Dispose()
        {
            try { camera.Connected = false; } catch (Exception) { /* it may be gone already */ }
            (camera as IDisposable)?.Dispose();
        }
    }
}
