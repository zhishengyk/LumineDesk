# 本地攻略库

在任务助手里开启「检索攻略」，选择「本地攻略库」。把每个游戏的攻略存成 UTF-8 JSON 数组，位置为 `User/Supervisor/Guides/<游戏配置名>.json`。配置名取自设置文件中 games 的键，可使用英文字母、数字、下划线和短横线。应用不附带游戏攻略。

```json
[
  {
    "id": "bridge",
    "title": "北岸的石桥",
    "steps": ["找到石桥", "到达北岸"],
    "text": "从河岸沿小路上行，桥头的路牌位于左侧。过桥后检查任务栏。",
    "source": "https://guide.example/bridge"
  }
]
```

- id 在文件内唯一，便于后续按编号复查。steps 记录画面原文或别名。source 填公开网页地址，读取时不会访问它。
- 可选的 images 数组中，每项包含 caption 和 image。image 包含 mediaType 和 content，前者支持 image/jpeg、image/png、image/webp，后者是图片原始字节的 Base64 字符串。
- 模型调用 `guide_search` 时可用 stepText 核对步骤、query 搜关键词、count 选择数量。空参数返回目录。用 `guide_read` 的 id 和可选 imageId 查看正文或配图。配图与当前游戏画面有独立标记。
- 收到唯一精确命中的 stepText 时，跟踪同一步期间会再次提供该条目的最新正文。设置 remember=false 只查一次。三个字及以上的步骤若仅有一字不同，similarStep 会标出候选原文，仅供核对。
- 无匹配时 results 为空，另附只有编号和标题的 catalog 便于换词或按编号查看。count 同样适用于目录。需要只返回命中结果时将 catalogOnMiss 设为 false。
- 文件在下一轮观察重新加载。缺文件、格式错误和无匹配会分别返回 missing、invalid、no_match。未命中时不会请求线上服务。仅存放可供助手模型读取的公开资料，避免写入账号信息或私人截图。
