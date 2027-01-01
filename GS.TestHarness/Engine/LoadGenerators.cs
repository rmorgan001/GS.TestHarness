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
using System.Reflection;

namespace GS.TestHarness.Engine;

/// <summary>Which load generators to run beside the clients.</summary>
public sealed record LoadGeneratorPlan(int CpuPercent = 0, bool Disk = false, bool Defender = false, int? CpuThreads = null, int DiskMb = 2048)
{
    public bool Any => CpuPercent > 0 || Disk || Defender;
}

/// <summary>
/// The load generators: a CPU hog and a disk load, each a child process of the harness (so the harness's own timing threads aren't
/// starved by them), and optionally a Defender scan. All are stopped at the end of the run, on cancel, and if the harness exits (a child watches
/// its parent).
/// </summary>
public sealed class LoadGeneratorSet : IAsyncDisposable
{
    /// <summary>How long a Defender scan may run.</summary>
    public static readonly TimeSpan DefenderLimit = TimeSpan.FromMinutes(30);

    /// <summary>How the harness starts its own worker: the app's own executable if there is one beside it, else <c>dotnet</c> and the assembly. The harness's tests replace it.</summary>
    internal static Func<IReadOnlyList<string>, ProcessStartInfo> Launcher { get; set; } = DefaultLauncher;

    private static ProcessStartInfo DefaultLauncher(IReadOnlyList<string> args)
    {
        var dll = Assembly.GetExecutingAssembly().Location;
        var exe = Path.ChangeExtension(dll, OperatingSystem.IsWindows() ? ".exe" : null);
        var info = File.Exists(exe) && !string.Equals(exe, dll, StringComparison.OrdinalIgnoreCase)
            ? new ProcessStartInfo(exe) : new ProcessStartInfo("dotnet") { ArgumentList = { dll } };
        foreach (var a in args) info.ArgumentList.Add(a);
        return info;
    }

    private readonly List<Process> _children = [];

    /// <summary>The worker processes (for the harness's own tests).</summary>
    internal IReadOnlyList<Process> Children => _children;
    private readonly List<string> _folders = [];
    private CancellationTokenSource? _defenderStop;
    private Process? _defender;

    /// <summary>What was started, and what couldn't be, for the report.</summary>
    public List<string> Notes { get; } = [];

    /// <summary>The generators running now, such as "CPU 80%" and "disk".</summary>
    public List<string> Running { get; } = [];

    /// <summary>Starts the generators. One that can't start stops the others and fails the run (a load test without its load isn't the test asked for); Defender is optional and only noted if missing.</summary>
    public static async Task<LoadGeneratorSet> StartAsync(LoadGeneratorPlan plan, CancellationToken token)
    {
        var set = new LoadGeneratorSet();
        try
        {
            var me = Environment.ProcessId.ToString();
            if (plan.CpuPercent > 0)
            {
                var threads = plan.CpuThreads ?? Environment.ProcessorCount;
                await set.StartWorkerAsync(["--load-worker", "cpu", "--percent", plan.CpuPercent.ToString(), "--threads", threads.ToString(), "--parent", me], token);
                set.Running.Add($"CPU {plan.CpuPercent}% on {threads} thread{(threads == 1 ? "" : "s")}");
            }
            if (plan.Disk)
            {
                var folder = Path.Combine(Path.GetTempPath(), $"gs-harness-load-{Environment.ProcessId}-{Guid.NewGuid():N}"[..40]);
                set._folders.Add(folder);
                await set.StartWorkerAsync(["--load-worker", "disk", "--mb", plan.DiskMb.ToString(), "--dir", folder, "--parent", me], token);
                set.Running.Add($"disk ({plan.DiskMb} MB copied back and forth on {Path.GetPathRoot(folder)})");
            }
            if (plan.Defender) set.StartDefender();
        }
        catch
        {
            await set.DisposeAsync();
            throw;
        }
        return set;
    }

    private async Task StartWorkerAsync(IReadOnlyList<string> args, CancellationToken token)
    {
        var info = Launcher(args);
        info.RedirectStandardInput = info.RedirectStandardOutput = info.RedirectStandardError = true;
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        var process = Process.Start(info) ?? throw new InvalidOperationException($"The {args[1]} load generator couldn't be started.");
        _children.Add(process);
        // The worker says "ready" once it is busy (the disk one after it has made its file), or "failed: why".
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        string? line;
        try { line = await process.StandardOutput.ReadLineAsync(timeout.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new InvalidOperationException($"The {args[1]} load generator didn't start in time."); }
        if (line is null || !line.StartsWith("ready", StringComparison.Ordinal))
        {
            var why = line?.StartsWith("failed:", StringComparison.Ordinal) == true ? line[7..].Trim() : (await process.StandardError.ReadToEndAsync(CancellationToken.None)).Trim();
            throw new InvalidOperationException($"The {args[1]} load generator couldn't start: {(why.Length == 0 ? "it ended at once" : why)}");
        }
        if (line.Length > 6) Notes.Add($"The {args[1]} load generator: {line[6..].Trim()}.");
    }

    /// <summary>Starts a Defender quick scan if MpCmdRun.exe is there; it is stopped at the end of the run or after 30 minutes.</summary>
    private void StartDefender()
    {
        var path = FindDefender();
        if (path is null)
        {
            Notes.Add("The Defender scan was skipped: MpCmdRun.exe wasn't found.");
            return;
        }
        try
        {
            _defender = Process.Start(new ProcessStartInfo(path, "-Scan -ScanType 1") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Notes.Add($"The Defender scan couldn't be started: {ex.Message}");
            return;
        }
        Running.Add("Defender scan");
        _defenderStop = new CancellationTokenSource(DefenderLimit);
        var scan = _defender;
        _defenderStop.Token.Register(() => Kill(scan));
    }

    internal static string? FindDefender()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var platform = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Microsoft", "Windows Defender", "Platform");
        if (Directory.Exists(platform))
            foreach (var dir in Directory.GetDirectories(platform).OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
                if (Path.Combine(dir, "MpCmdRun.exe") is { } p && File.Exists(p)) return p;
        var classic = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Windows Defender", "MpCmdRun.exe");
        return File.Exists(classic) ? classic : null;
    }

    private static void Kill(Process? p)
    {
        try { if (p is { HasExited: false }) p.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { /* already gone */ }
    }

    /// <summary>Tells each worker to stop (it sees its input close), waits for it to clean up, then ends any that haven't; removes their files.</summary>
    public async ValueTask DisposeAsync()
    {
        _defenderStop?.Dispose();
        Kill(_defender);
        foreach (var child in _children)
        {
            try { child.StandardInput.Close(); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException) { /* already closed */ }
        }
        foreach (var child in _children)
        {
            try
            {
                using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await child.WaitForExitAsync(wait.Token);
            }
            catch (OperationCanceledException)
            {
                Kill(child);
                // Its files can't be removed until it has really gone.
                try { child.WaitForExit(5000); }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { /* never started, or already gone */ }
            }
            child.Dispose();
        }
        foreach (var folder in _folders)
        {
            try { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Notes.Add($"The disk load's files in {folder} couldn't be removed: {ex.Message}"); }
        }
        _children.Clear();
    }
}

/// <summary>The child process that <see cref="LoadGeneratorSet"/> starts (<c>--load-worker cpu|disk ...</c>): it makes the load until its input closes or its parent ends.</summary>
public static class LoadGeneratorWorker
{
    public static bool IsWorker(string[] args) => args.Contains("--load-worker", StringComparer.OrdinalIgnoreCase);

    public static int Run(string[] args)
    {
        string? Value(string name)
        {
            var i = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }
        var kind = Value("--load-worker");
        using var stop = new CancellationTokenSource();
        // Stops when the harness closes our input, or when it ends.
        new Thread(() => { try { while (Console.In.Read() >= 0) { } } catch (IOException) { } stop.Cancel(); }) { IsBackground = true }.Start();
        if (int.TryParse(Value("--parent"), out var parent))
            new Thread(() =>
            {
                try { using var p = Process.GetProcessById(parent); p.WaitForExit(); } catch (ArgumentException) { }
                stop.Cancel();
            }) { IsBackground = true }.Start();
        using var timer = new LoadEngine.HighResolutionTimer();
        try
        {
            return kind switch
            {
                "cpu" => Cpu(int.TryParse(Value("--percent"), out var pc) ? Math.Clamp(pc, 1, 100) : 50,
                    int.TryParse(Value("--threads"), out var th) ? Math.Max(1, th) : Environment.ProcessorCount, stop.Token),
                "disk" => Disk(int.TryParse(Value("--mb"), out var mb) ? Math.Max(1, mb) : 2048, Value("--dir") ?? Path.Combine(Path.GetTempPath(), "gs-harness-load"), stop.Token),
                _ => Fail($"unknown generator {kind}")
            };
        }
        catch (Exception ex)
        {
            return Fail(ex.Message);
        }
    }

    private static int Fail(string why)
    {
        Console.Out.WriteLine("failed: " + why.ReplaceLineEndings(" "));
        Console.Out.Flush();
        return 1;
    }

    /// <summary>Each thread is busy for <paramref name="percent"/> of every 10 ms, at normal priority.</summary>
    private static int Cpu(int percent, int threads, CancellationToken token)
    {
        var busyTicks = Stopwatch.Frequency / 1000 * 10 * percent / 100;
        var cycle = Stopwatch.Frequency / 100;
        var workers = Enumerable.Range(0, threads).Select(_ => new Thread(() =>
        {
            while (!token.IsCancellationRequested)
            {
                var start = Stopwatch.GetTimestamp();
                while (Stopwatch.GetTimestamp() - start < busyTicks) { }
                var idle = cycle - (Stopwatch.GetTimestamp() - start);
                if (percent < 100 && idle > Stopwatch.Frequency / 1000) Thread.Sleep((int)(idle * 1000 / Stopwatch.Frequency));
            }
        }) { IsBackground = true }).ToList();
        workers.ForEach(t => t.Start());
        Console.Out.WriteLine("ready");
        Console.Out.Flush();
        token.WaitHandle.WaitOne();
        workers.ForEach(t => t.Join(2000));
        return 0;
    }

    /// <summary>Copies a file of <paramref name="mb"/> MB back and forth, unbuffered where the drive lets it, so the disk is used and not the cache.</summary>
    private static int Disk(int mb, string folder, CancellationToken token)
    {
        Directory.CreateDirectory(folder);
        var root = Path.GetPathRoot(Path.GetFullPath(folder))!;
        var free = new DriveInfo(root).AvailableFreeSpace;
        var need = (2L * mb + 512) * 1024 * 1024;
        if (free < need) return Fail($"{root} has {free / 1048576} MB free, and the disk load needs {need / 1048576} MB.");
        var a = Path.Combine(folder, "a.bin");
        var b = Path.Combine(folder, "b.bin");
        const int Chunk = 1 << 20;
        // Sector-aligned memory for unbuffered I/O: a pinned array, and the offset into it that is 4096-aligned.
        var raw = GC.AllocateUninitializedArray<byte>(Chunk + 4096, pinned: true);
        var offset = (int)((4096 - (long)System.Runtime.InteropServices.Marshal.UnsafeAddrOfPinnedArrayElement(raw, 0) % 4096) % 4096);
        var buffer = raw.AsMemory(offset, Chunk);
        new Random(1).NextBytes(buffer.Span);
        var options = FileOptions.WriteThrough | (FileOptions)0x20000000; // FILE_FLAG_NO_BUFFERING
        var unbuffered = true;
        Microsoft.Win32.SafeHandles.SafeFileHandle Open(string path, FileMode mode, FileAccess access)
        {
            try { return File.OpenHandle(path, mode, access, FileShare.None, options); }
            catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
            {
                unbuffered = false;
                return File.OpenHandle(path, mode, access, FileShare.None, FileOptions.WriteThrough);
            }
        }
        using (var h = Open(a, FileMode.Create, FileAccess.Write))
            for (long i = 0; i < mb && !token.IsCancellationRequested; i++) RandomAccess.Write(h, buffer.Span, i * Chunk);
        Console.Out.WriteLine(unbuffered ? "ready" : "ready unbuffered I/O wasn't available here, so the cache may absorb some of it");
        Console.Out.Flush();
        var (from, to) = (a, b);
        while (!token.IsCancellationRequested)
        {
            using (var src = Open(from, FileMode.Open, FileAccess.Read))
            using (var dst = Open(to, FileMode.Create, FileAccess.Write))
                for (long i = 0; i < mb && !token.IsCancellationRequested; i++)
                {
                    var n = RandomAccess.Read(src, buffer.Span, i * Chunk);
                    if (n <= 0) break;
                    RandomAccess.Write(dst, buffer.Span[..n], i * Chunk);
                }
            (from, to) = (to, from);
        }
        try { Directory.Delete(folder, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return 0;
    }
}
