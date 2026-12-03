# Pit Wall: what your GPU is doing while you play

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

## How it works, and what it costs

- **Apps on the GPU** come from Windows' own GPU counters, the same ones Task Manager's GPU columns read: *GPU Engine* use per process and engine, and *GPU Process Memory* per process. They need no administrator rights and no driver, and they work on any GPU vendor. Only the main card counts (the one holding the most graphics memory), so an integrated GPU driving the desktop doesn't mix in.
- **Sampling only runs while something on a screen shows these readings.** It takes a sample every 2 seconds, or every 5 seconds on a PC where a sample takes more than 40 ms. Otherwise it costs nothing.
- **Frame times** come from the same Windows present events that already give LumaLi its game frame rate. Like the frame rate, they need LumaLi to run as administrator. Without that, the trace shows a hint and the rest of the layout still works. RTSS gives the frame rate only, not frame times.

## Try it

- `LumaLi.exe --gpu-apps gpu-apps.txt 10`: samples the apps on the graphics card for 10 seconds and writes what Pit Wall would show. It touches no device.
- `LumaLi.exe --demo-gpu --render-layout "Pit Wall" out`: renders stills with made-up apps and frame times. Use `--demo-gpu idle` for the no-game view.
