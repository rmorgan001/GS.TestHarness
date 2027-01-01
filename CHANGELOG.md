# Changelog

What changed in each release of GS Test Harness. Downloads are on the [Releases page](https://github.com/rmorgan001/GS.TestHarness/releases).

**Making a release:** in one pull request, move what's under **Unreleased** into a new `## [x.y.nn] - yyyy-mm-dd` section and set `<Version>x.y.nn</Version>` (the patch is two digits and goes up by one each release: 1.5.02, then 1.5.03; earlier releases are 1.5.1 and before) in `Directory.Build.props`. Merge it, then push the tag `vx.y.nn` on that merge. The release workflow uses the section as the release's notes, and stops if the tag and `Directory.Build.props` disagree.

## [Unreleased]

## [1.5.05] - 2027-01-01

Fixes from a review of the whole codebase.

### Fixed
- **Sending the mount home can be stopped.** Stop during a Go home now ends the wait and sends AbortSlew; a FindHome that times out is aborted too. Before, Stop did nothing until the move finished.
- **Closing the harness during a run stops the run** and gives it up to 10 seconds to finish, before the connections are released.
- **A sync the driver should have refused is undone.** When `SyncToCoordinates` or `SyncToAltAz` wrongly accepts an invalid value, the harness syncs back to where the mount was, so later checks and the mount itself aren't left with a wrong pointing model.
- **Tracking and park state are put back only when they were read.** A `Tracking` or `AtPark` read that failed at the start of a group is no longer taken as "off" and written back at the end.
- **`--run Load --follow <id> --dry-run` is refused** (exit code 2). Before, `--dry-run` was ignored and a real run started.
- **Wrong verdicts in the checks:**
  - Alpaca discovery matched the port as text, so port 80 matched a server on 8080.
  - A COM driver registered as `mscoree.dll`, or by a relative path, was reported as "a program that isn't there".
  - An error reading a rate offset was reported as "still reads the offset", and a check that measured nothing was reported as passing.
  - The PulseGuide argument check ran with tracking off and blamed the driver for refusing.
  - A mount that couldn't be unparked, or was left parked by the AbortSlew-during-Park check, gave a false FindHome failure.
  - Moving both axes could pick a rate between two `AxisRates` ranges.
  - A tier 3 result explained by reading resolution was reported as "not reproduced".
  - Connection diagnoses misreported clients that disagree, a sequence that stopped part-way, and a setup page that couldn't be requested.
  - A request with no HTTP answer is reported as that, not as "HTTP 0"; a `Connecting` that can't be read is reported at once, not after 30 seconds.
- **Load test:** time the server spent on the reads before a slew or sync is no longer counted as the harness being late; the run's length no longer includes the closing reads; a calls CSV that can't be written fails before the run, not after it; a refused PulseGuide no longer opens an outage; a scenario shorter than a minute no longer repeats for zero minutes at tier 3; stopping while a load generator starts is reported as stopped.
- **Mount emulator:** a command with data that isn't hex is answered `!3` and no longer ends the link; `report` can no longer fail while the server is polling; bad arguments print `failed:` and exit.
- **Command line:** a `--port`, `--device` or timeout that isn't a number is an error (exit code 2), not silently the default; a `--md` file that can't be written no longer crashes after the run.
- **Pages:** progress bars were empty on a PC whose regional format uses a decimal comma; a page left while its reports were loading stayed subscribed; a dialog left open when the browser tab closed kept its connection to the mount; a damaged report no longer breaks the print page.
- **Files:** a weights file with no weights, a report with missing parts, or a server list with an empty entry no longer stops the harness starting or listing; replacing the downloaded source keeps the old copy if the new one can't be put in place; source folders such as `Latest` are no longer taken for test folders.

### Changed
- **A release is built and tested before it is published.** The release workflow runs the same tests as the Build workflow on the tagged commit, and stops if any fail or none ran.
- **Tests no longer depend on how fast the PC is** in the places the review found: tight upper limits on real time and fixed sleeps before a check are replaced by lower limits, signals from the fakes, and polling with a 30 second limit.

## [1.5.04] - 2026-12-20

### Changed
- **The spread and worst-case dispatch limits are for information only.** `pulse-dispatch-spread-ra`, `pulse-dispatch-spread-dec` and `pulse-dispatch-max` still show their figure and the limit it is read against, for every slot, but no longer fail the run: they have `"informational": true` in `limits.json`, and a report shows them as `info`. Across repeated six-slot S3 runs against one baseline these tail figures moved by more than any margin a baseline gives them (slot 2's Dec spread was 5.0, 13.2, then 18.2 ms, its worst case 24, 33, then 37 ms), so as a gate they failed on runs where nothing had changed. The typical limits, which repeat to within 0.7 ms, still judge the run. A figure with no data is still "not measured".

## [1.5.03] - 2026-12-20

### Added
- **A run on several slots reads each slot's own server figures, and `--baseline` sets each slot's limits.** Before, the server's figures were read only through the control client, which sits on the first slot, so a six-slot run judged slot 1 alone and said nothing about a real mount on slot 6. Now every slot gets its own control client, the report keeps each slot's figures (`SlotServers`, one "Server figures (slot N)" section each), and the server-figure limits (dispatch typical, spread and worst, health) are judged once per slot, named `id@slotN`, each against that slot's limits. `--baseline` can be given more than once: a report made on one slot sets that slot, and a report of a several-slot run sets every slot it holds from that slot's own figures. A slot with no baseline keeps the default limits. A run on one slot is as before.
- **`--baseline` also sets the spread and worst-case dispatch limits, from a baseline run of the same scenario.** Six guiders on one Sky-Watcher link spread more than one does (S3 on mount 6: Dec spread 8.4 ms, worst 21.7 ms, against 5 ms and 20 ms from one guider), so a limit set from a one-guider run would fail a fair six-guider run. The spread limits (`pulse-dispatch-spread-ra`/`-dec`, kept between 5 and 30 ms) and the worst limit (`pulse-dispatch-max`, between 20 and 60 ms) are now set from the baseline only when the baseline report is of the same scenario as the run; given another scenario's report they keep their defaults, and the limit set's origin says so. The typical limits still take any baseline of the server. A limit marked `"baselinePerScenario": true` in `limits.json` works this way.

## [1.5.02] - 2026-12-20

### Added
- **Pulse dispatch is judged per axis, by its typical level and its spread.** A Sky-Watcher mount answers one command at a time, and a pulse needs one command on an axis that is already running and three on a stopped one, so the second axis of a guide cycle waits for the first (about 11 ms on a real mount at 115200, against a round trip of about 2.4 ms). Each axis now has `pulse-dispatch-typical-ra` / `-dec` (median dispatch, ≤ 12 ms by default) and `pulse-dispatch-spread-ra` / `-dec` (how far p99 is above the median, ≤ 5 ms, which is what a late pulse looks like). Both axes are judged the same way, so RA can't slip unnoticed while Dec is the slow one. The server reports a median, not a mean, so the typical figure is the median.
- **`--baseline <report>` sets each axis's typical dispatch limit from the server's own normal.** Give it a saved Load report of a clean run (one guider is best) on the same server, and each typical limit becomes that axis's median dispatch in the run plus 10% or 1 ms, whichever is more, so each server is judged against itself and not one number. Each result is kept between 5 and 25 ms (`baselineMin` and `baselineMax` in `limits.json`), so a lucky baseline can't make it stricter than the plan allows and a bad one can't make it outrageous. An axis the baseline didn't measure keeps its default; a report of another server, or with no server pulse figures, is refused.

### Changed
- **The PulseGuide call limit is now p99 ≤ 100 ms (was 15 ms).** A PulseGuide call returns once the mount's start reply arrives, so it includes the serial link; on the simulator it takes about 25 ms. The server's own dispatch time is judged by the typical and spread limits.
- **A PulseGuide the mount refuses is counted as refused, not as an error.** ASCOM lets PulseGuide raise InvalidOperationException when the pulse can't be effected: the mount is slewing or not tracking, or a pulse is already running. Such a call is now counted as refused (the report has a `Load.Refused` finding with the first message, and the console line ends `refused N`), no longer fails the run, and is left out of the PulseGuide timings. A call that fails any other way, or hangs, is still an error. The harness can't tell a refusal ASCOM allows from one that points at a bug: read the message.

### Removed
- **The fixed dispatch p99 ≤ 5 ms limit** (`pulse-dispatch-p99`). On a request/reply link the second axis of a guide cycle can't meet it. The typical and spread limits together bound p99 to about the typical limit plus 5 ms, and worst ≤ 20 ms still stops a hard outlier. A limits file of your own can still use the figure `pulseDispatchP99`.

## [1.5.1] - 2026-12-19

### Fixed
- **A Load run on more than one GS.Mounts slot failed before it started** with `IndexOutOfRangeException`: the control client chose slot -1. It now takes the first slot (1.4.0 and 1.5.0 had this).

### Changed
- **A Load run turns tracking on when its pulses need it.** A mount that isn't tracking refuses every PulseGuide, so a client that pulses now finds tracking off, turns it on (the report says so) and turns it off again at the end. A mount that can't be told to track is noted, and its pulses are refused as before.

## [1.5.0] - 2026-12-19

### Added
- **The performance test plan's scenarios are built in.** The Load test now ships S1 to S4, S6 to S8, S10 to S14 and P1 to P5 beside S5 and S15, so `--run Load --scenario S3` (or P2, and so on) runs the plan's scenario. S5 and S15 now match the plan: S5 is six slots with a pulse a second on both axes and a slew a minute on two slots; S15 unplugs and replugs the mount's lead, then power-cycles the shared hub, with the cameras downloading. Each file's first line says what must be done by hand (the browsers and phones for S6 and P4, the power plan for P5, the focuser and filter wheel for S13). S9 (cold start) has no file, because it is a reboot, not a run.

## [1.4.0] - 2026-12-19

### Changed
- **The harness can drive the cameras itself.** A scenario client with `"camera": { "role": "imaging1", "exposure": "2s", "gap": "0s", "download": true }` takes exposures back to back on its own thread (STA for COM), so a real-mount run's camera traffic is the same every time instead of depending on a capture app and a prompt. Name each camera's device with `--camera imaging1=ASCOM.YourCamera.Camera` (or `alpaca://host:port/0`, or the Cameras field on the tab); a missing or unusable device is refused before anything connects. The report times the call that starts an exposure (`Camera.StartExposure`), how long past its length the image took to be ready (`Camera.ExposureOverrun`) and the read of the image (`Camera.ImageArray`), counts failed transfers as errors, and notes how many exposures were taken. The telescope limits don't judge the camera's calls. An exposure still going when the run ends is aborted, not counted as a failure.
- **Guided mode for the real-mount Load scenarios.** A scenario's `prompt` events are now shown: on the Load Test tab as a full-width "Your turn" banner with a countdown and a **Done** button, at the command line as a line to answer with Enter. The user has 60 seconds; the harness times when each was shown and done, and a step not done is marked missed (a `Load.Prompt` warning) while the run carries on. A prompt that says what it expects (`"expect": "outage"` or `"recovery"`) is judged by the client's own record of when its calls began and stopped failing (`Load.Recovery`): calls must fail within 2 s of the lead being pulled and answer again within 30 s of it being put back; whether the mount was left safe isn't measured. A real-mount scenario won't start until the USB topology and each camera's role (`--camera imaging1=ZWO ASI2600`, or the Cameras field) are filled in. `S15.json` is a draft (unplug, then plug back in) until the performance test plan is to hand; S10–S14 are not written yet. The report lists the prompts and when calls failed.
- **Tiers 2 and 3 for the Load test.** `--run Load --follow <report>` (or **Run Tier 2/3** under a Load run's results) goes deeper into a run's failed limits. Tier 2 runs a focused scenario for each (`F-pulse` for the pulse limits, `F-reads` for the rest, in the Load files) and reads the server's own figures to say where the delay came from: the stage that waited longest (5 ms or more) among lock wait, thread wake, link queue, the mount link's round trip and GC pauses, or a PC or server process averaging 90% CPU. With the server's source folder set it lists the lines near `PulseGuide` that hold locks, start threads, queue on the link, allocate or spin. Tier 3 runs the failing scenario three times (at most 5 minutes each unless `--minutes` says otherwise, and says so), confirms the cause when the limit failed in two or more with the same cause, compares with the earlier run, and ends with a Summary finding and the recommended fix. Each tier is a numbered `RLT` report that follows the one below; the repeats aren't reports of their own. New checks Load.Diagnose (2023), Load.Confirm (3007) and Load.Summary (3008). `--emulator` events and the other options apply to a follow-up too.
- **A mount emulator for the Load test.** `GS.MountEmulator` is a console program that answers like a Sky-Watcher mount (the older commands and the advanced `:X` set GS.Mounts polls with, moving axes, gotos, rates) over a virtual serial port (one end of a com0com pair, which the harness doesn't ship) or UDP (11880 by default). Replies take a modelled time (1–2 ms plus the wire time at the baud rate, with jitter). `--run Load --emulator COM21:COM22` (the server connects to the first port, the emulator answers on the second; or `udp[:port]`, repeated for each slot) starts it before the clients, and a missing virtual pair says how to get one. Scenario events `slowreply` (with `ms`), `silence` (with `ms`), `badreply` and `unplug` set faults off on cue. The emulator times every command and finds each guide pulse from the commands themselves, so the report shows each pulse's length as the mount saw it and the delay from the harness's PulseGuide call to the start command, and the pulse accuracy limits are judged from that rather than from the server's own account. It ships in the release zip's `Emulator` folder, and the Load Test tab has a field for it.
- **Load generators, PC information and the CPU of the harness and the PC.** `--cpu <percent>` (or a scenario's `load.cpu`) runs busy threads for that share of every 10 ms, `--disk` copies a 2 GB file back and forth unbuffered on the system drive, and `--defender` starts a Defender quick scan (stopped at the end or after 30 minutes; skipped with a note if `MpCmdRun.exe` isn't there). The CPU and disk loads run in child processes of the harness, so its own timing threads aren't starved, and stop when the run ends, on Stop, or if the harness exits. Every Load report now records the PC (CPU, cores, RAM, system disk type, Windows build, power plan, mains or battery, harness version, and a hand-written `--usb-topology`), the harness's and the PC's CPU sampled each second, and the server's own process CPU and working set read from Windows (a COM server from its `LocalServer32` path, a local Alpaca server by its port), which now also judge the server CPU and working-set limits when the server reports none. The Load Test tab has the same switches.
- **The Load test reads the server's own figures.** A server that lists `gs.linkstatistics` in `SupportedActions` (GS.Mounts over COM, GreenSwampAlpaca over Alpaca) is reset with `gs.metrics.reset`, then read through the harness's control client at the start, every minute and at the end: lane figures, pulse lock wait, wake, dispatch and accuracy, health checks and process figures. The limits for pulse dispatch, pulse accuracy, health, server CPU and working set growth (after the first hour) are now judged from them. A GS.Mounts driver without the actions falls back to its mount API's link figures (read only, never connected); any other server is measured from the client side and the report says so. GS.Mounts' drivers are `ASCOM.GS.MountN.Telescope` (the earlier `ASCOM.GS.Mounts.TelescopeN` is not used).
- **A Load run is judged against limits.** `TestFiles/Load/limits.json` (copy it to `Documents\GS.TestHarness\Load` to tune, or give another with `--limits`) holds the spec's limits. A run gets one finding per limit: pass, fail, or skipped as **not measured** when the figure needs the server, the emulator, the process or the mount (read in later steps) or the client isn't on the server's PC. The report shows the limits table, a one-line results row for the performance test plan (its columns are my guess until the plan is to hand), and a comparison with the last run of the same scenario on this PC and device, or with `--compare <report>`. A bad limits file or compare reference is refused before anything connects.
- **A Load Test tab.** A third test beside the conformance check and the ConformU debug log test: pick a server, a scenario, minutes, a client multiplier and (GS.Mounts) slots, and run it through the same safety dialog, progress bar and Stop. Its Reports list shows only Load runs (the other tests' lists no longer mix them in), and a Load report shows its member tables and downloads the CSV of every call. Its Reviews and Summary list the run's failed findings (errors, hung calls, an overloaded harness) the same way; judging the figures against limits comes with pass evaluation.
- **Report references know three tests, ready for the Load test.** A report now has a test kind (conformance check, ConformU debug log test or Load test) in place of a ConformU yes/no, and `RLT` references (such as `1-RLT0001`) are found like `RAC` and `RCU` ones. Existing reports and references are unchanged.
- **`--run Load` and a GS.Mounts server type, ready for the Load test.** The command line reads the Load options (`--scenario`, `--minutes`, `--slots`, `--clients`, `--cpu`, `--disk`, `--emulator`, `--compare`, `--limits`) and takes the server from `--progid` (COM) or `--host` (Alpaca), refusing both or neither. `--dry-run` says what it understood and refuses a scenario that can't run there (S3 off GS.Mounts, S10-S15 without `--mount real`); the engine itself comes later. GS.Mounts is a new COM server type with its own saved source folder.
- **Somewhere for the Load test's files.** The built-in scenarios and limits will ship in `TestFiles\Load` beside the app. A copy in `Documents\GS.TestHarness\Load` replaces the built-in file of the same name, so nothing has to be edited in the install folder.
- **Load scenario files.** A scenario is a JSON file (clients, what each reads, pulses or slews, timed events, load generators and what it needs); one that can't be run is refused with every reason. `--run Load --dry-run` now lists a scenario's clients and events. `S5` (the guiding storm) is the first built-in scenario.
- **`--run Load` runs a scenario.** It connects one client to ask the pre-motion gate (and to say who the device is), then makes the scenario's clients, each its own driver connection on its own thread, and times every call from inside. The report is saved as an `RLT` report (such as `1-RLT0001`) with a percentile table per member, errors, pulse lengths as the clients saw them, and a CSV of every call beside it. It exits 1 if the harness fell behind its own schedule or calls failed or hung. Limits, `--compare`, `--follow`, the load generators and the emulator come in later steps.

### Fixed
- **A run no longer depends on the pages watching it.** Each listener to a run's progress is now told on its own, so a browser tab that has closed (or any page that fails) can't stop the run or keep the other pages from hearing about it. This matters most for long runs.

## [1.3.4] - 2026-12-11

### Changed
- **The RightAscensionRate / DeclinationRate diagnosis needs stronger evidence before it calls a small offset wrong**: four standard errors instead of three (and still at least 10%). With jittery position readings, three standard errors called a right rate wrong in about 1 run in 60; four, in about 1 in 600. A small rate error now has to be slightly larger to be reported (#22).

## [1.3.3] - 2026-12-10

### Changed
- **The version is set before a release, not after.** The pull request that prepares a release now sets the version in `Directory.Build.props` along with its changelog section. The release workflow checks that the tag matches it, and no longer pushes a version commit to main afterwards (#21).

No changes to the app itself since 1.3.2.

## [1.3.2] - 2026-12-10

### Added
- **Release notes for every release**, in [CHANGELOG.md](https://github.com/rmorgan001/GS.TestHarness/blob/main/CHANGELOG.md). Each release's notes now come from its section there, followed by GitHub's list of pull requests (#19).

No changes to the app itself since 1.3.1.

## [1.3.1] - 2026-12-10

### Changed
- **A friendlier README**: a two-minute quick start, a step-by-step first run, the three tiers explained with examples, and every command-line option in one table, including `--dry-run`, `--gate`, `--no-safety-gate`, `--progid`, `--hemisphere` and `--groups`, which weren't documented before (#18).

No changes to the app itself since 1.3.0.

## [1.3.0] - 2026-12-10

### Added
- **Alpaca discovery finds devices on every network interface**, over both IPv4 and IPv6, so a PC with several network adapters no longer misses a server. Based on ConformU's Finder (#11, thanks Principia4834).
- **Four new connection checks** in the Clients group: disconnecting a client that never connected, disconnecting twice, releasing a client without disconnecting it, and whether a client that reads Connected as true is answered straight away (#12).
- **`--groups` on the command line** runs only the check groups you name, such as `--groups Connection,Clients` (#12).
- **Continuous integration**: every push to main and every pull request is built and tested, with the slow motion tests run weekly or by hand (#14).

### Fixed
- The RightAscensionRate and DeclinationRate diagnosis no longer mistakes the simulator's position jitter for a wrong rate. Readings taken at a fixed interval could line up with the simulator's 20 ms tick and turn the jitter into a false slope (#15, #16).
- The tier 3 SlewSettleTime diagnosis no longer mistakes reading jitter for the mount still creeping after a slew. The jitter was measured at the pole, where it looks almost zero on the sky, but used where the slews end, about 10° lower (#17).

### Removed
- The DeviceState Epoch check, added in #12, was taken out again (#13).

## [1.2.0] - 2026-12-03

### Added
- **Lost connections and hung calls get a tier 2 diagnosis**: the checks that were running are run again, and their code is reviewed for the call that fails or the wait that never ends. A lost connection now records the call that failed (#9).
- **Smaller and larger text buttons** in the header (#10).

### Changed
- **The harness releases its connections after testing by default.** Runs used to leave COM drivers running and Alpaca servers with orphaned connections. Now every harness client for the tested device is disconnected and disposed when a run finishes, is cancelled or fails, and the cleanup is reported. **Keep one connection after testing** hands one back to the sidebar instead. Other applications' clients are never closed (#8, thanks Principia4834).

### Fixed
- Bugs found in code review.

## [1.1.1] - 2026-11-23

### Added
- **What became of a ConformU log's problems**: the Summary tab and downloads now say, for each problem in the log, whether it was reproduced, not reproduced or couldn't be checked.

### Fixed
- The home check connects its own client when the driver refuses to share one.

## [1.1.0] - 2026-11-22

### Added
- **Tiers 1 to 3 can chain automatically**, ending with a finished dialog and **suggested tests**. Suggested tests are drafted, grouped and kept between runs, and their titles name the real findings.
- **Test weights**: adjust and save how much each test counts, and the safety limit. A live failed-weight total stops a tier early for safety. Weights can be exported and imported as JSON, have their own Weights tab, and are recorded in each report.

### Fixed
- GitHub source downloads retry anonymously when a token fails (#7, thanks Principia4834).

## [1.0.2] - 2026-11-22

### Changed
- A run now stops with a clear error when InterfaceVersion can't be read, or isn't 3 or 4.
- On a real mount, rate readings too coarse for ConformU's measurement are reported as Info, not as a driver fault: it's the hardware's step size.
- Reviews and Summary list nothing until you pick a run group.
- The README links to the latest Windows release, and local builds report the released version.

## [1.0.1] - 2026-11-21

The first release.

### Added
- **ASCOM ITelescopeV4 compliance checks** for COM drivers and Alpaca servers: connection, the Alpaca protocol, capabilities, properties, methods, settings, motion, park and home, tracking, several clients, COM registration, performance and the disconnected state.
- **ConformU Debug Log Test**: drop in a ConformU debug log to check just its problems, with a verdict on each (#2, #3).
- **Diagnostic tiers**: tier 1 finds problems, tier 2 tests the problem area and reviews the server's source code for the core issue and its fix, and tier 3 checks that recommendation. Every test has a number whose first digit is its tier.
- **Diagnoses** for RightAscensionRate / DeclinationRate (telling a wrong rate from readings too coarse to measure, or a single stray reading), PulseGuide, SlewSettleTime, invalid arguments, preconditions, rate offsets, clients, Action and discovery (#4, #5).
- **Source code review**: point the harness at the server's source folder or a GitHub repository, and findings name the file and line to change.
- **Safety first**: motion is off by default, a run asks you to confirm the mount is at home before it moves it, and a pre-motion gate lets you proceed, skip or stop when something looks unsafe. Checks that move the mount run last.
- **Meridian flip checks** around a flip angle setting, and a Site hemisphere setting to check SiteLatitude's sign.
- **Reports** saved for every run, with references such as `1-RAC0031`, run groups across tiers, Reviews, a Recommendations list and a Summary to download as one Markdown file. Downloads in Markdown, JSON and CSV, or print to PDF.
- **A command line** (`--run`) for scripts and build pipelines, including `--conformu` and `--follow`.
- **Day, Dusk and Night themes**, plus a custom theme you can edit, export and import.
- **Built-in help** listing every check, and a Quick start guide.
- **A release workflow**: a version tag builds the self-contained Windows zip.
