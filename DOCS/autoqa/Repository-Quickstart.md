# AutoQA 源码与离线验证

`scripts/` 与 `src/SqlXmlAnalyzer.*` 下的 AutoQA 工具用于验证已经构建、版本固定的 SqlXmlAnalyzer。提交中的计划和死锁夹具是合成数据。题材相同的本地截图、日志、转储和历史运行归档不随仓库分发。

## 跑离线测试

在 Windows x64 上，从仓库根目录运行。准备与待验证版本匹配的冻结应用目录，保留该目录中的 DLL 和运行时依赖。测试输出放到独立目录，不写入冻结应用目录。

```powershell
dotnet test src/SqlXmlAnalyzer.AutoQA.Tests/SqlXmlAnalyzer.AutoQA.Tests.csproj --artifacts-path '<测试输出目录>' '-p:FrozenAppRoot=<冻结应用目录>'
```

`Freeze-AcceptancePayload.ps1` 要求目标目录及其同名 `.manifest.json` 均不存在。它记录文件大小和 SHA-256，发现源与副本不一致时返回失败。冻结失败的输出不能用作可运行的载荷。

离线用例不等于原生桌面验收。没有同版本的实测记录，就不能把鼠标键盘、窗口捕获、显示配置矩阵或视觉审查记为通过。
