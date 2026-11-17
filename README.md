# FishAgent 运行与扩展
Windows 桌面入口为 [FishTray.exe](Tray/bin/Release/net10.0-windows/FishTray.exe)。首次启动设置独立 root 密码，随后从托盘打开 WebUI、应急对话控制台或完整退出。无桌面宿主入口为 `FishAgent run <settings.json>`。权限、额度和操作见[使用手册](使用手册.md)。
本版支持多联系人和群的原始事件、主动选择发送目标、持久唤醒、网页读取及领地内 PowerShell。当前工具、会话连续性规则、权限确认和扩展的配置方式见同目录《QQ接口与会话.md》，记忆工具见《记忆使用说明.md》。
使用 Visual Studio 打开 FishAgent.slnx。命令行构建为 dotnet build FishAgent.slnx -c Release。Verification 项目使用模拟账号及本机测试端口检验收发行为；测试不向真实联系人发送内容。对生产运行目录使用 check 可以检查配置，probe 会建立或恢复实际 DSH 会话。
