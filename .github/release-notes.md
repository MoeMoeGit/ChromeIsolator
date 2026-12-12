# ChromeIsolator 2.1.1 / 浏览器多开

## 2.1.1 更新

- 主窗口环境列表可在「固定顺序」和「最近打开」间切换，重启会恢复上次选择。
- 启动失败或外链转发失败会保留之前的打开记录。
- 系统托盘继续按最近使用时间独立排列环境。

从 2.0.0 升级的用户也会获得原生 `isolator.exe` CLI、本地 MCP 和设置中的自动化接入入口。ZIP 与 MSI 均包含 CLI。使用方法见 [自动化指南](https://github.com/MoeMoeGit/ChromeIsolator/blob/v2.1.1/handbook/14-automation.md)。

## 下载建议

- 普通用户请下载 `ChromeIsolator-Setup-x64-v*.msi`。
- 临时测试或不想安装时，可下载 `ChromeIsolator-win-x64-v*.zip` 解压运行。

## Windows 安装提示

早期安装包未签名，Windows Defender SmartScreen 可能提示“Windows 已保护你的电脑”。确认来源为本项目 Release 后，可点击“更多信息”，再点击“仍要运行”。

安装器会创建开始菜单和桌面快捷方式。卸载默认只移除程序文件和快捷方式，保留 `%LOCALAPPDATA%\ChromeIsolator` 下的环境数据。
