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

- The assistant is off by default. When enabled, the chosen model receives your goal, the current frame and an index. It can request history with `read_history` and select the next observation's data with `nextRead`. Use specific IDs or continue via `nextBefore`. The panel shows history reads, web tool calls and current search providers. Additional requests may incur API charges.
- Actions and decisions cover the current enabled run. IDs link Lumine2 decision text, execution status, key slices, relative mouse motion, wheel input and recent frames. Frames can include player details. The in-memory image cache adapts to available memory. Older frames may be evicted. Missing IDs are reported. Disabling the assistant, switching models or ending play releases this cache.
- Observation and attempt logs grow over time in `User/Supervisor`, scoped by game, goal, endpoint and model. Turn the assistant off before clearing its logs and keep the `Guides` folder. Windows DPAPI protects the key.
- Guide search is opt-in. The assistant chooses the query and result count. It can also request a fresh `current_frame`, set `nextObservationSeconds` and submit its own guidance through `send_to_lumine`. Ordinary answers and search results are never forwarded automatically.
- **Local guide library** provides `guide_search` and `guide_read` for the selected game's [JSON file](docs/design/guide-library.md). Lookup stays local with no online fallback. The assistant model receives selected content. Online modes use `web_search`.
- **Combined** lets the assistant use web search, BWIKI and Miyoushe together. Web searches default to Auto. The assistant can select individual engines or a configured JSON endpoint. An optional search model shares the assistant gateway and credentials and receives only public search terms. It can return Responses sources or Markdown links in a non-streaming chat completion. The assistant must open linked pages before quoting them.
- `work_notes` keeps editable observations, hypotheses, failed approaches and sourced excerpts or images for the current run. With a compatible frame archive, `archive_frames` can send original historical images from the same goal to the assistant by run and frame ID. The launcher must set `LUMINEDESK_ARCHIVE_SSH_CONFIG`, `LUMINEDESK_ARCHIVE_HOST` and `LUMINEDESK_ARCHIVE_ROOT`. See the [design notes](docs/design/overview.md).
- **Auto** tries the model gateway's [Responses web_search](https://developers.openai.com/api/docs/guides/tools-web-search) first. Errors, missing completed searches and missing usable citations trigger **FreeResearch**. Select **FreeResearch** to use DeepSeek Harness's [dsh-free-search](https://github.com/DDDMUC/dsh-free-search) directly. **Custom search** uses only your JSON endpoint.
- FreeResearch uses an existing trusted installation of Node.js under Program Files and the dsh-free-search plugin at `%USERPROFILE%\.dsh\profiles\desktop\node_modules\dsh-free-search` or `DSH_FREE_SEARCH_DIR`. Tested with Node 24 and plugin 0.9.99. The plugin provides research, multi_search and web_fetch for pages found in this turn. It may use a local proxy and cache pages. LumineDesk does not install it automatically.
- In Combined, Auto or FreeResearch, `list_search_engines` reports the installed engines and setup requirements. The assistant can request one or more IDs with `web_search.engines`. This overrides automatic routing for that query. Automatic fallback uses keyless engines. For a service that requires credentials or setup, use separate environment variables such as `LUMINEDESK_SEARCH_BRAVE_API_KEY` or `LUMINEDESK_SEARCH_MCP_DEGOOG_INSTANCES` before launching. Configuring credentials allows the assistant to use that service and may incur charges. The model gateway key is never forwarded to the plugin.
- With `savedOnly`, the assistant can reuse public results from the same goal's local tool logs. Automatic search can also return them when live services fail. They are labeled `FreeResearchCache`. Opening an article or image still contacts its host.
- Custom search supports [SearXNG-compatible GET](https://docs.searxng.org/dev/search_api.html) with `q`, `format=json`, `pageno` and optional `count`. Return a JSON array or a `results` or `items` array with title, url/link and content/snippet/description.
- The client imposes no fixed number of results, excerpt length or tool rounds. Provider constraints, available context and local resources still apply. Repeated calls may incur charges. Independent search receives public queries or selected links only.
- In reasoning mode, one-shot hints follow the current image when the server advertises `advisor_text_v1: true` or `advisor_replan_v1: true` in `/health`. Only the latter requests immediate replanning. Other servers show suggestions in Settings. Delivery does not imply success. Turning off the assistant leaves prior server history intact.
- Editing a live connection disables the assistant until re-enabled. Avoid running a second guidance relay. User takeover, losing focus and stopping cancel pending work. Completion of a goal does not stop the main loop.

### When the assistant intervenes

The assistant starts with read-only observations every 15 seconds by default. It can adjust that interval. If it reports evidence of a stall or a detour, a fresh diagnostic conversation starts on a new frame. The assistant can look up earlier judgments, failed attempts, notes and guides with `read_context`, or search when enabled. Only a diagnosis can submit a suggestion, with evidence and a visible expected result.

After delivery, the assistant compares the handoff image, executed inputs and latest frame. It cannot send another suggestion during verification. An unresolved result stays under review. A failed attempt can lead to another diagnosis if play is still blocked. When the tracked step changes, the previous step text and frame ID help the assistant check the player's original goal.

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

**Advanced parameters → Session** controls local execution log retention. The defaults are 30 runs and 2048 MiB in total. Set either limit to zero to disable it independently. The client removes the oldest runs first. During long sessions it can also remove the oldest closed segments of the current run. For replay, read the remaining numbered segments in order, then the main JSONL file. Assistant memory and remote images have separate storage.
