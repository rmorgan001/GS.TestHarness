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

/// <summary>The cameras the harness drives itself: exposures back to back, timed, with the scenario's other clients running beside them.</summary>
[Collection("LoadRun")]
public sealed class LoadCameraTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "gs-harness-camera-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        LoadRun.OpenOverride = null;
        LoadRun.LengthOverride = null;
        CameraDevices.Override = null;
        if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
    }

    private sealed class FakeCamera(bool failDownload = false, double extraMs = 0) : ILoadCamera
    {
        private long _readyAt;
        public int Started, Reads, Aborts;
        public bool Connected, Disposed;
        public void Connect() => Connected = true;
        public void StartExposure(double seconds) { Started++; _readyAt = Stopwatch.GetTimestamp() + (long)((seconds * 1000 + extraMs) / 1000 * Stopwatch.Frequency); }
        public bool ImageReady => Stopwatch.GetTimestamp() >= _readyAt;
        public long ReadImage() { Reads++; if (failDownload) throw new IOException("USB transfer failed"); Thread.Sleep(5); return 1_000_000; }
        public void Abort() => Aborts++;
        public void Dispose() => Disposed = true;
    }

    private const string Scenario = """
        { "id": "T", "name": "Camera", "minutes": 1,
          "clients": [ { "name": "reader", "count": 1, "read": ["RightAscension"], "hz": 10 },
                       { "name": "cam", "count": 1, "camera": { "role": "imaging1", "exposure": "400ms" } } ],
          "needs": { "motion": false, "mount": "simulator" } }
        """;

    private async Task<LoadOutcome> RunAsync(FakeCamera? camera, string? device = "ASCOM.Fake.Camera", string scenarioJson = Scenario)
    {
        var store = new ReportStore(Path.Combine(_folder, "Reports"));
        var fake = new FakeTelescope();
        LoadRun.OpenOverride = (_, _) => Task.FromResult<ITimedTelescopeSession>(new DirectSession(fake, 1));
        LoadRun.LengthOverride = TimeSpan.FromSeconds(3);
        if (camera is not null) CameraDevices.Override = _ => camera;
        var cameras = device is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["imaging1"] = device };
        var options = new RunOptions { AllowMotion = false, SafetyWarnings = true, Mount = MountKind.Simulator, CallTimeoutSeconds = 5 };
        return await LoadRun.ExecuteAsync(new LoadRunPlan(new TestTarget { Codebase = Codebase.GSServer, ProgId = "ASCOM.Fake.Telescope" }, Codebase.GSServer, options,
            new LoadArgs { Scenario = "T", Cameras = cameras }, LoadScenarios.Parse(scenarioJson).Scenario!, store), _ => Task.FromResult(GateDecision.Proceed), null, null, CancellationToken.None);
    }

    [Fact]
    public async Task The_harness_takes_exposures_back_to_back_and_times_them_beside_the_telescope_clients()
    {
        var camera = new FakeCamera(extraMs: 30);
        var outcome = await RunAsync(camera);
        var report = outcome.Report!;
        Assert.True(camera.Connected);
        Assert.True(camera.Disposed);
        Assert.InRange(camera.Started, 2, 8);                     // 3 s of 0.4 s exposures: no more than fit, and a busy PC can only make fewer
        Assert.InRange(camera.Reads, camera.Started - 1, camera.Started);   // the last may be cut off by the end of the run
        var members = report.Load!.Members;
        var overrun = members.Single(m => m.Member == "Camera.ExposureOverrun");
        Assert.True(overrun.ServiceP50 >= 25, $"{overrun.ServiceP50} ms"); // at least the 30 ms the camera added (a lower limit only: polling on a busy PC adds any amount)
        Assert.Contains(members, m => m.Member == "Camera.StartExposure" && m.Calls == camera.Started);
        Assert.Contains(members, m => m.Member == "Camera.ImageArray" && m.ServiceP50 >= 4);
        Assert.Contains(members, m => m.Member == "RightAscension" && m.Calls > 10);
        Assert.Contains(report.Load.Notes, n => n.StartsWith("Camera imaging1:") && n.Contains("exposures of 0.4 s"));
        Assert.DoesNotContain(report.Results, r => r.Outcome is Outcome.Fail or Outcome.Error);
    }

    [Fact]
    public async Task A_failed_download_is_an_error_of_the_camera_not_a_silent_gap()
    {
        var camera = new FakeCamera(failDownload: true);
        var report = (await RunAsync(camera)).Report!;
        Assert.Contains(report.Results, r => r.Id == "Load.Errors" && r.Member == "Camera.ImageArray" && r.Outcome == Outcome.Fail);
        Assert.Contains("USB transfer failed", report.Results.First(r => r.Member == "Camera.ImageArray" && r.Id == "Load.Errors").Actual);
    }

    [Fact]
    public async Task A_run_that_ends_in_mid_exposure_aborts_it_without_calling_it_a_failure()
    {
        var camera = new FakeCamera();
        var json = Scenario.Replace("400ms", "30s");
        var report = (await RunAsync(camera, scenarioJson: json)).Report!;
        Assert.Equal(1, camera.Started);
        Assert.Equal(1, camera.Aborts);
        Assert.DoesNotContain(report.Results, r => r.Id == "Load.Errors");
    }

    [Fact]
    public async Task A_camera_that_wasnt_named_or_cant_be_a_device_is_refused_before_anything_connects()
    {
        var missing = await RunAsync(null, device: null);
        Assert.Contains("imaging1", missing.Failure);
        Assert.Contains("--camera", missing.Failure);
        var bad = await RunAsync(null, device: "not a camera");
        Assert.Contains("ProgID", bad.Failure);
        Assert.Null(CameraDevices.Problem("ASCOM.ASICamera2.Camera"));
        Assert.Null(CameraDevices.Problem("alpaca://localhost:11111/0"));
    }

    [Fact]
    public void A_camera_client_is_checked_in_the_scenario()
    {
        string With(string client) => """{ "id": "T", "name": "T", "minutes": 1, "clients": [ """ + client + """ ], "needs": { "motion": false, "mount": "simulator" } }""";
        Assert.Empty(LoadScenarios.Parse(With("""{ "name": "c", "count": 1, "camera": { "role": "guide", "exposure": "2s", "gap": "1s", "download": false } }""")).Problems);
        Assert.NotEmpty(LoadScenarios.Parse(With("""{ "name": "c", "count": 2, "camera": { "role": "guide" } }""")).Problems);
        Assert.NotEmpty(LoadScenarios.Parse(With("""{ "name": "c", "count": 1, "camera": { "exposure": "2s" } }""")).Problems);
        Assert.NotEmpty(LoadScenarios.Parse(With("""{ "name": "c", "count": 1, "read": ["RightAscension"], "hz": 1, "camera": { "role": "guide" } }""")).Problems);
    }
}
