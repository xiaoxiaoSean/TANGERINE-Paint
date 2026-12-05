# TANGERINE Paint

TANGERINE Paint 是一款供 AI 作画的 Windows 画板。AI 通过本机 MCP 新建项目、选笔、绘画、看图返修并保存；用户可以实时看画、缩放和平移，或一键停止 MCP。鼠标用于浏览，不直接作画。

项目主页：[xiaoxiaoSean/TANGERINE-Paint](https://github.com/xiaoxiaoSean/TANGERINE-Paint)。应用内「关于」显示当前构建版本。

## 快速开始

1. **运行画板。** 免装 .NET 请选 Windows x64 自包含版（SC）；已安装相应运行时可用依赖框架版（FD）。解压后运行 `TANGERINE-Paint.exe`，保留同目录下的文件和语言子目录。
2. **启动 MCP。** 在「设置」中输入端口并启动。默认地址是 `http://127.0.0.1:8765/mcp`，传输方式选 **Streamable HTTP**。如果要让 AI 自动保存或导出，在同一窗口先选择一个专用工作目录；纯绘画不需要文件权限。
3. **在同一台 Windows 电脑上连接客户端。** 如果客户端接受 `mcpServers` 配置，一个常见写法如下；有独立设置页的客户端直接填写 URL 和传输方式。

   ```json
   {
     "mcpServers": {
       "tangerine-paint": {
         "type": "http",
         "url": "http://127.0.0.1:8765/mcp"
       }
     }
   }
   ```

4. **发出绘画请求。** 例如：「先读 `get_paint_guide`，用水彩画夜雨后的街道。完成一轮后看整图和局部，找出问题、返修并重新检查。满意后放下工具，再保存为 `雨夜.tpp`、导出 `雨夜.png`。」

服务器只监听本机回环地址。远程客户端、容器或 WSL 中的 `127.0.0.1` 不一定指向 Windows 主机；不要把此端口直接转发或对外开放。

## 界面语言

| 语言 | 区域代码 |
| --- | --- |
| 简体中文 | `zh-CN` |
| 繁體中文（台灣） | `zh-TW` |
| 繁體中文（香港） | `zh-HK` |
| 繁體中文（澳門） | `zh-MO` |
| English (United States) | `en-US` |

首次启动跟随 Windows 显示语言，不支持的语言回退到美式英语。可在顶部「界面语言 / Language」菜单选择语言，**保存画作并重新启动应用**后生效；选择「跟随系统」可恢复自动判断。语言选择不会中断当前绘画，也不会改变 MCP 工具名、参数、错误码或项目格式。Windows 系统文件对话框的外壳文字仍由系统决定。

## 画布、项目和导出

| 操作 | 方法 |
| --- | --- |
| 新建、打开项目 | `Ctrl+N` / `Ctrl+O` |
| 保存、另存为 | `Ctrl+S` / `Ctrl+Shift+S` |
| 导出图像 | `Ctrl+E`，或「文件 → 导出图像…」 |
| 缩放与平移 | `Ctrl+滚轮`以指针为中心缩放；左键、中键拖动画布或按方向键平移 |
| 缩略图导航 | 放大后点击或拖动右下角缩略图；拖左上角手柄或在缩略图上按 `Ctrl+滚轮` 调整其大小 |
| 停止 AI 绘画 | 点击「立即停止 MCP 服务器」；保留已提交的笔画和文件 |

- **画布**：预设包括 1080p 横屏、1080p 竖屏、4K、8K、16K 横屏，也可以自定义正整数像素尺寸。画布按图块分配；实际可用尺寸仍受内存、磁盘和编码器限制。缩放、平移及缩略图不会改变 AI 坐标，MCP 作画时也能操作。缩到适应窗口的最小倍率时缩略图隐藏。「适应窗口」会随最大化、还原和窗口大小变化重新计算倍率；需要按原尺寸查看时，请选「100%」。
- **画笔**：支持铅笔、水笔、水彩、油画、马克笔、炭笔、橡皮、直线、矩形、椭圆和油漆桶。画笔直径可设为 1–4096 像素。白色工具光标和蓝色光晕只用于显示，不写入项目或导出图。
- **项目**：可读 TPP v1，保存采用分块的 TPP v2；旧版画板不能读取 v2。「卸载 TPP 文件」只关闭项目，不删除磁盘文件。「系统操作」可注册或解除 `.tpp` 打开方式；默认应用由用户在 Windows 设置中选择。
- **图像**：默认导出 PNG、原尺寸、96 DPI，并锁定宽高比。也支持 JPEG（`.jpg`、`.jpeg`，质量 1–100，默认 92）、TIFF（`.tif`、`.tiff`，默认 LZW 无损压缩）、BMP。DPI 改变打印尺寸，不改变像素数；导出不会改写当前 `.tpp`。

## MCP 工作流

| 阶段 | 工具 |
| --- | --- |
| 发现工具、建立项目 | `get_paint_guide`、`list_paint_tools`、`new_project`、`get_canvas_state` |
| 拿起并配置工具 | `pick_up_tool`、`configure_tool`、`move_tool`、`set_ai_status` |
| 逐步绘画与查询进度 | `draw_stroke`、`draw_shape`、`fill_region`、`get_operation_progress` |
| 看图、返修、完成 | `get_canvas_snapshot`、`put_down_tool`、`finish_paint_task` |
| 保存与导出 | `save_project`、`save_project_as`、`export_image` |

- **坐标和工具**：原图左上方是 `(0,0)`，向右和向下增加。先拿起工具并保留返回的令牌；依次等待笔画完成，换工具前先放下。项目切换或服务器重启后，重新读取画布状态。
- **复查后才完成**：查看整图，再通过快照的 `region` 看代表性局部。对照需求检查构图、主体、光影、颜色和细节；返修后重新查看最新修订。最后放下工具，带上 `documentId`、`revision` 和简短的 `reviewSummary` 调用 `finish_paint_task`。服务器检查快照与修订号是否匹配；实际画得是否满意由 AI 判断。草稿随时可保存。
- **文件边界**：默认不授权写入。授权后只接受工作目录内的相对路径，拒绝绝对路径、`..` 和链接。首次保存需要 `.tpp` 相对文件名；之后可直接保存到已绑定的授权路径。另存为和导出默认不覆盖；只有用户允许并且请求明确传入 `overwrite=true` 才能替换其他同名文件。导出需要指定当前 `revision`。
- **实时进度**：顶部显示 AI 的文字与程序阶段。客户端可查询 `get_operation_progress`，或在 MCP 请求中使用进度 token 接收通知。若不知道总量，程序只展示已完成的工作量或当前阶段。

## 从源码构建与发布

需要 Windows x64 和 .NET 10 SDK。在仓库根目录运行：

```powershell
dotnet build TANGERINE-Paint.slnx -c Release
dotnet run --project TANGERINE-Paint
dotnet run --project tests/Tangerine.Paint.Smoke -c Release
```

冒烟测试覆盖五种语言的资源和窗口、MCP 工作流与文件权限、TPP v1/v2、图像导出、8K/16K 画布和绘画期间的缩放导航。

```powershell
dotnet publish TANGERINE-Paint/TANGERINE-Paint.csproj -c Release -p:PublishProfile=release-sc
dotnet publish TANGERINE-Paint/TANGERINE-Paint.csproj -c Release -p:PublishProfile=release-fd
```

| 发布配置 | 输出 | 运行要求 |
| --- | --- | --- |
| `release-sc` | `out/sc/` | Windows x64；包含运行时，无需预装 .NET |
| `release-fd` | `out/fd/` | Windows x64；安装 .NET 10 Windows Desktop Runtime 和 ASP.NET Core Runtime |

### 更新版本与图标

发布时修改 `TANGERINE-Paint/TANGERINE-Paint.csproj` 的 `Version`；关于窗口和 MCP 服务器从构建元数据读取版本。根目录的 `TPAINT.png` 用于窗口和关于页面，使用它生成的 `TANGERINE-Paint/Assets/TPAINT.ico` 用于 Windows 可执行文件和任务栏。

### 维护翻译

`LanguageManager` 统一读取 `TANGERINE-Paint/Localization/UiStrings*.resx`。新增界面文案时，为英语基准和五个区域文件添加同名键；XAML 使用 `Localize`，C# 使用 `LanguageManager.Get`，含占位符的文字用 `LanguageManager.Format`。不要把可翻译的文字用作 MCP 标识符或文件格式字段。

## 许可证

[MIT](LICENSE.txt)
