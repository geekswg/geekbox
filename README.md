<p align="center">
  <img width="128" align="center" src="Screenbox/Assets/StoreLogo.scale-400.png">
</p>
<h1 align="center">
  GeekBox
</h1>
<p align="center">
  The modern media player & photo gallery for Windows
</p>

GeekBox 基于开源项目 [Screenbox](https://github.com/huynhsontung/Screenbox)（UWP + LibVLCSharp + MVVM + DI）二次开发，采用自定义头像应用图标，并在原有视频、音乐、网络串流与播放列表能力之上，**新增了完整的图库（Gallery）模块与音乐歌词显示**。

## 新增：音乐歌词显示

- **三级歌词加载**：播放本地音乐时按优先级加载——① 音乐文件内嵌歌词标签（MP3 ID3v2 `USLT`/`SYLT`/`TXXX`、FLAC/OGG/Opus Vorbis Comment `LYRICS`、M4A/MP4 `©lyr`、WAV `ID3 ` 块）；② 同目录同名 `.lrc` 文件（`歌曲名.lrc` 或 `歌曲名.mp3.lrc`）；③ 手动加载，点击歌词区域的「加载歌词文件」或标题栏按钮选择 `.lrc`（支持 `Alt+K`），也可直接把 `.lrc` 拖放到播放器。内嵌标签只有纯文本时会以静态歌词显示。
- **实时同步**：解析标准 LRC 时间戳（含多时间戳、毫秒、`[offset:]` 偏移与 `[ti:]`/`[ar:]`/`[al:]` 元数据）与**逐字歌词格式**——增强型 LRC（A2 扩展，`<mm:ss.xx>word`）与 YRC（`[起始,时长](字起始,字时长,标记)字`）；按歌词格式**自动切换逐字卡拉 OK 高亮 / 整行高亮**，并随播放进度平滑推进。支持 UTF-8 / UTF-16 / GBK 编码。
- **双语歌词（翻译）**：原文与译文使用相同（或 150 ms 内相近）时间戳的 LRC / 增强型 LRC / YRC 会自动合并为一句——原文作为主行、译文以小号字显示在正下方；逐字行与翻译同时存在时保留逐字扫光，翻译随当前句一起高亮。普通单语歌词不受影响。
- **灵动的滚动与动效**：`LyricsView` 竖向歌词列表以先快后缓的缓动将当前句平滑上滚并始终居中，相邻行按距离渐隐、缩放形成景深；控件本身**完全透明、无边框、无背景遮罩**，直接融入播放页原有模糊封面与暗色背景，不会出现割裂的边框或色块。播放进度直接以字体颜色表达：当前句已唱部分**从左到右依次填上青→紫渐变高亮色**，未唱部分保持柔和白色，填充前沿带柔光高光；逐字歌词按字推进，普通歌词按句内进度平滑扫过整行。播放器上报的粗粒度时钟（约 250 ms 一次）经平滑插值后驱动填充，移动连续顺滑。
- **灵活显示**：全屏音乐播放页标题栏提供「歌词」切换按钮（状态持久化）；未找到歌词时提示并给出手动加载入口。
- **演唱区间与间奏解耦（1.0.8）**：逐字歌词或普通歌词唱完后，若与下一句之间存在较长停顿/间奏，系统按本句语速估算合理的演唱结束时间并封顶末字时长，**不会把空白间奏摊进最后一个字或整行填色**；扫光在唱完时定格、移除前沿高光并柔和收束，等待下一句开始，避免「旋律停顿但动画仍在缓慢爬」的错位。若不同音源版本仍有整体偏差，可在「设置 → 歌词与桌面歌词 → 歌词时间微调」中按 ±5 秒（0.1 秒步进）校准，播放页与桌面歌词同步生效。
- **更清晰的可读性与切换动画（1.0.9）**：每句歌词叠加柔和投影与对比描边阴影，配色更明亮、层次更分明，在浅色或复杂封面背景上也能清楚辨认；切换歌词时提供**翻转、上滑、缩放、弹跳、淡入**五种进场动画，可在「设置 → 歌词与桌面歌词 → 歌词切换动画」中自由切换，桌面歌词同步平滑淡入上滑。
- **桌面歌词**：可在「设置 → 歌词与桌面歌词」或播放页标题栏的「桌面歌词」按钮开启。歌词以置顶、透明、可鼠标穿透的悬浮窗口显示在桌面上，支持从左到右渐变填色、双语译文（多行译文自动撑高窗口完整显示）、长句自动换行、间奏收束与平滑推进。**解锁后可直接用鼠标拖动歌词移动位置（自动切换为自定义位置）、拖动右下角握柄或使用滚轮调整字号**，并可设置整体不透明度、背景不透明度、锁定开关（锁定后鼠标穿透）、字号、位置（底部 / 顶部 / 居中 / 自定义）与播放页歌词字号、译文显示开关，所有改动实时生效。
- **核心实现**：`LyricLine` / `LyricWord` / `LyricsDocument`、`EmbeddedLyricsReader`、`ILyricsService` / `LyricsService`、`PlayerPageViewModel` 位置同步、`LyricsView` 动画歌词控件与 `PlayerPage.xaml` 集成，附单元测试 `LyricsServiceTests`、`EmbeddedLyricsReaderTests`。

## 新增：图库模块

- **图片库扫描与实时同步**：使用 Windows `PicturesLibrary` 与 `StorageFileQueryResult` 扫描常见图片格式（JPG/JPEG/PNG/GIF/BMP/WebP/TIFF/TIF/HEIC/HEIF/AVIF/ICO），监听文件夹变更并防抖刷新。
- **按文件夹浏览与筛选**：支持「全部照片 / 按文件夹分组」、文件夹快捷筛选、文件名/文件夹名搜索、按名称/日期/大小/类型排序。
- **沉浸式图片查看器**：支持上一张/下一张、键盘方向键与 Esc、缩放（鼠标滚轮 / Ctrl + +/-）、旋转、幻灯片自动播放、图片属性查看、打开所在文件夹、复制图片与分享。
- **文件夹管理**：支持通过系统图片库设置添加/移除图库文件夹，权限被拒绝时给出明确提示。
- **架构一致**：严格遵循上游分层规范 —— `GalleryService`（无状态服务）、`GalleryContext`（可观察状态）、`GalleryCoordinator`（watcher/timer 生命周期）、`GalleryPageViewModel` / `GalleryViewerPageViewModel`（表示逻辑）、`GalleryPage` / `GalleryViewerPage`（XAML 视图），并接入既有依赖注入与导航系统。

详见 [项目结构文档中的「GeekBox 图库模块」章节](docs/PROJECT_STRUCTURE.md#geekbox-gallery-module)。

## 继承的核心功能

- Fluent Design 界面，支持浅色/深色主题与自适应布局
- 视频与音乐播放（LibVLCSharp），手势调节进度与音量
- 窗口尺寸快捷键（`1`-`4`）、画中画、投屏（Chromecast）
- 视频帧保存为图片、网络串流、播放队列与播放列表
- 多语言本地化（ReswPlus）

## 构建与运行

1. **先决条件**：Visual Studio 2026（v18）+ UWP 开发工作负载，Windows 10 1903+ / Windows 11 / Xbox
2. **打开解决方案**：`GeekBox` 使用 `Screenbox.slnx`（输出可执行文件为 `GeekBox.exe`；内部 C# 命名空间与 `Screenbox.*` 依赖程序集名保留不变，以兼容上游代码、测试与数据库文件 `screenbox.db`）
3. **构建**：选择 `x64` 平台，打开 `Screenbox.slnx` 并构建（Ctrl+Shift+B），请勿使用 `dotnet build`；命令行可直接运行 `build-geekbox.bat Release`
4. **运行**：设置主项目 `Screenbox` 为启动项，F5 调试运行（或注册后运行 `shell:AppsFolder\GeekBox_rm8wvch11q4my!App`）

### 打包发布（安装包 / 便携 zip）

- `package-geekbox.bat`：以 Release x64 生成未签名 MSIX（`dist\appx\...`），仅使用本地已安装的依赖，不触发 NativeAOT 发布。
- 签名与分发：使用 `certs\GeekBox.cer` 对应的自签名证书（主题 `CN=ABCDF790-DBE4-48F7-8204-32FCB69ADF9C`，与清单 Publisher 一致）通过 `signtool sign /fd SHA256 /sha1 <指纹>` 签名。
- 交付物位于 `dist\`：
  - `GeekBox_1.0.9.0_x64.msix`：已签名安装包
  - `GeekBox_1.0.9.0_x64_Portable.zip` / 同名目录：离线一键安装包（`Install.bat` 自动信任证书、安装依赖、安装并启动应用；`Uninstall.bat` 卸载），内含 `README.txt` 安装说明

> 首次启动请在系统设置中授予「图片库」访问权限；也可在图库页点击「添加文件夹」将自定义目录纳入图片库。

## 快捷键

| 快捷键 | 功能 |
| --- | --- |
| `Ctrl + I` | 打开图库 |
| `Ctrl + H` | 首页 |
| `Ctrl + U` | 音乐库 |
| `Ctrl + D` | 视频库 |
| `Ctrl + N` | 网络 |
| `Ctrl + Q` | 播放队列 |
| `Ctrl + P` | 播放列表 |
| `Ctrl + G` | 设置 |
| `Ctrl + E` | 展开/收起导航窗格 |
| `Ctrl + F` | 搜索 |

在图片查看器中：`←` / `→` 切换照片，`+` / `-` 缩放，`R` 旋转，`Space` 播放/暂停幻灯片，`Esc` 退出查看器。

## 致谢与许可

本项目基于 [Screenbox](https://github.com/huynhsontung/Screenbox)（MIT License）开发，保留上游许可证与 NOTICE.md 中的第三方声明。品牌名称、应用清单与用户可见文案已调整为 GeekBox；内部命名空间、数据库文件名（`screenbox.db`）为兼容性保持不变。
