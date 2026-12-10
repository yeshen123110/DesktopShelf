# DesktopShelf · 桌面侧栏

DesktopShelf 是一个 Windows 桌面工具。鼠标悬停在屏幕右边缘的箭头上时，四列图标侧栏会滑出。鼠标移开后，侧栏会自动收起。

## 使用

- 搜索或双击打开桌面项目，也可以拖动图标调整顺序。
- 右键项目可从侧栏移除。桌面项目可以从齿轮菜单恢复。
- 点 **＋** 搜索已安装的应用，或选择程序、文件与快捷方式添加。
- 齿轮菜单可以设置登录时启动、显示桌面图标或退出。

侧栏通过 Windows 资源管理器隐藏桌面图标，文件留在原位。排序、移除状态和添加的入口保存在当前用户的 `%LOCALAPPDATA%\DesktopShelf\layout.xml`。

## 构建

在 Windows 11 x64 上，从仓库目录打开 PowerShell 并运行：

```powershell
.\Build.ps1
```

脚本使用 Windows 自带的 .NET Framework 编译器和 WPF 程序集，在目录中生成 `DesktopShelf.exe`。双击该程序即可运行。
