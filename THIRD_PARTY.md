# 第三方组件与许可证

本项目（`PengchuanTray` / 贴传助手）以 MIT 许可证开源。发布包内包含下列第三方二进制，
全部为宽松许可证（Apache-2.0 / MIT），**不含任何专有组件**。

## 随发布包分发的二进制

| 组件 | 版本 | 许可证 | 在包内的形态 | 用途 |
|---|---|---|---|---|
| [org.k2fsa.sherpa.onnx](https://www.nuget.org/packages/org.k2fsa.sherpa.onnx) | 1.13.8 | Apache-2.0 | 托管程序集（打包进 `PengchuanTray.exe`） | 本地语音识别（SenseVoice）/ VAD 的 .NET 绑定 |
| [org.k2fsa.sherpa.onnx.runtime.win-x64](https://www.nuget.org/packages/org.k2fsa.sherpa.onnx.runtime.win-x64) | 1.13.8 | Apache-2.0 | `onnxruntime.dll`、`sherpa-onnx-c-api.dll`（与 exe 同目录） | 推理运行时原生库 |
| [NAudio.Wasapi](https://www.nuget.org/packages/NAudio.Wasapi) | 3.1.0 | MIT | 托管程序集（打包进 exe） | WASAPI 麦克风采集 |
| [QRCoder](https://www.nuget.org/packages/QRCoder) | 1.6.0 | MIT | 托管程序集（打包进 exe） | 生成本机取件二维码 |
| .NET 10 运行时（Microsoft） | 10.x | MIT | 自包含单文件内 | 应用运行时 |

## 运行期下载、**不**随包分发的内容

| 内容 | 来源 | 许可证 | 说明 |
|---|---|---|---|
| SenseVoice-Small int8 模型 | 维护者自有 CDN（`share.ailinkfree.com/t/models/`） | Apache-2.0（FunAudioLLM/SenseVoice） | 首次启用语音输入时下载，约 155 MB |
| Silero VAD 模型 | 同上 | MIT（sniffer4j/silero-vad） | 同上，约 0.6 MB |

> 模型权重体积较大且与程序版本解耦，因此不打包进签名产物；用户不启用语音输入时不会下载。

## 许可证全文

- Apache-2.0：<https://www.apache.org/licenses/LICENSE-2.0>
- MIT：<https://opensource.org/licenses/MIT>
- 本项目 LICENSE：见仓库根目录 `LICENSE`
