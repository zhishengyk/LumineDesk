# LumineDesk

**English** · [简体中文](README.zh-CN.md)

LumineDesk is a Windows desktop client for Lumine2 that lets AI help you progress through game stories and explore maps. Connect to a Lumine2 model server, select a game window, and enter a task. The AI uses what it sees in the game window to control the keyboard and mouse.

See the upstream project at [LumineResearch/Lumine2](https://github.com/LumineResearch/Lumine2).

## Features

- **Windowed game support** handles game windows on high-DPI displays.
- **In-game overlay** shows the AI's latest reasoning, current action, and response latency in standard or detailed mode.
- **Custom tasks** use the game profiles from the official client and let you edit tasks and prompts.
- **Manual takeover** pauses the AI when you move the mouse and resumes it when you stop. You can also stop the session at any time.
- **Run diagnostics** show the reasoning and action for each step, along with timing for each stage.

## Screenshot

![LumineDesk showing AI reasoning, actions, and response latency in Genshin Impact](docs/images/preview.png)

## Client performance

Genshin Impact running in a 1080p window with 720p output.

| Client | Capture to HTTP request (P50) | Capture to HTTP request (P95) |
| --- | ---: | ---: |
| LumineDesk (WGC) | **11.56 ms** | **20.85 ms** |
| Lumine2 client | 18.61 ms | 24.78 ms |

## Quick start

1. Start a Lumine2 model server, enter its address in LumineDesk, and connect. Follow the [upstream setup instructions](https://github.com/LumineResearch/Lumine2) to prepare the server.
2. Set the game to **1280×720 or 1920×1080 windowed mode**, select the game window and profile, and enter your objective.
3. Click **Start and switch to game** and use the overlay to follow the AI's progress.

Keep the game in the foreground while the AI is running. Press `Ctrl + F11` to toggle the overlay or `Ctrl + F12` to stop the session.

In **Advanced parameters → Capture**, set **JPEG quality** from 1 to 100. The default of 95 preserves the original output. Try 72 to reduce upload size. The client encodes each frame once, directly from preprocessed pixels. Changes apply to the next session.
