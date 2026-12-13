# T3-06 Compression.Native PublishAot 实测记录（2026-12-14）

> 范围：`docs/review/optimization-plan-2026-12-12.md` T3-06。
> 验收：三算法往返。

## 探针

新增 `samples/PalDDD.CompressionNativeAotProbe`，经 `AddPalCompressionNative()` 取得 LZ4、ZStandard、OpenZL 三个压缩器并逐一往返。JIT 实跑结果（2026-12-14）：`LZ4 round-trip`、`ZStandard round-trip`、`OpenZL round-trip` 全部通过，三算法注册完整。

## 库级声明结论

恢复 `IsAotCompatible=true` 后编译失败：

```text
CSC : error IL3058: Referenced assembly 'NativeCompressions.LZ4.Core' is not built with `true` and may not be compatible with AOT.
CSC : error IL3058: Referenced assembly 'NativeCompressions.Zstandard.Core' is not built with `true` and may not be compatible with AOT.
```

因此 `PalDDD.Compression.Native` 保持 `IsAotCompatible=false` / `IsTrimmable=false` / `VerifyReferenceAotCompatibility=false`（已在 csproj 注释中记录 IL3058 实测）。上游 NativeCompressions 的 Core 程序集未标记 AOT 兼容，上游升级前不预宣称整包兼容。

## 本机原生发布边界

`dotnet publish samples/PalDDD.CompressionNativeAotProbe -r win-x64 -p:PublishAot=true` 在 ILLink/CSC 阶段通过后，停在原生工具链：

```text
vswhere.exe failed to locate Visual Studio with Microsoft.VisualStudio.Component.VC.Tools.x86.x64
```

本机无 C++ 桌面开发工作负载，无法完成 win-x64 原生链接；该失败是环境工具链缺失，不是代码错误。CI 侧 `.github/workflows/ci.yml` 的 `aot-verify` job 已加入同一探针的 `linux-x64 PublishAot=true` 发布与实跑步骤，将在 ubuntu runner 上给出原生发布结论。T3-06 不以本机未完成的链接宣称兼容，待 CI 首次运行回填结果。
