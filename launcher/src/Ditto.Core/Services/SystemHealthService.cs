using System.Management;
using System.Runtime.InteropServices;
using Ditto.Core.Models;
using Microsoft.Win32;

namespace Ditto.Core.Services;

public static class SystemHealthService
{
    public static SystemSnapshot Collect(LauncherConfig config)
    {
        var (cpuName, cores) = ReadCpuInfo();
        var (gpuName, gpuVramGb, driverVer) = ReadPrimaryGpuInfo();
        var (totalRamGb, availRamGb) = ReadMemoryStatus();
        var (dimmCount, isSingleChannel) = ReadMemoryTopology();
        var pageFileMb = ReadPageFileTotalMb();
        var hags = ReadHagsEnabled();
        var devMode = ReadDeveloperModeEnabled();
        var monitors = EnumerateMonitors();

        var gameFree = TryGetDriveFreeGb(config.Paths.GameDir);
        var cacheFree = TryGetDriveFreeGb(config.Paths.CacheDir);
        var (pipeFiles, pipeMb) = MeasureFolder(Path.Combine(config.Paths.CacheDir ?? string.Empty, "pipelines"));
        var (shaderFiles, shaderMb) = MeasureFolder(Path.Combine(config.Paths.CacheDir ?? string.Empty, "shaders"));
        var (_, dstorageMb) = MeasureFolder(Path.Combine(config.Paths.CacheDir ?? string.Empty, "dstorage"));

        var isZh = string.Equals(config.Language, "zh-CN", StringComparison.OrdinalIgnoreCase);
        var checks = BuildChecks(
            config, isZh, gpuName, gpuVramGb, totalRamGb, isSingleChannel, dimmCount,
            pageFileMb, hags, devMode, gameFree, cacheFree, pipeFiles, shaderFiles);

        return new SystemSnapshot(
            cpuName,
            cores,
            gpuName,
            gpuVramGb,
            driverVer,
            totalRamGb,
            availRamGb,
            dimmCount,
            isSingleChannel,
            pageFileMb,
            hags,
            devMode,
            gameFree,
            cacheFree,
            pipeFiles,
            pipeMb,
            shaderFiles,
            shaderMb,
            Math.Round(dstorageMb / 1024.0, 2),
            monitors,
            checks);
    }

    public static (long Files, double Megabytes) MeasureFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return (0, 0);
        try
        {
            long files = 0;
            long bytes = 0;
            foreach (var f in new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                files++;
                bytes += f.Length;
            }
            return (files, Math.Round(bytes / (1024.0 * 1024.0), 1));
        }
        catch
        {
            return (0, 0);
        }
    }

    private static List<HealthCheckItem> BuildChecks(
        LauncherConfig config,
        bool isZh,
        string gpuName,
        double vramGb,
        double totalRamGb,
        bool? isSingleChannel,
        int dimmCount,
        double pageFileMb,
        bool? hags,
        bool? devMode,
        double? gameFreeGb,
        double? cacheFreeGb,
        long pipeFiles,
        long shaderFiles)
    {
        var list = new List<HealthCheckItem>();
        var kind = RuntimeLaunchBuilder.DetectRuntimeKind(config.Paths.RuntimeExe);

        string Ok() => isZh ? "已安装" : "OK";
        string Missing() => isZh ? "缺失" : "Missing";
        string Optional() => isZh ? "可选" : "Optional";

        // Runtime executable (or auto-build via bundled hustler_builder.exe)
        var exeExists = !string.IsNullOrWhiteSpace(config.Paths.RuntimeExe) && File.Exists(config.Paths.RuntimeExe);
        var builderExe = RuntimeLaunchBuilder.TryFindCoreBuilderExe(config.Paths.RuntimeExe);
        var canAutoBuild = builderExe is not null;
        list.Add(new HealthCheckItem(
            "runtime_exe",
            "check_runtime_exe",
            exeExists ? "ok" : (canAutoBuild ? "warn" : "error"),
            exeExists
                ? config.Paths.RuntimeExe
                : (canAutoBuild
                    ? (isZh ? "就绪：选择游戏目录后点击启动会自动生成 hustler.exe" : "Ready: hustler.exe will be built automatically on launch")
                    : (isZh ? "未找到运行核心可执行文件" : "Missing runtime executable")),
            exeExists || canAutoBuild ? null : "settings"));

        // Game executable
        var gameExe = string.IsNullOrWhiteSpace(config.Paths.GameDir)
            ? string.Empty
            : Path.Combine(config.Paths.GameDir, RuntimeLaunchBuilder.GameExecutableName);
        var gameOk = !string.IsNullOrWhiteSpace(gameExe) && File.Exists(gameExe);
        list.Add(new HealthCheckItem(
            "game_files",
            "check_game_files",
            gameOk ? "ok" : "error",
            gameOk
                ? (isZh ? $"已就绪：{Path.GetFileName(config.Paths.GameDir)}" : $"Ready: {Path.GetFileName(config.Paths.GameDir)}")
                : (isZh ? "未找到 game_scarlett_master.exe" : "game_scarlett_master.exe not found"),
            gameOk ? null : "settings"));

        // Ditto Core binaries (render.pack, render.pipelines, hustler_game.dll, hustler_builder.exe, ditto_packer.exe, D3D12Core.dll)
        var coreDir = RuntimeLibraryService.ResolveRuntimeBinDirectory(config.Paths.RuntimeExe);
        if (kind == RuntimeKind.Ditto || Directory.Exists(coreDir))
        {
            var packPath = Path.Combine(coreDir, "render.pack");
            var hasPack = File.Exists(packPath);
            var isLegacyPack = hasPack && RuntimeLaunchBuilder.IsLegacyRenderPack(packPath);
            var hasPipelines = File.Exists(Path.Combine(coreDir, "render.pipelines"));
            var hasPipelinesGz = File.Exists(Path.Combine(coreDir, "render.pipelines.gz"));
            var hasGameDll = File.Exists(Path.Combine(coreDir, "hustler_game.dll"));
            var hasD3D12 = File.Exists(Path.Combine(coreDir, "D3D12", "D3D12Core.dll"));
            var hasBuilder = builderExe is not null;
            var hasPacker = RuntimeLaunchBuilder.TryFindPackerExe(config.Paths.RuntimeExe) is not null;
            var allCore = hasPack && !isLegacyPack && hasGameDll && hasD3D12;
            var packLabel = hasPack
                ? (isLegacyPack ? (isZh ? "旧版(建议重建)" : "Legacy (rebuild)") : Ok())
                : (hasPacker ? (isZh ? "待生成" : "Ready to build") : Missing());
            var pipeLabel = hasPipelines
                ? Ok()
                : (hasPipelinesGz ? (isZh ? "待解压" : "Ready to extract") : Optional());
            list.Add(new HealthCheckItem(
                "core_binaries",
                "check_core_binaries",
                allCore ? "ok" : "warn",
                $"render.pack: {packLabel}  |  render.pipelines: {pipeLabel}\nhustler_game.dll: {(hasGameDll ? Ok() : Missing())}  |  D3D12Core.dll: {(hasD3D12 ? Ok() : Missing())}\nhustler_builder.exe: {(hasBuilder ? Ok() : Optional())}  |  ditto_packer.exe: {(hasPacker ? Ok() : Optional())}"));
        }

        // Upscaling and Frame Generation DLLs (shared detection via RuntimeLibraryService)
        {
            var statuses = RuntimeLibraryService.InspectAll(config.Paths.RuntimeExe);
            var hasDlss = RuntimeLibraryService.HasFile(config.Paths.RuntimeExe, "dlss", "nvngx_dlss.dll");
            var hasDlssd = RuntimeLibraryService.HasFile(config.Paths.RuntimeExe, "dlss", "nvngx_dlssd.dll");
            var hasSl = statuses.FirstOrDefault(s => s.Spec.Id == "streamline")?.IsInstalled == true;
            var hasFsr = statuses.FirstOrDefault(s => s.Spec.Id == "fsr")?.IsInstalled == true;
            var hasXess = statuses.FirstOrDefault(s => s.Spec.Id == "xess")?.IsInstalled == true;
            var hasReshade = statuses.FirstOrDefault(s => s.Spec.Id == "reshade")?.IsInstalled == true;

            var coreOk = hasDlss || hasFsr;
            var dlssDetail = isZh
                ? $"DLSS: {(hasDlss ? Ok() : Missing())}，RR: {(hasDlssd ? Ok() : Missing())}，Streamline: {(hasSl ? Ok() : Missing())}，FSR: {(hasFsr ? Ok() : Optional())}，XeSS FG: {(hasXess ? Ok() : Optional())}"
                : $"DLSS: {(hasDlss ? Ok() : Missing())}, RR: {(hasDlssd ? Ok() : Missing())}, Streamline: {(hasSl ? Ok() : Missing())}, FSR: {(hasFsr ? Ok() : Optional())}, XeSS FG: {(hasXess ? Ok() : Optional())}";
            list.Add(new HealthCheckItem(
                "dlss_libs",
                "check_dlss_libs",
                coreOk ? "ok" : "warn",
                dlssDetail,
                coreOk && hasDlssd && hasSl ? null : "runtimes",
                "runtime_libs"));

            list.Add(new HealthCheckItem(
                "reshade",
                "check_reshade",
                "ok",
                hasReshade
                    ? (isZh ? "已检测到（D3D12 初始化前自动加载）" : "Detected (loaded early before D3D12)")
                    : (isZh ? "未安装（可选）" : "Not installed (optional)")));
        }

        // GPU VRAM check
        list.Add(new HealthCheckItem(
            "gpu_vram",
            "check_gpu_vram",
            vramGb >= 10.0 ? "ok" : vramGb >= 8.0 ? "warn" : "error",
            isZh ? $"{gpuName}（{vramGb:0.0} GB 显存）" : $"{gpuName} ({vramGb:0.0} GB VRAM)"));

        // RAM & channel check
        var ramStatus = totalRamGb < 14.0 ? "error" : (isSingleChannel == true ? "warn" : "ok");
        var ramSuffix = dimmCount > 0
            ? (isZh
                ? $"（{dimmCount} 条内存{(isSingleChannel == true ? "，单通道" : string.Empty)}）"
                : $" ({dimmCount} DIMM{(isSingleChannel == true ? ", single-channel" : string.Empty)})")
            : string.Empty;
        list.Add(new HealthCheckItem("ram", "check_ram", ramStatus, $"{totalRamGb:0.0} GB RAM{ramSuffix}"));

        // Pagefile check
        list.Add(new HealthCheckItem(
            "pagefile",
            "check_pagefile",
            pageFileMb >= 8192 ? "ok" : "warn",
            pageFileMb > 0 ? $"{pageFileMb / 1024.0:0.0} GB" : (isZh ? "已禁用或由系统管理" : "Disabled or managed"),
            pageFileMb >= 8192 ? null : "uri",
            "ms-settings:about"));

        // HAGS
        list.Add(new HealthCheckItem(
            "hags",
            "check_hags",
            hags == true ? "ok" : "warn",
            hags == true
                ? (isZh ? "已开启" : "On")
                : hags == false
                    ? (isZh ? "已关闭（帧生成建议开启）" : "Off (recommended On for Frame Generation)")
                    : (isZh ? "未知" : "Unknown"),
            hags == true ? null : "uri",
            "ms-settings:display-advancedgraphics"));

        // Windows Developer Mode (runtime-aware)
        var devStatus = kind == RuntimeKind.Ditto
            ? (devMode == true ? "warn" : "ok")
            : (devMode == false ? "warn" : "ok");
        var devDetail = kind == RuntimeKind.Ditto
            ? (devMode == true
                ? (isZh ? "已开启（Ditto 建议关闭以优化着色器缓存）" : "On (Ditto recommends Off for shader cache)")
                : (isZh ? "已关闭（符合 Ditto 推荐）" : "Off (recommended for Ditto)"))
            : (devMode == true ? (isZh ? "已开启" : "On") : (isZh ? "已关闭" : "Off"));
        list.Add(new HealthCheckItem(
            "dev_mode",
            "check_dev_mode",
            devStatus,
            devDetail,
            "uri",
            "ms-settings:developers"));

        // Cache state
        list.Add(new HealthCheckItem(
            "cache_state",
            "check_cache_state",
            (pipeFiles + shaderFiles) > 0 ? "ok" : "warn",
            isZh
                ? $"管线：{pipeFiles} 个文件，着色器：{shaderFiles} 个文件"
                : $"Pipelines: {pipeFiles} files, Shaders: {shaderFiles} files",
            "compile"));

        // Disk space
        if (cacheFreeGb.HasValue)
        {
            var diskDetail = isZh
                ? $"缓存盘剩余：{cacheFreeGb.Value:0.0} GB" + (gameFreeGb.HasValue ? $" | 游戏盘剩余：{gameFreeGb.Value:0.0} GB" : string.Empty)
                : $"Cache drive free: {cacheFreeGb.Value:0.0} GB" + (gameFreeGb.HasValue ? $" | Game drive free: {gameFreeGb.Value:0.0} GB" : string.Empty);
            list.Add(new HealthCheckItem(
                "disk_cache",
                "check_disk_space",
                cacheFreeGb.Value >= 15.0 ? "ok" : "warn",
                diskDetail));
        }

        return list;
    }

    private static (string Name, int Cores) ReadCpuInfo()
    {
        var cores = Environment.ProcessorCount;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            var name = key?.GetValue("ProcessorNameString")?.ToString()?.Trim();
            if (!string.IsNullOrWhiteSpace(name)) return (name, cores);
        }
        catch { }
        return ("Unknown CPU", cores);
    }

    private static (string Name, double VramGb, string DriverVersion) ReadPrimaryGpuInfo()
    {
        var bestName = "Unknown GPU";
        ulong bestBytes = 0;

        try
        {
            var factoryGuid = new Guid("770aae78-f26f-4dba-a829-253c83d1b387"); // IDXGIFactory1
            if (CreateDXGIFactory1(ref factoryGuid, out var factoryObj) == 0 && factoryObj is IDXGIFactory1 factory)
            {
                try
                {
                    for (uint i = 0; factory.EnumAdapters1(i, out var adapter) == 0; i++)
                    {
                        try
                        {
                            if (adapter.GetDesc1(out var desc) == 0)
                            {
                                var isSoftware = (desc.Flags & 2u) != 0; // DXGI_ADAPTER_FLAG_SOFTWARE
                                if (!isSoftware && desc.DedicatedVideoMemory.ToUInt64() > bestBytes)
                                {
                                    bestBytes = desc.DedicatedVideoMemory.ToUInt64();
                                    bestName = desc.Description?.Trim() ?? "GPU";
                                }
                            }
                        }
                        finally
                        {
                            Marshal.ReleaseComObject(adapter);
                        }
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(factory);
                }
            }
        }
        catch { }

        var driver = string.Empty;
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Name, DriverVersion, AdapterRAM FROM Win32_VideoController");
            foreach (ManagementObject obj in searcher.Get())
            {
                var name = obj["Name"]?.ToString() ?? string.Empty;
                var dv = obj["DriverVersion"]?.ToString() ?? string.Empty;
                if (bestName == "Unknown GPU" && !name.Contains("Basic Render", StringComparison.OrdinalIgnoreCase))
                {
                    bestName = name;
                    if (obj["AdapterRAM"] is uint ram && ram > 0) bestBytes = ram;
                }
                if (!string.IsNullOrWhiteSpace(bestName) && name.Equals(bestName, StringComparison.OrdinalIgnoreCase))
                {
                    driver = FormatNvidiaDriver(bestName, dv);
                }
            }
        }
        catch { }

        var vramGb = Math.Round(bestBytes / (1024.0 * 1024.0 * 1024.0), 1);
        return (bestName, vramGb, string.IsNullOrWhiteSpace(driver) ? "Unknown" : driver);
    }

    private static string FormatNvidiaDriver(string gpuName, string rawVersion)
    {
        if (!gpuName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)) return rawVersion;
        var parts = rawVersion.Split('.');
        if (parts.Length == 4 && parts[2].Length >= 1 && parts[3].Length >= 4)
        {
            var digits = parts[2][^1] + parts[3];
            if (digits.Length == 5)
            {
                return $"{digits[..3]}.{digits[3..]} ({rawVersion})";
            }
        }
        return rawVersion;
    }

    private static (double TotalGb, double AvailGb) ReadMemoryStatus()
    {
        var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (GlobalMemoryStatusEx(ref mem))
        {
            return (
                Math.Round(mem.ullTotalPhys / (1024.0 * 1024.0 * 1024.0), 1),
                Math.Round(mem.ullAvailPhys / (1024.0 * 1024.0 * 1024.0), 1));
        }
        return (0, 0);
    }

    private static (int Count, bool? SingleChannel) ReadMemoryTopology()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Capacity, DeviceLocator FROM Win32_PhysicalMemory");
            var count = 0;
            foreach (ManagementObject _ in searcher.Get()) count++;
            if (count == 0) return (0, null);
            return (count, count == 1);
        }
        catch
        {
            return (0, null);
        }
    }

    private static double ReadPageFileTotalMb()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT AllocatedBaseSize FROM Win32_PageFileUsage");
            double total = 0;
            foreach (ManagementObject obj in searcher.Get())
            {
                total += Convert.ToDouble(obj["AllocatedBaseSize"]);
            }
            return total;
        }
        catch
        {
            return 0;
        }
    }

    private static bool? ReadHagsEnabled()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\GraphicsDrivers");
            if (key?.GetValue("HwSchMode") is int mode)
            {
                return mode == 2;
            }
        }
        catch { }
        return null;
    }

    private static bool? ReadDeveloperModeEnabled()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock");
            if (key?.GetValue("AllowDevelopmentWithoutDevLicense") is int v)
            {
                return v != 0;
            }
        }
        catch { }
        return false;
    }

    private static double? TryGetDriveFreeGb(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root)) return null;
            var di = new DriveInfo(root);
            return di.IsReady ? Math.Round(di.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0), 1) : null;
        }
        catch
        {
            return null;
        }
    }

    public static IReadOnlyList<DisplayMonitorInfo> EnumerateMonitors()
    {
        var list = new List<DisplayMonitorInfo>();
        try
        {
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref RECT _, IntPtr _) =>
            {
                var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
                if (GetMonitorInfo(hMon, ref info))
                {
                    var dev = info.szDevice;
                    var isPrimary = (info.dwFlags & 1) != 0;
                    var dm = new DEVMODE { dmSize = (short)Marshal.SizeOf<DEVMODE>() };
                    var w = info.rcMonitor.right - info.rcMonitor.left;
                    var h = info.rcMonitor.bottom - info.rcMonitor.top;
                    var hz = 60;
                    if (EnumDisplaySettings(dev, -1, ref dm))
                    {
                        w = dm.dmPelsWidth;
                        h = dm.dmPelsHeight;
                        hz = dm.dmDisplayFrequency;
                    }
                    var friendly = $"{dev.Replace(@"\\.\", "")} ({w}x{h} @ {hz}Hz{(isPrimary ? ", Primary" : "")})";
                    list.Add(new DisplayMonitorInfo(dev, friendly, w, h, hz, isPrimary));
                }
                return true;
            }, IntPtr.Zero);
        }
        catch { }
        return list;
    }

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object ppFactory);

    [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIFactory1
    {
        void SetPrivateData();
        void SetPrivateDataInterface();
        void GetPrivateData();
        void GetParent();
        void EnumAdapters();
        void MakeWindowAssociation();
        void GetWindowAssociation();
        void CreateSwapChain();
        void CreateSoftwareAdapter();
        [PreserveSig]
        int EnumAdapters1(uint adapter, [MarshalAs(UnmanagedType.Interface)] out IDXGIAdapter1 ppAdapter);
        [PreserveSig]
        bool IsCurrent();
    }

    [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter1
    {
        void SetPrivateData();
        void SetPrivateDataInterface();
        void GetPrivateData();
        void GetParent();
        void EnumOutputs();
        void GetDesc();
        void CheckInterfaceSupport();
        [PreserveSig]
        int GetDesc1(out DXGI_ADAPTER_DESC1 pDesc);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_ADAPTER_DESC1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public UIntPtr DedicatedVideoMemory;
        public UIntPtr DedicatedSystemMemory;
        public UIntPtr SharedSystemMemory;
        public long AdapterLuid;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX lpmi);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettings(string lpszDeviceName, int iModeNum, ref DEVMODE lpDevMode);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int left, top, right, bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public short dmSpecVersion;
        public short dmDriverVersion;
        public short dmSize;
        public short dmDriverExtra;
        public int dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public int dmDisplayOrientation;
        public int dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel;
        public int dmPelsWidth;
        public int dmPelsHeight;
        public int dmDisplayFlags;
        public int dmDisplayFrequency;
    }
}
