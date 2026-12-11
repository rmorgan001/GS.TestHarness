# GS Test Harness

[![Build](https://github.com/rmorgan001/GS.TestHarness/actions/workflows/build.yml/badge.svg?branch=main)](https://github.com/rmorgan001/GS.TestHarness/actions/workflows/build.yml)
[![Latest release](https://img.shields.io/github/v/release/rmorgan001/GS.TestHarness?label=release)](https://github.com/rmorgan001/GS.TestHarness/releases/latest)
[![License: GPL v3+](https://img.shields.io/badge/license-GPL--3.0--or--later-blue.svg)](LICENSE)

**Find out whether your GSServer build plays by the ASCOM rules, and if it doesn't, exactly what to fix.**

The harness puts a telescope driver through its paces over **ASCOM ITelescopeV4**. For every problem it finds, it tells
you four things:

1. **What's wrong**: what the driver actually did.
2. **What ASCOM expects**: with links to the ASCOM documentation or ConformU code each check is based on.
3. **How to fix it**: a concrete recommendation.
4. **Where to look**: the file and line in the server's source code, such as `Driver/Telescope.cs:1265`.

It never changes your code. It only recommends.

---

## Contents

- [Get started in two minutes](#get-started-in-two-minutes)
- [Your first run](#your-first-run)
- [Two ways to test](#two-ways-to-test)
- [Three tiers: from "what" to "why" to "fix"](#three-tiers-from-what-to-why-to-fix)
- [What gets checked](#what-gets-checked)
- [Point it at your source code](#point-it-at-your-source-code)
- [Reports](#reports)
- [Command line](#command-line)
- [Good to know](#good-to-know)
- [For developers](#for-developers)
- [License](#license)

---

## Get started in two minutes

### Option 1: download a release (recommended)

1. Grab **`GS.TestHarness-<version>-win-x64.zip`** from the **Assets** of the
   **[latest release](https://github.com/rmorgan001/GS.TestHarness/releases/latest)**.
2. Unzip it anywhere and run **`GS.TestHarness.exe`**.
3. Open **http://localhost:5207** in your browser.

That's it: no .NET install needed. Older versions are on the
[Releases page](https://github.com/rmorgan001/GS.TestHarness/releases).

### Option 2: run from source

You'll need the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```
git clone https://github.com/rmorgan001/GS.TestHarness.git
cd GS.TestHarness
dotnet run --project GS.TestHarness
```

Then open **http://localhost:5207**.

> **New here?** Click **Quick start** at the top of the page. It opens the help at a picture of the whole job, from
> adding a server to a clean report. The **?** at the top right opens the full help, which lists every check: its
> objective, how it's tested, how the result is verified, and what it's based on.

---

## Your first run

1. **Add a server.** Drag it onto the **Server** card. The harness talks to it one of two ways:
   - a **COM driver**, such as GSServer's `ASCOM.GS.Sky.Telescope` (Windows only), or
   - an **Alpaca server**, over the network. This also checks the Alpaca HTTP protocol itself: the management API,
     transaction IDs, the JSON reply shape, error numbers versus HTTP 400, parameter casing and UDP discovery.
2. **Tell it about the mount.** Under the server, set the **Mount** (simulator or real mount), the **Site hemisphere**,
   the flip angle and the timeouts. A checklist marks anything that looks wrong.
3. **Optionally, set the source code folder** so findings can name the exact file and line
   ([more below](#point-it-at-your-source-code)).
4. **Decide whether it may move the mount.** Motion is **off by default**: see the safety note below.
5. **Start the run** and read the results. Each problem comes with its fix.
6. **Go deeper.** If tier 1 found something that has a deeper test, the bar above the results offers tier 2, and then
   tier 3 ([what the tiers do](#three-tiers-from-what-to-why-to-fix)).

> [!WARNING]
> **Motion is off by default, and that's deliberate.** Turn it on only for a simulator, or for a real mount that is
> clear to move. Tracking and park state are put back afterwards. **SetPark**, which moves the saved park position, has
> its own separate switch.

---

## Two ways to test

The tabs across the top give you two kinds of test, plus **Options** (what a run is allowed to do).

### ASCOM Conformance Check

A full check of the driver against the ASCOM standard. Under it: **Run**, **Reports**, **Reviews** and **Summary**.

### ConformU Debug Log Test

Already have a ConformU run that complained? Hand the harness its **debug** log (drag and drop; a normal log is turned
away) and it follows up exactly those problems:

- The log's errors, issues and configuration alerts are grouped by ITelescopeV4 member.
- **Start run** checks only those members: just the groups that cover them, just the parts of each group that touch
  them, and only findings about them.
- For each of the log's problems it says whether the harness **reproduced** it, **didn't**, or **couldn't check** it.
- A property no check reached is read by a generated check. Anything nothing here can test is flagged for you to
  reproduce by hand.

It has its own **Run**, **Reports**, **Reviews** and **Summary**, showing only its runs.

---

## Three tiers: from "what" to "why" to "fix"

Both tests work in three tiers. Tier 1 always runs first. The next tier is offered only for problems that have a deeper
test, and only those members are tested again.

| Tier | ASCOM Conformance Check | ConformU Debug Log Test |
|:---:|---|---|
| **1** | Initial tests that find problems against the known ASCOM standards | Initial tests that check the problems already found in the ConformU log |
| **2** | Further tests within each problem area, with the source code reviewed, to find the core issue and possible fixes | The same, running or creating tests for the log's problems |
| **3** | Deep-dive tests that check tier 2's recommendations: a final analysis, a summary and the recommended fix | The same, for the log's problems |

Each run is linked to the one it follows up. **Tier 3 ends with a Summary finding**: whether it confirms or overturns
tier 2, and the final recommendation.

### What the diagnoses can tell you

Tiers 2 and 3 measure *why* something went wrong, not just *that* it did. A few examples:

- **RightAscensionRate / DeclinationRate**: is the rate really wrong, or were the position readings just too coarse
  for ConformU's measurement?
- **PulseGuide**: a stale position reading, a wrong guide rate, or time lost on every pulse?
- **Invalid arguments**: axes, directions, coordinates and settings out of range, and HTTP 400 from an Alpaca server.
- **Preconditions**: calls made with tracking off or during a slew.
- **Rate offsets** at tracking rates other than sidereal: still applied, or only read back wrong?
- **Members answering while disconnected**, **SlewSettleTime**, **AxisRates**, **DriverVersion** and the **COM
  registration**.
- **A lost connection or a hung call**: the checks involved are run again, which can take the server down again.

Each diagnosis tests around the problem and, if you've set the server's source, reviews the code (guards called, lines
commented out, where a setting is used) to name the core issue and the change to make. Recommendations follow your
**Mount** setting, so you get advice for GSServer's simulator or for a real mount as appropriate.

---

## What gets checked

| Group | What it covers |
|---|---|
| **Connection** | Connect / Connecting / Connected, Name, Description, DriverInfo, DriverVersion, InterfaceVersion |
| **Protocol** | *Alpaca only:* management API, ClientTransactionID / ServerTransactionID, reply JSON, ErrorNumber, HTTP 400, discovery |
| **Common** | SupportedActions, Action, DeviceState (compared with the individual properties) |
| **Capabilities** | Every `Can*` property, and CanMoveAxis |
| **Properties** | Every property: implemented when required, value in range, SiderealTime and UTCDate against this computer's clock |
| **Methods** | AxisRates, DestinationSideOfPier |
| **Settings** | Writes each setting back unchanged, tries invalid values (which must be refused), tracking rates, targets |
| **Motion** | Slews (sync, async, to target, alt/az), syncs, AbortSlew, MoveAxis, PulseGuide, tracking, rate offsets, SideOfPier |
| **ParkHome** | FindHome / AtHome, Park / Unpark / AtPark, what a parked mount must refuse, SetPark |
| **Tracking** | *Extended:* tracking on holds RA/Dec, tracking off lets RA follow sidereal time, rate offsets move at the rate set |
| **Clients** | *Extended:* one client disconnecting leaves another working, parallel reads from four clients, ten connect/disconnect cycles |
| **Registration** | *COM only, from the registry:* ASCOM Profile entry, ProgID → CLSID, server for 64- and 32-bit clients |
| **Performance** | Property read times (slow reads flagged), and any call that never answered |
| **Disconnected** | Disconnect, then NotConnected errors (only when no other client holds the device) |
| **ConformU** | *ConformU debug logs only:* reproduced / not reproduced / not checked for each of the log's problems, generated checks, and diagnoses |

**Extended checks** are off by default and add a few minutes: tracking drift, and several clients at once.

---

## Point it at your source code

Give the harness the server's source and its findings get much more useful: they name the code to change, such as
`Driver/Telescope.cs:1265`, and tier 2 can review the code itself.

- Under the server on each test, **paste a folder path** or **pick one with the folder button**. Folders that hold the
  driver file are marked.
- A **GitHub URL** works too. The repository is downloaded and read from a local copy.
- It's your own setting, saved in `source-folders.json` beside the reports folder.
- Left blank, there's no code review: findings don't name files, and tier 2 says the code wasn't reviewed.

**Only the right code gets reviewed.** For an Alpaca server, the harness checks that the server's name (from the
management API) appears in the source. If it doesn't, you get no code review and no file names, rather than advice
about the wrong code.

**GitHub access.** Public repositories need no token. If `GITHUB_TOKEN` is set, the download uses it first and retries a
failed request once anonymously. Private repositories need a valid token with access to the repository. The source card
and the command line say whether a download used a token or anonymous access (including retries), and never show the
token. Cached downloads record how they were fetched; older copies say that wasn't recorded.

---

## Reports

Every run is saved automatically to **`Documents\GS.TestHarness\Reports`** (change it with the `ReportsFolder`
setting), as JSON.

- **Download** any report as **Markdown** (ready to paste into an issue), **JSON** or **CSV**, or print / save it as
  **PDF** from the browser.
- **Every run has a reference** that starts with its tier and says which test made it: `RAC` for an ASCOM Conformance
  Check (such as `1-RAC0031`) or `RCU` for a ConformU Debug Log Test (such as `1-RCU0034`). A tier 2 follow-up is
  `2-RAC0032`.
- **Run groups.** **Reports** groups each tier 1 report with its tier 2 and tier 3 follow-ups. Pick one and **Reviews**
  and **Summary** show it; with none picked, they list nothing. Reviews add each tier 1 run's deepest findings.
- **Summary** lists the problem areas, each tier 1 problem with its tier 2 and 3 findings. Tick the ones you want and
  download them as **one Markdown file**, handy for handing to an AI coding agent.

---

## Command line

For scripts and build pipelines, `--run` checks one device and exits:

```
GS.TestHarness --run Alpaca --host localhost --port 31416 --device 0 [--motion] [--md report.md]
GS.TestHarness --run COM [--progid ASCOM.GS.Sky.Telescope]
```

Not sure what a run will do? Add `--dry-run`. It lists the groups the run would go through, which it would skip and
why, and any safety warnings, without connecting to the mount or moving anything.

| Option | What it does |
|---|---|
| `--progid <id>` | The COM driver to test (default `ASCOM.GS.Sky.Telescope`) |
| `--motion` | Allow the mount to move |
| `--setpark` | Allow SetPark, which moves the saved park position (needs `--motion` too) |
| `--gate stop\|skip\|proceed` | What to do when something looks unsafe before the mount moves: stop the run (default), skip the moving groups, or go on |
| `--no-safety-gate` | Don't check for anything unsafe before the mount moves |
| `--md <file>` | Also write the report as Markdown |
| `--groups <list>` | Only these check groups, comma-separated, such as `--groups Connection,Clients` (default: all) |
| `--extended` | Include the extended checks |
| `--no-writes` | Don't write any settings |
| `--no-protocol` | Skip the Alpaca protocol checks |
| `--no-disconnect` | Don't check the disconnected state (the client is still released at the end) |
| `--mount simulator\|real` | What's behind the driver: GSServer's simulator or a real mount |
| `--hemisphere north\|south` | The site's hemisphere |
| `--flip-angle <degrees>` | 0 to 90. Default 0 means "not known", so the SideOfPier flip isn't checked |
| `--drift-seconds <s>`, `--slew-timeout <s>`, `--call-timeout <s>` | Timing |
| `--source <folder or GitHub URL>` | The server's source code for this run (a GitHub repository is downloaded first) |
| `--conformu <debug log>` | Run the ConformU Debug Log Test instead: only the log's problem members, with the verdicts |
| `--follow <report id>` | Run the next tier for what that saved run found (pass the same `--conformu` log for a ConformU run) |
| `--dry-run` | Say what the run would do, and stop |

`--follow` is the only way to run tier 2 or 3 from the command line. When a deeper tier is available, a finished run
prints the `--follow` command for you.

**Exit codes:** `0` nothing failed, `1` failures or errors, `2` bad arguments.

---

## Good to know

**Connections are tidied up for you.** Testing releases the sidebar's client for the device and uses one main client
across the tiers; the final home operations reuse it. By default, every harness client for the tested device is
disconnected and disposed when testing finishes, is cancelled or fails. **Keep one connection after testing** hands one
connected client back to the sidebar after a completed run. Other applications' clients are never closed. **Check the
disconnected state** controls test coverage, not cleanup: command-line runs release their client even with
`--no-disconnect`. Cleanup results and failures are reported.

**If the device stops answering** part way through (a COM server crash, or an Alpaca server gone), the run stops with
one `CommunicationLost` error and keeps everything it found so far.

---

## For developers

```
dotnet test tests/GS.TestHarness.Tests
```

The tests run the checks against an in-memory mount (`FakeTelescope`). A compliant mount must produce no problems,
and each deliberate defect must be caught.

**Faster runs.** `MotionDefectTests` drives the simulated mount for about a minute per case (26 cases, over 20 minutes
in all). To leave them out:

```
dotnet test tests/GS.TestHarness.Tests --filter "FullyQualifiedName!~MotionDefectTests"
```

**CI.** Every push to `main` and every pull request is built and tested on Windows, without `MotionDefectTests`. A
weekly run, or a manual run of the **Build** workflow with **full** ticked, includes them.

**Releases.** First, in one pull request, move what's under **Unreleased** in [CHANGELOG.md](CHANGELOG.md) into a new
`## [1.4.0] - date` section and set `<Version>1.4.0</Version>` in `Directory.Build.props`. Merge it, then tag that
merge:

```
git tag v1.4.0
git push origin v1.4.0
```

The **Release** workflow builds the self-contained Windows zip and attaches it to a GitHub release. The release notes
are the version's CHANGELOG section, followed by GitHub's list of pull requests. It stops before building anything if
the tag and `Directory.Build.props` disagree, and it never changes `main`. A suffix such as `v1.4.0-beta.1` makes a
pre-release (`Directory.Build.props` still says `1.4.0`).

**Adding a check.** Every check in the catalog (`Engine/TestCatalog.cs`) says its tier and, for tiers 2 and 3, which
checks of the tier below it follows up. The tests fail if a new check doesn't. Each check also has its own number
(`Engine/TestNumbers.cs`) whose first digit is its tier: 1001 and up for tier 1, 2001 and up for tier 2, 3001 and up for
tier 3. A new check takes the next number of its tier, and **numbers are never reused**. The help's Diagnostic tiers
section lists which numbers follow up which. Tier 2 diagnoses for a conformance run's problems live in
`Engine/Checks/AreaDiagnostics.cs`.

---

## License

GNU General Public License v3.0 or later. See [LICENSE](LICENSE).
