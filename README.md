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

## Optional task assistant

Under Settings → Task assistant, enter a Chat Completions base URL (such as `https://example.com/v1`), API key and the ID of a vision model with native tool calling. Test connection uses a synthetic image. One switch enables observation, planning, loop detection, guidance and local memory. Lumine2 keeps control of gameplay. No Python or relay plugin is required.

- The assistant is off by default. When enabled, the chosen model receives your goal, the current frame and an index. It can request history with `read_history` and select the next observation's data with `nextRead`. Each page holds up to 96 records or 4 images. Use specific IDs or continue via `nextBefore`. The panel counts history pages read. Additional requests may incur API charges.
- Actions and decisions cover the current enabled run. IDs link Lumine2 decision text, execution status, key slices, relative mouse motion, wheel input and recent frames. Frames can include player details. Up to 64 MiB of images stay in RAM. Missing IDs are reported. Disabling the assistant, switching models or ending play releases this cache.
- Observation and attempt logs grow over time in `User/Supervisor`, scoped by game, goal, endpoint and model. The assistant can read prior notes for the same scope. Disable it before deleting this directory to clear memory. Windows DPAPI protects the key.
- Guide search is separately opt-in. Choose [Responses web_search](https://developers.openai.com/api/docs/guides/tools-web-search), [Exa MCP](https://exa.ai/docs/reference/exa-mcp) or a [JSON-enabled SearXNG endpoint](https://docs.searxng.org/dev/search_api.html) ending in `/search`. Independent search receives query terms only. Search failures leave visual assessment running without switching providers. The model chooses when to search and which sources to use. The client checks citation IDs. Guidance may still be incorrect.
- In reasoning mode, one-shot hints follow the current image when the server advertises `advisor_text_v1: true` or `advisor_replan_v1: true` in `/health`. Only the latter requests immediate replanning. Other servers show suggestions in Settings. Delivery does not imply success. Turning off the assistant leaves prior server history intact.
- Editing a live connection disables the assistant until re-enabled. Avoid running a second guidance relay. User takeover, losing focus and stopping cancel pending work. Completion of a goal does not stop the main loop.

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
