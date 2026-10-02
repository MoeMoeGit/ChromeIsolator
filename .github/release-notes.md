# ChromeIsolator 2.1.0 / 浏览器多开

## 2.1.0 更新

- 新增随应用发行的原生 `isolator.exe` CLI 和本地 MCP，其他项目及 AI Agent 可接入现有浏览器环境。
- 支持分层读取网页、展开节点、完整 DOM/AX 导出、iframe 与 Shadow DOM、页面交互、动态观察和等待。
- 默认提供精简结构与变化结果，详细内容按需获取；截图返回文件，只有支持识图的模型才应读取图片，纯文本模型可使用结构与文本。
- 设置新增“自动化”入口，支持查看连接状态、复制 CLI 路径和 MCP 配置；中文、英文、日文同步。
- 保持旧环境配置、采集／差异模式、端口和外部链接调用契约兼容；ZIP 与 MSI 均包含 CLI。

接入方式和能力边界见 [自动化指南](https://github.com/MoeMoeGit/ChromeIsolator/blob/v2.1.0/handbook/14-automation.md)。

## 下载建议

- 普通用户请下载 `ChromeIsolator-Setup-x64-v*.msi`。
- 临时测试或不想安装时，可下载 `ChromeIsolator-win-x64-v*.zip` 解压运行。

## Windows 安装提示

早期安装包未签名，Windows Defender SmartScreen 可能提示“Windows 已保护你的电脑”。确认来源为本项目 Release 后，可点击“更多信息”，再点击“仍要运行”。

安装器会创建开始菜单和桌面快捷方式。卸载默认只移除程序文件和快捷方式，保留 `%LOCALAPPDATA%\ChromeIsolator` 下的环境数据。
