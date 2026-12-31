# EWT、PC、ETLP 跨端联测

在同一目录放置三个项目。先用 .NET 10 构建 Release 测试程序集，再从 EWT 根目录运行 `pwsh -NoProfile -File tests/realtime/Run.ps1`。需要基于 .NET 10 或更新版本的 PowerShell、Node 和可运行 ETLP 单测的 Python。其他布局可指定 -Root。

脚本将真实客户端模块的上行字符串交给插件测试入口，再把协调器的下行对象送回各端。每种组合验证初始暂停、被控拖动、连续选集、最终位置及解除等待。只使用虚拟播放器、时钟和本地子进程。不会连接实际服务器、读取影片或写入正式播放记录。
