# LumineDesk

[English](README.md) · **简体中文**

LumineDesk 是 Lumine2 的 Windows 桌面客户端，可以让 AI 协助推进游戏剧情、探索地图。连接 Lumine2 模型服务后，选择游戏窗口并输入任务，AI 就会根据游戏画面操作键盘和鼠标。

原项目见 [LumineResearch/Lumine2](https://github.com/LumineResearch/Lumine2)。

## 特色功能

- **支持窗口化游戏**：能够处理高DPI下的窗口化游戏内容
- **游戏遮罩窗口**：在游戏中查看 AI 的最新思考、当前动作和响应延迟，支持标准、详细两种显示模式。
- **自定义任务**：内置官方客户端原有的游戏配置，可以修改任务和提示词。
- **随时接管**：操作鼠标即可暂停 AI，停手后自动继续，也可以随时停止运行。
- **运行诊断**：查看每一步的思考与动作，以及各环节耗时，方便了解运行情况。

## 智能任务助手（可选）

打开「设置 → 智能任务助手」，填写支持图片和原生工具调用、兼容 Chat Completions 的 API 根地址（例如 `https://example.com/v1`）、密钥和视觉模型名。「测试连接」只发送合成图。启用后，观察、规划、停滞检测、纠偏和本地记忆共用一个开关。无需 Python 或中继插件。Lumine2 继续执行游戏操作。

- 助手默认关闭。启用后，所选模型会收到当前游戏截图、任务和历史目录。模型通过 `read_history` 自行选择读取范围，也可用 `nextRead` 指定下次预读。客户端不会替模型判断循环次数。模型可按编号提取或使用 `nextBefore` 继续翻页。面板显示历史读取、联网调用次数和本轮搜索来源。多轮调用会增加流量和费用。
- 动作和决策可回查本次启用期间的记录，按编号对应 Lumine2 的决策文字、执行状态与按键、鼠标相对位移和滚轮切片。历史图保存在内存中，缓存随可用内存变化，较早的画面可能被清理，查询时会报告缺失编号。画面及记录可能含玩家信息。助手不会读取用户在其他窗口里的键鼠输入。停用、换模型或结束运行会释放本次查询缓存。
- 观察和尝试记录按游戏、目标、服务地址和模型保存在 `User/Supervisor`。清空记忆前请先关闭助手，保留其中的 `Guides` 子目录。密钥由 Windows DPAPI 保护。
- 「检索攻略」默认关闭。开启后模型自行决定检索词、数量和后续操作。只有显式调用 `send_to_lumine` 时才提交模型写的消息。模型还可调用 `current_frame` 刷新游戏画面，通过 `nextObservationSeconds` 选择下一次观察间隔。
- **本地攻略库**只提供 `guide_search` 和 `guide_read` 两种攻略工具。按[格式说明](docs/design/guide-library.md)准备当前游戏的资料。检索不会联网或回退，所选内容会发给助手模型。
- **联合搜索**允许助手在同一轮选用网页、已配置的 BWIKI 和米游社。网页默认走 Auto，助手也能直接选引擎或自定义 JSON 接口。可选的搜索模型使用同一网关和密钥，只接收公开检索词。助手可读取 Responses 的来源列表或非流式 Chat Completions 回复中的 Markdown 链接。引用后者时需先打开原文。
- `work_notes` 让助手在本局保留或更正画面事实、假设、失败尝试和有出处的攻略引文与配图。结束运行后清空本局笔记。配置兼容的远程帧归档时，可按运行编号和帧号用 `archive_frames` 向助手提供同一目标下的历史原图。启动器需要设置 `LUMINEDESK_ARCHIVE_SSH_CONFIG`、`LUMINEDESK_ARCHIVE_HOST` 和 `LUMINEDESK_ARCHIVE_ROOT`，详见[设计说明](docs/design/overview.md)。
- 联网模式使用 `web_search`。**Auto** 先请求模型网关的 [Responses web_search](https://developers.openai.com/api/docs/guides/tools-web-search)，请求失败、没有已完成的检索或没有可用引用时转入 **FreeResearch**。选择 **FreeResearch** 直接调用 DeepSeek Harness 的 [dsh-free-search](https://github.com/DDDMUC/dsh-free-search)。选择**自定义搜索**仅请求填写的 JSON 接口。
- FreeResearch 需要本机安装 Node.js（测试使用 Windows 标准位置的 Node 24）和 dsh-free-search（测试版本 0.9.99）。默认从 `%USERPROFILE%\.dsh\profiles\desktop\node_modules\dsh-free-search` 加载插件，可用 `DSH_FREE_SEARCH_DIR` 指定可信插件目录。按需使用插件的 research、multi_search 和 web_fetch。网页读取只接受本轮检索结果中的公开来源编号。插件可使用本机代理，可能缓存网页。仅使用可信安装，客户端不会自动安装插件。
- 联合搜索、Auto 和 FreeResearch 支持用 `list_search_engines` 查看引擎名和配置条件。助手可用 `web_search.engines` 指定一个或多个引擎，该次查询只走指定来源。自动回退使用免密钥引擎。需要凭据或额外安装的来源，可在启动客户端前单独设置相应环境变量，例如 `LUMINEDESK_SEARCH_BRAVE_API_KEY` 或 `LUMINEDESK_SEARCH_MCP_DEGOOG_INSTANCES`。配置后助手可主动选用该服务，可能产生费用。客户端不会向插件转发模型网关密钥。
- `savedOnly` 可复用相同目标的本地工具日志中的公开结果，自动搜索失败时也可回退到这些资料。历史结果会标为 `FreeResearchCache`，打开原网页或图片仍需联网。
- 自定义搜索兼容 [SearXNG](https://docs.searxng.org/dev/search_api.html) 的 GET 地址（如 `https://example.com/search`），参数为 `q`、`format=json`、`pageno` 和可选 `count`。支持 JSON 数组或 `results`、`items` 数组。结果字段为 `title`、`url` 或 `link`、`content` 或 `snippet` 或 `description`。
- 客户端不设置固定条数、摘录长度或工具轮次。实际返回数量、网页阅读范围和可用上下文受外部服务及本机资源影响，连续调用可能产生费用。插件和自定义接口只接收公开查询参数或所选网页链接。
- 在推理模式下，仅当 Lumine2 的 `/health` 明确返回 `advisor_replan_v1: true` 或 `advisor_text_v1: true` 时追加一次图后提示，前者还会请求立即重规划。其余服务只在设置面板展示建议。收到建议不代表任务已完成。已经注入服务端历史的提示不会因关掉助手而删除。
- 运行时编辑连接信息会停用助手，确认后重新开启。请避免与其他纠偏中继同时使用。用户接管、失焦和停止会取消后台观察。完成判断不会停止主循环。

### 助手何时提出建议

日常观察默认间隔为 15 秒，模型可自行调整。观察时可以查阅历史和画面，不能发送建议或暂停输入。模型报告停滞或偏离目标的证据后，客户端用新画面启动独立诊断。模型可调用 `read_context` 查阅旧判断、失败记录、笔记和攻略，或按需搜索。只有诊断能提交一条带依据、可核验的建议。

建议实际送达后，助手对照交接画面、执行记录和最新画面判断效果。结果未明时继续核验，期间不能追加建议。确认失败且仍受阻时可再次诊断。追踪步骤改变时会保留上一步的文字和原图索引，供助手检查当前行动是否符合玩家目标。

## 界面展示

![LumineDesk 在《原神》中显示 AI 思考、操作和响应延迟](docs/images/preview.png)

## 客户端性能

1080p《原神》窗口，输出 720p

| 客户端 | 截图至 HTTP 请求 P50 | 截图至 HTTP 请求 P95 |
| --- | ---: | ---: |
| LumineDesk（WGC） | **11.56 ms** | **20.85 ms** |
| Lumine2 客户端  | 18.61 ms | 24.78 ms |

## 简单使用

1. 启动 Lumine2 模型服务，在客户端填写服务地址并连接。服务准备方法见[原项目说明](https://github.com/LumineResearch/Lumine2)。
2. 将游戏设置为 **1280×720 或 1920×1080 窗口模式**，选择游戏窗口与配置，填写任务目标。
3. 点击“开始并切换到游戏”，通过遮罩查看 AI 的运行情况。

运行时保持游戏在前台。`Ctrl + F11` 切换遮罩显示，`Ctrl + F12` 停止运行。

在**高级参数 → 画面**中设置 **JPEG 质量**（1～100）。默认 95 保留原版输出，调到 72 可减小上传量。客户端从预处理后的像素直接编码一次，设置在下次启动会话时生效。

**高级参数 → 会话**可以设置本地执行日志的保留局数和总容量，默认 30 局、2048 MiB，任一项设为 0 可单独关闭该限制。超过上限会删除最早的旧局。长时间连续运行时，客户端会将写完的步骤分段保存，必要时清理本局最早的分段。回放时先按编号读取保留的 `.part00000001.jsonl` 等分段，再读主文件。清理范围只包含执行日志，助手记忆和远端画面独立保存。
