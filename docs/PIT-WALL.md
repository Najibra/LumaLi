# Pit Wall and GPU Guard: what your GPU is doing while you play

Pit Wall is a layout for the 8.8" screen. It shows the game you're playing, every app that is using your graphics card, and how much graphics memory is left. It sits on the screen beside your monitor, so you see all of this without an overlay and without alt-tabbing.

It was inspired by [gputaskman](https://github.com/shanselman/gputaskman), a terminal GPU task manager for AI and LLM workloads. Pit Wall shares no code with it and asks a gamer's question: *what is getting in the way of my game?*

## What it shows

**Left, the game in front.** Its name and frame rate, and the three readings that tell "smooth" apart from "fast":

- **1% low**: the frame rate of the slowest 1% of frames over the last 10 seconds.
- **Frame time**: the average time per frame over the last second, in ms.
- **Stutters**: frames in the last 10 seconds that took at least 25 ms and over twice the typical frame time.

Below them is a live **frame-time trace**: one bar per frame for the last ~220 frames, with spikes in red. When no game is running, this side shows the GPU load and its last two minutes instead.

**Middle, the field.** Every app using the graphics card, busiest first, with its share of the GPU and the graphics memory it holds. Apps with several processes (browsers, Discord) are added up under one name.

- The game is lime.
- A background app that takes 5% or more of the GPU, or 1.5 GB or more of graphics memory, while you play is shown in orange.
- Tags say what an app is doing on the card: `GAME`, `REC` (using the video encoder: OBS, ShadowPlay, Discord streaming), `VIDEO` (decoding video), `AI` (compute work), `BACKGROUND`.

**Right, the tank.** Graphics memory as one bar, split into the game, everything else and what is free. Below it are the card's temperature, load and power, and **the call**: one line that says what matters most right now. In order of priority:

1. Graphics memory nearly full
2. The card running hot
3. Stutters
4. A background app taking GPU time from the game
5. A background app holding memory the game needs
6. Something recording
7. Whether the GPU or the processor is setting the pace

## GPU Guard: hidden programs on your graphics card

Some programs use your graphics card without asking. Crypto miners are the usual case: they often start when a game does, take GPU time and graphics memory, and stop the moment you open Task Manager. GPU Guard watches for them.

GPU Guard is not an antivirus, and it has no list of bad files. It watches **how each background program behaves on the graphics card** and **where it comes from**. Each sign adds points to a score:

| Sign | Points |
|---|---|
| Its name is a known miner's (xmrig, T-Rex, lolMiner, NBMiner, …) | 80 |
| The file is a miner renamed to something else (its version info says XMRig, T-Rex, …) | 80 |
| Its command line points at a mining pool: a pool word (`stratum+tcp`, `--algo`, `--wallet`, …), a pool port after `-o`/`--url` (3333, 4444, 14444, …) or a Monero wallet address | 80 |
| The `config.json` beside it (or the one `--config` names) points at a mining pool | 60 |
| It is named like a Windows process (svchost, csrss, …) but runs from outside Windows | 60 |
| It went quiet the moment Task Manager or another monitoring tool (Process Explorer, System Informer, HWiNFO, GPU-Z, …) opened | 60 |
| "miner" is in its name | 45 |
| It stops the moment you touch the PC and starts again when you leave, seen 3 times | 50 |
| Heavy compute work with no window (how miners run) | 40 |
| GPU use with no window | 20 |
| It came back right after the monitoring tool closed | 20 |
| It sat idle, then started working the card within 3 minutes of your game starting | 20 |
| It isn't signed by a publisher | 20 |
| The file changed since you trusted it | 20 |
| 1 GB or more of graphics memory with no window | 15 |
| It works the GPU while you're away from the PC | 15 |
| It started within 3 minutes of your game | 15 |
| It runs from Temp, Downloads, a Roaming folder, Public, ProgramData or the Recycle Bin (AppData\Local: 10) | 10–20 |
| Signed and installed in a normal place, or Windows' own | −20 |

The timing signs (stops when you return, came back after the monitor, woke with the game) only count for programs nothing vouches for, so a signed app that pauses when it loses focus isn't flagged. The −20 never applies to a miner's name, a pool, a renamed miner or a program that hid from Task Manager. `LumaLi.exe --test` checks every row of this table.

- **60 points or more is Suspicious.** It shows on Home (with **Show the file**, **End it**, **It's mine, trust it** and **Hide**), as a red `SUSPECT` row on Pit Wall, as the call, and as a tray alert with a red dot on LumaLi's icon (one per program; click it to open Home; turn it off in Settings › Smart).
- **It's mine, trust it** trusts that exact file: LumaLi keeps its path and a fingerprint (SHA-256). If the file is replaced, GPU Guard judges it again and says so. Miners and disguised files can't be trusted this way. Settings › Smart › *Forget trusted programs* clears the list.
- **End it** only ends the very process that was flagged: if it already exited and Windows gave its id to another program, nothing is ended.
- **35 points or more is Watch.** It shows as an orange `WATCH` tag on Pit Wall.
- **Behaviour only counts after three samples in a row**, so a short burst never raises a flag. What a program *is* (a miner's name, a pool address, a disguise) counts at once.
- **Every finding is written to `gpu-guard.txt`** in LumaLi's folder, with the program's path and command line, so you can look into it later.

Because LumaLi watches from its own screen, a miner that hides from Task Manager has nothing to hide from. Opening Task Manager makes it *more* visible, not less.

GPU Guard is on by default (Settings › Smart). It samples the card every 4 seconds, even when Pit Wall isn't on screen. It checks signatures offline and in the background, so a slow check never holds up a sample; it never fetches anything. Nothing is ended unless you click **End it**. If a program you ended starts again by itself, something on the PC starts it: scan the PC with Windows Security and check Task Manager › Startup apps.

## Readings for any layout

The editor's *Insert reading…* list includes these, so any layout can use them:

| Reading | What it is |
|---|---|
| `game.low` | 1% low frame rate (FPS) |
| `game.frametime` | Frame time (ms) |
| `game.stutter` | Stutters in the last 10 s |
| `game.gpu`, `game.vram` | The game's share of the GPU (%) and its graphics memory (GB) |
| `bg.gpu`, `bg.vram` | Every other app together |
| `gpu.app.load` | The busiest app's share of the GPU |
| `gpu.vramfree` | Graphics memory free (GB), when the card reports its total |
| `{game.name}`, `{gpu.app}`, `{bg.app}` | Text: the game, the busiest app, the hungriest background app |
| `guard.count`, `{guard.app}`, `{guard.why}` | GPU Guard: how many suspicious programs are running, the most serious one, and why |

## How it works, and what it costs

- **Apps on the GPU** come from Windows' own GPU counters, the same ones Task Manager's GPU columns read: *GPU Engine* use per process and engine, and *GPU Process Memory* per process. They need no administrator rights and no driver, and they work on any GPU vendor. Only the main card counts (the one holding the most graphics memory), so an integrated GPU driving the desktop doesn't mix in.
- **Sampling:** every 2 seconds while something on a screen shows these readings, and every 4 seconds otherwise while GPU Guard is on. On a PC where a sample and GPU Guard's checks take more than 40 ms, it drops to every 5 seconds, and over 120 ms to every 15 seconds (written to the log). `LumaLi.exe --bench` reports what a sample and the checks cost on your PC. With GPU Guard off and nothing showing these readings, it doesn't sample at all.
- **Frame times** come from the same Windows present events that already give LumaLi its game frame rate. Like the frame rate, they need LumaLi to run as administrator. Without that, the trace shows a hint and the rest of the layout still works. RTSS gives the frame rate only, not frame times.

## Try it

- `LumaLi.exe --gpu-apps gpu-apps.txt 20`: samples the apps on the graphics card for 20 seconds and writes what Pit Wall would show, followed by GPU Guard's verdicts. It touches no device.
- `LumaLi.exe --demo-gpu --render-layout "Pit Wall" out`: renders stills with made-up apps and frame times. Use `--demo-gpu idle` for the no-game view.
