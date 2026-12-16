# 远端地点回忆

本功能依赖已有的 SSH 组图模式。先确认当前目标的 archive_frames 可读取之前的帧，再到「智能任务助手」打开「回看相似地点」。没有配置视觉模型的安装继续按原流程组图。关闭开关后，新的助手观察不再索引或检索，既有索引保留在归档主机。

## 主机要求

- 本机程序内嵌 frame_relay.py 和 spatial_memory.py。通过已经受信的 SSH 组图通道发送，主机无需启动新服务或打开网络端口。
- 归档主机须为 Linux。要求同一系统用户的 python -m sash.server 进程设置可唯一确定的 CUDA_VISIBLE_DEVICES。只复用该分配的第一个设备。没有唯一可用的分配、启动时可用显存低于 2 GiB 或模型预热中，跳过附图，保留当前观察。
- 在现有 FrameRelay.json 中保留 config、host、root、baseUrl、model，增加下列两个字段。示例路径需要匹配受信主机。仅可使用自己管理的解释器、模型源码、权重和私有目录，禁止由聊天、网页或工具参数指定。不要将密钥填到此文件。

```json
{
  "spatialRoot": "/opt/lumine-spatial",
  "spatialPython": "/opt/Lumine2/server/.venv/bin/python"
}
```

解释器需可导入 PyTorch、NumPy、OpenCV、safetensors 以及 [MegaLoc 上游实现](https://github.com/gmberton/MegaLoc)的依赖。spatialRoot 是权限 0700 的私有目录。将上游 megaloc_model.py 放在其 deps 子目录，将 [MegaLoc 权重](https://huggingface.co/gberton/MegaLoc/blob/main/model.safetensors)放在目录根部。确切版本可通过 SHA-256 核对。更换不兼容的描述子模型或预处理时，使用新的索引目录。

| 文件 | 本次验证的 SHA-256 |
|---|---|
| deps/megaloc_model.py | `a1c8da827409df0cfb62dc30115be6674087a0e6adc3fd157e00b2a416061f82` |
| model.safetensors | `d4f9f2bcb60018f91eb6a8e061ed054fd55654e10c2569cf13841ea986ffb4f8` |

## 数据和故障处理

1. 按助手观察频率提交一次当前帧，工具往返复用同一结果。用原始 JPEG 的摘要在归档主机校验内容，按 322×322 提取向量。此尺寸只供地点检索，两个模型收到的原图尺寸不变。
2. megaloc-322-v1 下按运行编号保存 0600 的二进制记录。每条 16,964 字节，包括帧号、摘要、8,448 维半精度向量。保留时长独立于图片，删除原图不自动删除向量。若需清理，应在关闭相应会话后按局号一并处理。没有单独复制原图。
3. 检索仅限同目标授权的历史局与本局至少早 100 帧的记录。上一候选和本次查询相距不超过 300 帧时，对它及其前后五个历史样本按间隔线性加分，最多 0.12。合计不足 0.50 时不自动附图。助手收到独立的视觉分数、顺序加分、帧号和相邻编号，可自行调用 archive_frames。相似图无法证明三维坐标、已到达、面板当前选项或机关状态。
4. 本机工具日志的 frame_relay.spatial 记录预热、近乎纯色、未命中、已附图、重复图、缺失、不可用等状态与耗时。命中后仍须在私有帧归档复核摘要。组图后取消会放弃本轮助手回包。组图前取消、连接异常或无法确认回包时释放 SSH 会话，下一次按需预热。
5. 可在 Linux 使用 `python3 -B -m unittest discover -s tests/FrameRelay` 验证中继。安装 NumPy 和 OpenCV 后可运行全部索引测试，单元测试不需要显卡、权重或 API 密钥。
