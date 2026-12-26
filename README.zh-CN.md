<p align="center">
  <img src="launcher/src/Ditto.App/Assets/DittoIcon.png" alt="Ditto" width="112" height="112" />
</p>

<h1 align="center">Ditto</h1>

<p align="center">
  面向 Windows x64 的 Xbox Series 兼容层，自带原生 WinUI 3 桌面界面。
  <br />
  <strong>v0.8.0</strong> · Windows 10/11 x64 · GPL-3.0-or-later · <a href="README.md">English</a>
</p>

<p align="center">
  <img src="docs/images/home-dark.png" alt="Ditto 主页界面" width="900" />
</p>

---

Ditto 用于在 Windows 10/11 x64 上原生运行受支持的 Xbox Series 游戏文件（`1.0.2.1`）。它在 Hustler / larp 兼容层基础上提供本地着色器包构建、紧急贴图优先队列、DLSS 光线重建、原始反射、拍照模式截图保存、离线成就与帧时间调优，并附带中英文双语 WinUI 3 桌面启动器（`Ditto.exe`）。

> **免责声明：** 本仓库及 Release 发布包**不包含**游戏本体文件、资源、存档、着色器缓存或专有 SDK 动态库（DLSS、Streamline、FSR、XeSS、ReShade）。请自行准备合法的游戏副本及所需的可选运行库。

## 界面与实机截图

### 桌面界面（深色 / 浅色）

| 画质设置（深色） | 画质设置（浅色） |
| :---: | :---: |
| ![画质设置 深色](docs/images/graphics-dark.png) | ![画质设置 浅色](docs/images/graphics-light.png) |

| 首次运行欢迎页 | 初始化与硬件检测 |
| :---: | :---: |
| ![OOBE 欢迎页](docs/images/oobe-welcome.png) | ![OOBE 设置页](docs/images/oobe-setup.png) |

### 实机渲染（2560x1440，DLSS 质量档，光线重建 + 原始反射）

| 车身与玻璃反射 | 白天实机画面 |
| :---: | :---: |
| ![实机反射效果](docs/images/ingame-reflections.jpg) | ![白天实机画面](docs/images/ingame-gameplay.jpg) |

## 实测跑分（纯原生帧率，关闭帧生成）

测试平台：Windows 11 x64 · **AMD Ryzen 5 5600X** · **16 GB RAM** · **NVIDIA GeForce RTX 4070 SUPER (12 GB)** · 驱动 **621.47**。

统一测试条件：
- 使用同一份存档（`SARC0015/v1316`）的独立临时副本，互不影响
- `2560x1440` 无边框窗口、HDR 开启、`DLSS Quality`（内部 `1712x960`）、`CAS 0.2`、**关闭帧生成（纯原生渲染帧率）**
- 开启 `Ray Reconstruction`、`Raw Reflections`、`Full Reflections`、`Texture Detail: Full`
- 对齐阴影/GI/反射档位（太阳/局部/光追阴影 `low`，柔化 `medium`，GI/光照/水面/时间循环 `high`，反射 `ultra`）

| 版本 / 场景 | Draws/frame | 原生 FPS | 中位帧时间 | p95 / p99 | VRAM（已用 / 预算） | 备注 |
| :--- | :---: | :---: | :---: | :---: | :---: | :--- |
| **Ditto v0.7.0 PGO（本地 pack，预热后）** | - | **45.5 - 47.7** | **20.7 ms** | - / **26.4 ms** | 9,188 / 10,128 MB | `ditto_packer.exe` 构建包，`0` 缺失着色器，`Errors: 0` |
| **Ditto v0.7.0 PGO（`bench3way`）** | 4,641 - 4,736 | **40.0 - 41.5** | **23.9 - 24.9 ms** | - / **28.1 - 34.6 ms** | 9,055-9,075 / 10,165 MB | 紧急贴图队列 + 双 `joined` 键（`0` 崩溃，`0` 无效等待） |
| **Ditto v0.5.0 PGO（`testspot`）** | 5,248 | **44.7 - 46.1** | **21.4 - 21.6 ms** | 24.8-27.5 / 29.5-32.5 ms | 10,100-10,110 / 10,528 MB | 定点机位，帧时间平稳，0 崩溃 |
| **Ditto v0.5.0 PGO（`LARP_RR_RAW_NO_SSR=0`）** | 4,594 - 4,689 | **40.7 - 42.5** | **23.3 - 24.7 ms** | 29.2-31.8 / 31.4-34.6 ms | 9,058-9,093 / 10,396-10,421 MB | 与 LMB 0.8.1 同 draw 负载下 **+7.0~8.1 fps** |
| **Ditto v0.5.0 PGO（默认 `NO_SSR=1`）** | 5,262 - 5,356 | **35.2 - 37.0** | **26.8 - 28.6 ms** | 30.1-33.0 / 31.4-45.5 ms | - | Beer RR 下抑制 SSR 叠影；draw 多约 650 仍快于 LMB |
| **LMB 0.8.1** | 4,621 - 4,683 | **33.7 - 34.4** | **28.9 - 29.6 ms** | 31.9-33.0 / 33.2-38.0 ms | 8,159-8,517 / 10,035-10,096 MB | 启动预热 8,932 条管线并进图后的稳态成绩 |
| **VODKA 0.9.2** | - | 未测得 | - | - | - | 自动测试超时前仍在菜单预热 `30,836 -> 27,538` 条管线（约 40/s） |

> **关于可移植 AVX2 + PGO：** 使用 PGO 档案配合可移植 `+avx2,+fma,+bmi1,+bmi2` 指令集编译 `hustler_game.dll`，相比未开 PGO 的版本可提升约 **4 到 5 fps**，同时避免 `target-cpu=native` 导致的跨 CPU 不兼容问题。

## 下载与快速上手

1. 前往 [Releases](https://github.com/DobyKoishi/Ditto/releases/latest) 下载 **`Ditto-v0.8.0-win-x64.zip`**（可配合 `SHA256SUMS.txt` 校验完整性）。
2. 解压到非 `Program Files` 目录（例如 `D:\Ditto\`）。
3. 确保已安装 [.NET 8 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/8.0)（Windows App Runtime 已随包自带）。
4. 打开 `Ditto.exe`：
   - 首次启动会自动扫描附近的游戏目录（`game_scarlett_master.exe`）、运行核心（`hustler.exe` / `ditto-core.exe`）及已有 **Ditto**、**VODKA** 或 **LMB** 安装。
   - 选择从 VODKA / LMB 导入时，Ditto 会将配置、存档与键位**复制**到自己的目录中，不改动原文件夹。
   - 发布包 `core\` 目录已自带可移植 AVX2 + PGO 的 **`hustler_game.dll`**、**`hustler_builder.exe`**、**`ditto_packer.exe`**、**`D3D12\D3D12Core.dll`**、**`bindings.ini`** 以及压缩后的管线元数据 **`render.pipelines.gz`**（约 1.16 MB，不含游戏派生着色器二进制）。
   - 首次启动（或在 **系统 -> 生成着色器包** 中）时，Ditto 会自动解压 `render.pipelines`、用 **`hustler_builder.exe`** 生成 `hustler.exe`，并调用 **`ditto_packer.exe`** 从你自己的游戏文件中一次性生成本地 `render.pack`（支持取消后断点续传，并按 NVIDIA / AMD / Intel 自动传参）。
   - 若你已有 `hustler-by-cointoss\bin\`，把 `core\hustler_game.dll` 覆盖进去（建议先备份原文件），保留原有 `render.pack` / `render.pipelines`，在 Ditto 设置里指向 `bin\hustler.exe` 即可。
5. 在 **主页** 选择画质预设，首次游玩（或更新驱动后）务必完成一次 **编译管线**，然后点击 **启动游戏**。

游戏内快捷键：
- **F9**：性能监控面板
- **F10**：游戏内设置菜单

## v0.8.0 更新内容

自 `v0.7.0` 起的完整更新记录请参阅 [CHANGELOG.md](CHANGELOG.md)。

- **帧率提升与 4 队列 D3D12 异步计算**：启用 4 条异步计算队列分担计算与光追加速结构任务，并优化 CPU 命令录制、图形 PSO 预热与帧内存分配。
- **GPU 着色器优化（需重建 `render.pack`）**：新增多项 DXIL 编译器优化通道以及原始反射 / 水面光线循环规则。从旧版本升级的玩家请在 **系统 -> 生成着色器包**（或 `ditto_packer.exe`）中重建 `render.pack`。
- **更清晰的 DLSS 光线重建反射**：首帧即启用原始追踪命中距离捕获，并激活镜面运动向量、粗糙度展宽与湿润表面处理，明显减少转镜头时的反射拖影与噪点。
- **稳定性、显示与超分修复**：加入持久剔除管线、冗余模板拷贝消除、着色器编译内存保护与任务脚本空指针防护（另提供默认关闭的 `DARNER_INDIRECT_CLAMP=1` 供排障）；修复无边框 16:10 / 非匹配比例画面拉伸，修复 XeSS 帧生成死锁，并为实验性 DLSS 5 补全 D3D12 Enhanced Barriers。
- **启动器与自更新加固**：自更新强制校验 SHA-256 并防护 Zip-Slip 解压，修复 `play.log` 与离线成就保存并发冲突，优化递归存档备份恢复。

## 核心功能

- **不覆盖分辨率的画质预设**：四个预设仅调整渲染质量项，**不会改动**玩家的分辨率、显示模式、HDR、帧率上限、超分方式、DLSS 预设或帧生成设置。
- **拍照模式 PNG 保存与相册**：挂钩 `XAppCaptureTakeScreenshot`（`0x55D_E988`），按 VODKA 同命名规则保存到 `<data>/screenshots/`；内置 **相册** 页面支持缩略图网格、灯箱浏览、复制图片、定位文件、删除确认及 VODKA / LMB 导入。
- **离线成就与存档同步**：内置 55 项完整成就目录（1000 G）、读档 60 秒静默导入窗口、原子落盘与游戏内解锁提示；**成就** 页面支持筛选、搜索、隐藏成就防剧透开关、同步与备份重置。
- **首次启动检测与数据导入**：自动扫描游戏目录、已有 Ditto 配置及 VODKA / LMB 安装，将导入的配置、存档与键位复制到 Ditto 独立目录，检测到已编译缓存自动跳过编译提示。
- **可移植 AVX2 + PGO 与硬件识别**：采用 `+avx2,+fma,+bmi1,+bmi2` 与 PGO 构建（不使用 `target-cpu=native`），在 `!has_depth` 下门控 `bilateral3` 多余天空贴图读取，并准确识别 16 GB 物理内存（可用 15.7-15.9 GB）以给出合适预设建议。

## 画质预设

| 预设 | 目标配置 | 纹理细节 | 光线重建 (RR) | 反射 | 阴影 | 适用场景 |
| --- | --- | --- | --- | --- | --- | --- |
| **Series S** | `series-s` | `1 level down` | 关闭 | Medium | Low | 8 GB 显卡或追求更低显存占用 |
| **Series X** | `series-x` | Full | 开启（`default`） | High | Medium | 开启光线重建的均衡主机画质 |
| **Series X Advanced** | `series-x` | Full | 开启（`bilateral3`） | Ultra + Raw + Full | 太阳/局部/光追 Low，柔化 Medium | 高清晰度反射与较轻阴影负担 |
| **PS5 Pro** | `series-x` | Full | 开启（`default`） | Ultra + Raw + Full | 太阳/局部/柔化 High，光追局部 Ultra | 更高的阴影、体积雾、人物与载具细节（关闭 VRS） |

## 可选运行库目录

将你需要的第三方动态库放到 `hustler.exe` / `ditto-core.exe` 同级的对应子目录中即可：

| 目录 | 所需文件 | 对应功能 |
| --- | --- | --- |
| `dlss\` | `nvngx_dlss.dll`、`nvngx_dlssd.dll` | DLSS 超分辨率与光线重建 |
| `dlssnr\` | `nvngx_dlssnr.dll` | DLSS 5 神经渲染（实验性） |
| `streamline\` | `sl.interposer.dll` 与 Streamline 插件 | DLSS 帧生成与 NVIDIA Reflex |
| `fsr\` | `amd_fidelityfx_loader_dx12.dll` + `amd_fidelityfx_upscaler_dx12.dll`（或 `amd_fidelityfx_dx12.dll`） | AMD FSR 超分辨率 |
| `xess\` | `libxess_fg.dll`、`libxell.dll` | Intel XeSS 帧生成 |
| `reshade\` | `ReShade64.dll`（或置于可执行文件旁的 `dxgi.dll`） | ReShade 后处理 |
| `mods\` | `.asi`、`.dll`（及可选 `ViceHook.dll`） | 原生模组（默认开启） |

## 核心特性概览

- **超分辨率与神经渲染**：NVIDIA DLSS SR（预设 `M`、`L`、`K`、`J`、`E`）、AMD FSR、实验性 DLSS 5 神经渲染（含 D3D12 Enhanced Barriers）、CAS/RCAS 锐化。
- **光追与反射**：完整 DLSS 光线重建（`u4` 镜面运动向量、首帧统一 `R16G16_FLOAT` 原始追踪命中距离捕获、`RR_TOKSVIG` 粗糙度展宽、`ORDERED_WET` 湿润涂层处理、580+ 驱动自动 Preset F 配合 `bilateral3` 命中距离滤波）、`raw_reflections`、`full_reflections`、`rt_reflections` 实时调校。
- **帧生成**：NVIDIA Streamline（2x 至 4x）与 Intel XeSS 帧生成，配合 NVIDIA Reflex 与无 HUD 场景分离。
- **关闭 ReBAR 回退**：不可用 `GPUUploadHeapSupported` 时自动回退至 `D3D12_HEAP_TYPE_CUSTOM`（经 PCIe 较慢，建议在 BIOS 开启 ReBAR）。
- **超宽屏、16:10、HDR10 与过场黑边**：多比例自动 UI 缩放与无边框居中黑边宽高比保护、原生 BT.2020 PQ HDR10 以及实时 `cutscene_bars` 开关。
- **手柄与音频**：`bindings.ini` 改键、DualSense 自适应扳机、灯条、触控板、手柄扬声器（USB 与蓝牙 Opus）及蓝牙 3 kHz 触觉反馈。
- **模组与 ReShade**：默认加载 `.asi`/`.dll` 原生模组并支持提前加载 ReShade（`LARP_RESHADE=0` 可关闭）。
- **CPU、异步计算与内存优化**：4 队列 D3D12 异步计算路由、CPU 命令录制优化（100% 图形 PSO 预热、O(1) 分桶帧内存分配器、异步备用贴图堆补充）、AVX2/AVX-512 软件遮挡剔除（`LARP_OCCLUSION_OPT=1`）、按内存动态调整管线保留上限及 DirectStorage 调度补丁。

## 便携模式与数据安全

- 界面配置（`ditto-config.json`、`ditto-window.json`、`playtime.json`、`mod-profiles.json`）默认位于 `%APPDATA%\Ditto`。在 `Ditto.exe` 同级创建空的 `ditto-portable.txt` 即可启用便携模式。
- 首次修改已有 `settings.ini` 前，Ditto 会自动保存 `settings.ini.ditto.bak` 备份。

## 致谢与参考项目

Ditto 在开发与调优过程中使用了或参考了以下开源项目与社区贡献，在此致谢：

- [Hustler by CoinToss](https://github.com/codyrainy-bit/hustler-by-cointoss)（Hustler d137 基础运行核心与工程结构）
- VODKA（Raw/Full 反射思路、拍照模式命名规范、PS5 Pro 预设参考、启动器交互与显存估算）
- [larp-more-better (LMB)](https://github.com/larp-more-better/larp-more-better)（`rtultra` 实时光追反射调校、DXIL 优化通道、离线成就格式与预设参考）
- [Darner](https://git.gtahub.st/TrustNo1/Darner)（`darner-archive`、`darner-shader`、`darner-pack` 与 `shaders/replace` 本地 `render.pack` 生成器、`mouselook`、`menumouse`、`mnk`、`vi_patch`、提示字体挂钩、BCPack 一致性测试、PGO 辅助、`cvv`、`shapes`、`cutscene_bars`、`fsr`、`speaker`、蓝牙触觉、开发者模式着色器缓存保活、`reflection_tiles` 修复呈现锁计时与稳定性/带宽套件）
- [Nerr](https://git.gtahub.st/Nerr/larp-nerr)（紧急贴图优先队列 `to_the_front` / `Files::first`、按槽位掩码缓存 `Run` 描述符、单次 `Create*View` + 拷贝、`pieces::committed` 快速路径、掉帧后均匀帧节拍NVIDIA DRS Resizable BAR 自动开启与原始反射/水面光线循环规则）
- [Fidelity Hustler](https://github.com/808squigg/Fidelity)（经 Nerr 移植：RT 地址冲突保留 `numbers.rs`、16 GB+ 显存启用的 `rt_room` BVH 预算扩展、`unheld` 视图挂死防护、AMD 玻璃预通道跳过、按可用内存限制管线编译线程、`Tex::refused()` 与更快设备移除上报）
- [dualsense-ps5-parity](https://github.com/Chris346logo/dualsense-ps5-parity)（Chris346logo，DualSense 扬声器混音组方案）
- [jaxe](https://github.com/MrEikka/jaxe)（MrEikka，Intel XeSS 帧生成交换链实现）
- [VI-Patch](https://github.com/ZiZc3/VI-Patch)（ZiZc3，屏幕边缘补丁）
- [Larp-Universal-Rain-Fix](https://github.com/KetcappDev/Larp-Universal-Rain-Fix)（MIT，雨天修复参考）
- [larp-weather-fix](https://github.com/sov87/larp-weather-fix)（天气修复参考）
- [MFG-Unlocker](https://github.com/dashdogy/MFG-Unlocker)（RTX 20/30/40 帧生成支持参考）
- [VI-Ultrawide](https://github.com/outcome/VI-Ultrawide)（超宽屏比例与 HUD 布局参考）

## 从源码构建

### 核心运行时（Rust）

需要 Rust 1.98.1（由 `rust-toolchain.toml` 指定）与 Visual Studio C++ 构建工具。

```powershell
cargo check --locked -p hustler-game
cargo build --release --locked -p hustler-game --lib
cargo build --release --locked -p hustler-game --bin hustler
cargo build --release --locked -p darner-pack --bin ditto_packer
```

可移植 AVX2 构建可传入 `-Ctarget-feature=+avx2,+fma,+bmi1,+bmi2`。

### 桌面界面（.NET 8 / WinUI 3）

需要 Windows 10（19041 及以上）或 Windows 11 x64 与 .NET 8 SDK，无需安装 Visual Studio。

```powershell
dotnet test launcher\tests\Ditto.Core.Tests\Ditto.Core.Tests.csproj -c Release -p:Platform=x64
dotnet publish launcher\src\Ditto.App\Ditto.App.csproj -c Release -p:Platform=x64 -r win-x64 --self-contained false
```

## 许可证

GPL-3.0-or-later，详见 [LICENSE](LICENSE)。
