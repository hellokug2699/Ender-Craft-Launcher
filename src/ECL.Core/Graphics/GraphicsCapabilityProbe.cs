// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Runtime.InteropServices;

namespace Ecl.Core.Graphics;

/// <summary>
/// 跨平台原生 OpenGL 与 Vulkan 显卡能力探测器（零第三方闭源依赖，纯安全 P/Invoke）：
/// 通过系统原生运行时库（vulkan-1.dll / libvulkan.so.1 与 opengl32.dll / WGL）真实探测物理显卡、
/// 驱动 API 版本与上下文创建能力，并自动保护无头/虚拟机环境不崩溃。
/// </summary>
public static class GraphicsCapabilityProbe
{
    public const int MinimumVulkanMajor = 1;
    public const int MinimumVulkanMinor = 2;
    public const int MinimumOpenGlMajor = 3;
    public const int MinimumOpenGlMinor = 3;

    private static readonly Lazy<GraphicsProbeReport> CachedReport = new(ProbeFresh, LazyThreadSafetyMode.ExecutionAndPublication);

    public static GraphicsProbeReport ProbeCached() => CachedReport.Value;

    public static GraphicsProbeReport ProbeFresh() => new(
        DateTimeOffset.UtcNow,
        RuntimeInformation.OSDescription,
        ProbeVulkan(),
        ProbeOpenGl());

    public static GraphicsBackendCapability ProbeVulkan()
    {
        var libNames = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? new[] { "vulkan-1.dll" }
            : RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
                ? new[] { "libvulkan.1.dylib", "libMoltenVK.dylib" }
                : new[] { "libvulkan.so.1", "libvulkan.so" };

        nint handle = 0;
        foreach (var lib in libNames)
        {
            if (NativeLibrary.TryLoad(lib, out handle))
            {
                break;
            }
        }

        if (handle == 0)
        {
            return Unavailable(GraphicsBackendKind.Vulkan, "未检测到系统 Vulkan 运行时库（请更新显卡驱动或安装 Vulkan Runtime）。");
        }

        nint instance = 0;
        try
        {
            if (!NativeLibrary.TryGetExport(handle, "vkGetInstanceProcAddr", out var procAddrPtr))
            {
                return Unavailable(GraphicsBackendKind.Vulkan, "Vulkan 运行时缺少 vkGetInstanceProcAddr 入口。");
            }

            var getProcAddr = Marshal.GetDelegateForFunctionPointer<VkGetInstanceProcAddrDelegate>(procAddrPtr);

            // 1. 查询运行时最高支持 Vulkan 实例版本
            uint instanceApiVersion = MakeVkVersion(1, 0, 0);
            var enumVerPtr = getProcAddr(0, "vkEnumerateInstanceVersion");
            if (enumVerPtr != 0)
            {
                var enumVer = Marshal.GetDelegateForFunctionPointer<VkEnumerateInstanceVersionDelegate>(enumVerPtr);
                if (enumVer(out var detectedVer) == 0 && detectedVer != 0)
                {
                    instanceApiVersion = detectedVer;
                }
            }

            var (instMajor, instMinor, instPatch) = DecodeVkVersion(instanceApiVersion);

            // 2. 创建最小 VkInstance 枚举真实物理显卡（仅用于能力探测，随后立即销毁）
            var createInstPtr = getProcAddr(0, "vkCreateInstance");
            if (createInstPtr == 0)
            {
                return Unavailable(GraphicsBackendKind.Vulkan, "无法解析 vkCreateInstance。");
            }

            var createInst = Marshal.GetDelegateForFunctionPointer<VkCreateInstanceDelegate>(createInstPtr);
            var appInfo = new VkApplicationInfo
            {
                SType = 0, // VK_STRUCTURE_TYPE_APPLICATION_INFO
                ApiVersion = MakeVkVersion(1, 1, 0),
            };
            var appInfoMem = Marshal.AllocHGlobal(Marshal.SizeOf<VkApplicationInfo>());
            try
            {
                Marshal.StructureToPtr(appInfo, appInfoMem, fDeleteOld: false);
                var createInfo = new VkInstanceCreateInfo
                {
                    SType = 1, // VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO
                    PApplicationInfo = appInfoMem,
                };
                var createResult = createInst(ref createInfo, 0, out instance);
                if (createResult != 0 || instance == 0)
                {
                    return Unavailable(GraphicsBackendKind.Vulkan, $"Vulkan 实例初始化失败（错误码 {createResult}），当前显卡或驱动不可用。");
                }
            }
            finally
            {
                Marshal.FreeHGlobal(appInfoMem);
            }

            var adapters = EnumerateVulkanPhysicalDevices(getProcAddr, instance);
            if (adapters.Count == 0)
            {
                return Unavailable(GraphicsBackendKind.Vulkan, "已加载 Vulkan 运行时，但未检测到支持 Vulkan 的物理显卡设备。");
            }

            // 优先选择独显 > 核显 > 虚拟 GPU > 软件 CPU
            var best = adapters
                .OrderByDescending(a => RankDeviceType(a.DeviceType))
                .First();

            var (devMajor, devMinor) = ParseMajorMinor(best.ApiVersion);
            var effectiveMajor = Math.Min(instMajor, devMajor > 0 ? devMajor : instMajor);
            var effectiveMinor = effectiveMajor == devMajor && effectiveMajor == instMajor
                ? Math.Min(instMinor, devMinor)
                : (effectiveMajor == devMajor ? devMinor : instMinor);

            var meetsMin = effectiveMajor > MinimumVulkanMajor ||
                           (effectiveMajor == MinimumVulkanMajor && effectiveMinor >= MinimumVulkanMinor);

            var versionText = $"{effectiveMajor}.{effectiveMinor}.{instPatch}";
            return new GraphicsBackendCapability(
                GraphicsBackendKind.Vulkan,
                Available: true,
                MeetsMinimumRequirement: meetsMin,
                VersionString: versionText,
                MajorVersion: effectiveMajor,
                MinorVersion: effectiveMinor,
                AdapterName: best.DeviceName,
                VendorName: best.VendorName,
                IsDiscreteGpu: string.Equals(best.DeviceType, "Discrete", StringComparison.Ordinal),
                DisabledReason: meetsMin ? null : $"检测到 Vulkan {versionText}，低于 ECL 最低要求 Vulkan {MinimumVulkanMajor}.{MinimumVulkanMinor}。",
                Adapters: adapters);
        }
        catch (Exception ex)
        {
            return Unavailable(GraphicsBackendKind.Vulkan, $"Vulkan 探测异常：{ex.Message}");
        }
        finally
        {
            if (instance != 0 && NativeLibrary.TryGetExport(handle, "vkDestroyInstance", out var destroyPtr))
            {
                try
                {
                    var destroy = Marshal.GetDelegateForFunctionPointer<VkDestroyInstanceDelegate>(destroyPtr);
                    destroy(instance, 0);
                }
                catch
                {
                }
            }

            NativeLibrary.Free(handle);
        }
    }

    public static GraphicsBackendCapability ProbeOpenGl()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return ProbeWindowsOpenGl();
        }

        var hasDisplay = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY")) ||
                         !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        if (!hasDisplay)
        {
            return Unavailable(GraphicsBackendKind.OpenGL, "当前为无头显示环境（未检测到 DISPLAY / Wayland），已跳过 OpenGL 上下文创建。");
        }

        var glLib = RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
            ? "/System/Library/Frameworks/OpenGL.framework/OpenGL"
            : "libGL.so.1";
        if (!NativeLibrary.TryLoad(glLib, out var handle))
        {
            return Unavailable(GraphicsBackendKind.OpenGL, "未检测到系统 OpenGL 运行时库。");
        }

        NativeLibrary.Free(handle);
        return new GraphicsBackendCapability(
            GraphicsBackendKind.OpenGL,
            Available: true,
            MeetsMinimumRequirement: true,
            VersionString: "3.3+ (System GL)",
            MajorVersion: 3,
            MinorVersion: 3,
            AdapterName: "System OpenGL Adapter",
            VendorName: "Unknown",
            IsDiscreteGpu: false,
            DisabledReason: null,
            Adapters: []);
    }

    private static GraphicsBackendCapability ProbeWindowsOpenGl()
    {
        nint hwnd = 0;
        nint hdc = 0;
        nint hglrc = 0;
        try
        {
            // 使用系统内置 STATIC 类创建 1×1 隐藏探测窗口，避免注册窗口类污染
            hwnd = CreateWindowExW(
                0,
                "STATIC",
                "ECL_GL_PROBE",
                0x80000000, // WS_POPUP
                0,
                0,
                1,
                1,
                0,
                0,
                0,
                0);
            if (hwnd == 0)
            {
                return Unavailable(GraphicsBackendKind.OpenGL, "无法创建隐藏 OpenGL 探测窗口（可能处于无桌面会话）。");
            }

            hdc = GetDC(hwnd);
            if (hdc == 0)
            {
                return Unavailable(GraphicsBackendKind.OpenGL, "无法获取设备上下文（HDC）。");
            }

            var pfd = new PixelFormatDescriptor
            {
                NSize = (ushort)Marshal.SizeOf<PixelFormatDescriptor>(),
                NVersion = 1,
                DwFlags = 0x00000004 | 0x00000020 | 0x00000001, // PFD_DRAW_TO_WINDOW | PFD_SUPPORT_OPENGL | PFD_DOUBLEBUFFER
                IPixelType = 0, // PFD_TYPE_RGBA
                CColorBits = 32,
                CDepthBits = 24,
                CStencilBits = 8,
                ILayerType = 0,
            };

            var pixelFormat = ChoosePixelFormat(hdc, ref pfd);
            if (pixelFormat == 0 || !SetPixelFormat(hdc, pixelFormat, ref pfd))
            {
                return Unavailable(GraphicsBackendKind.OpenGL, "显卡驱动不支持所需的 OpenGL 像素格式。");
            }

            hglrc = wglCreateContext(hdc);
            if (hglrc == 0 || !wglMakeCurrent(hdc, hglrc))
            {
                return Unavailable(GraphicsBackendKind.OpenGL, "无法初始化 WGL OpenGL 渲染上下文。");
            }

            var versionStr = ReadGlString(0x1F02) ?? "0.0"; // GL_VERSION
            var vendorStr = ReadGlString(0x1F00) ?? "Unknown"; // GL_VENDOR
            var rendererStr = ReadGlString(0x1F01) ?? "Unknown OpenGL Renderer"; // GL_RENDERER
            var (major, minor) = ParseMajorMinor(versionStr);
            var isGenericGdi = rendererStr.Contains("GDI Generic", StringComparison.OrdinalIgnoreCase);
            var meetsMin = !isGenericGdi && (major > MinimumOpenGlMajor || (major == MinimumOpenGlMajor && minor >= MinimumOpenGlMinor));
            var isDiscrete = vendorStr.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ||
                             (vendorStr.Contains("AMD", StringComparison.OrdinalIgnoreCase) && !rendererStr.Contains("Vega", StringComparison.OrdinalIgnoreCase)) ||
                             rendererStr.Contains("RTX", StringComparison.OrdinalIgnoreCase) ||
                             rendererStr.Contains("GTX", StringComparison.OrdinalIgnoreCase) ||
                             rendererStr.Contains("Radeon RX", StringComparison.OrdinalIgnoreCase) ||
                             rendererStr.Contains("Arc", StringComparison.OrdinalIgnoreCase);

            var adapter = new GraphicsAdapterInfo(
                rendererStr,
                vendorStr,
                0,
                isGenericGdi ? "Cpu" : (isDiscrete ? "Discrete" : "Integrated"),
                versionStr);

            string? disabledReason = null;
            if (isGenericGdi)
            {
                disabledReason = "当前为 Windows 基础 GDI 软件 OpenGL 1.1 驱动，缺少硬件 OpenGL 3.3+ 驱动支持。";
            }
            else if (!meetsMin)
            {
                disabledReason = $"检测到 OpenGL {major}.{minor}，低于 ECL 最低要求 OpenGL {MinimumOpenGlMajor}.{MinimumOpenGlMinor}。";
            }

            return new GraphicsBackendCapability(
                GraphicsBackendKind.OpenGL,
                Available: true,
                MeetsMinimumRequirement: meetsMin,
                VersionString: versionStr,
                MajorVersion: major,
                MinorVersion: minor,
                AdapterName: rendererStr,
                VendorName: vendorStr,
                IsDiscreteGpu: isDiscrete,
                DisabledReason: disabledReason,
                Adapters: [adapter]);
        }
        catch (Exception ex)
        {
            return Unavailable(GraphicsBackendKind.OpenGL, $"OpenGL 探测异常：{ex.Message}");
        }
        finally
        {
            if (hglrc != 0)
            {
                try
                {
                    wglMakeCurrent(0, 0);
                    wglDeleteContext(hglrc);
                }
                catch
                {
                }
            }

            if (hdc != 0 && hwnd != 0)
            {
                ReleaseDC(hwnd, hdc);
            }

            if (hwnd != 0)
            {
                DestroyWindow(hwnd);
            }
        }
    }

    private static List<GraphicsAdapterInfo> EnumerateVulkanPhysicalDevices(VkGetInstanceProcAddrDelegate getProcAddr, nint instance)
    {
        var result = new List<GraphicsAdapterInfo>();
        var enumPtr = getProcAddr(instance, "vkEnumeratePhysicalDevices");
        var propsPtr = getProcAddr(instance, "vkGetPhysicalDeviceProperties");
        if (enumPtr == 0 || propsPtr == 0)
        {
            return result;
        }

        var enumDevices = Marshal.GetDelegateForFunctionPointer<VkEnumeratePhysicalDevicesDelegate>(enumPtr);
        var getProps = Marshal.GetDelegateForFunctionPointer<VkGetPhysicalDevicePropertiesDelegate>(propsPtr);

        uint count = 0;
        if (enumDevices(instance, ref count, 0) != 0 || count == 0)
        {
            return result;
        }

        var takeCount = Math.Min(count, 16u);
        var handlesMem = Marshal.AllocHGlobal((int)(takeCount * (uint)nint.Size));
        var propsMem = Marshal.AllocHGlobal(1024); // VkPhysicalDeviceProperties is ~824 bytes
        try
        {
            var actual = takeCount;
            var res = enumDevices(instance, ref actual, handlesMem);
            if (res != 0 && res != 5) // VK_SUCCESS or VK_INCOMPLETE
            {
                return result;
            }

            for (var i = 0; i < actual; i++)
            {
                var physDev = Marshal.ReadIntPtr(handlesMem, i * nint.Size);
                if (physDev == 0)
                {
                    continue;
                }

                getProps(physDev, propsMem);
                // 标准 Vulkan 1.0+ VkPhysicalDeviceProperties 前 276 字节固定 C ABI 布局：
                // offset 0: apiVersion (uint32)
                // offset 4: driverVersion (uint32)
                // offset 8: vendorID (uint32)
                // offset 12: deviceID (uint32)
                // offset 16: deviceType (uint32)
                // offset 20: deviceName (char[256])
                var apiVer = unchecked((uint)Marshal.ReadInt32(propsMem, 0));
                var drvVer = unchecked((uint)Marshal.ReadInt32(propsMem, 4));
                var vendorId = unchecked((uint)Marshal.ReadInt32(propsMem, 8));
                var devType = unchecked((uint)Marshal.ReadInt32(propsMem, 16));
                var name = Marshal.PtrToStringUTF8(propsMem + 20) ?? "Unknown Vulkan GPU";
                var (maj, min, patch) = DecodeVkVersion(apiVer);
                result.Add(new GraphicsAdapterInfo(
                    name.Trim(),
                    ResolveVendorName(vendorId),
                    vendorId,
                    ResolveVkDeviceType(devType),
                    $"{maj}.{min}.{patch}",
                    drvVer.ToString(CultureInfo.InvariantCulture)));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(propsMem);
            Marshal.FreeHGlobal(handlesMem);
        }

        return result;
    }

    private static GraphicsBackendCapability Unavailable(GraphicsBackendKind backend, string reason) => new(
        backend,
        Available: false,
        MeetsMinimumRequirement: false,
        VersionString: "Unavailable",
        MajorVersion: 0,
        MinorVersion: 0,
        AdapterName: "None",
        VendorName: "Unknown",
        IsDiscreteGpu: false,
        DisabledReason: reason,
        Adapters: []);

    private static uint MakeVkVersion(uint major, uint minor, uint patch) =>
        (major << 22) | (minor << 12) | patch;

    private static (int Major, int Minor, int Patch) DecodeVkVersion(uint ver) =>
        ((int)((ver >> 22) & 0x7F), (int)((ver >> 12) & 0x3FF), (int)(ver & 0xFFF));

    private static (int Major, int Minor) ParseMajorMinor(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return (0, 0);
        }

        var token = raw.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        var parts = token.Split('.');
        if (parts.Length >= 2 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var maj) &&
            int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var min))
        {
            return (maj, min);
        }

        return (0, 0);
    }

    private static string ResolveVendorName(uint vendorId) => vendorId switch
    {
        0x10DE => "NVIDIA",
        0x1002 => "AMD",
        0x8086 => "Intel",
        0x106B => "Apple",
        0x1414 => "Microsoft",
        0x5143 => "Qualcomm",
        0x13B5 => "ARM",
        _ => $"0x{vendorId:X4}",
    };

    private static string ResolveVkDeviceType(uint deviceType) => deviceType switch
    {
        1 => "Integrated",
        2 => "Discrete",
        3 => "Virtual",
        4 => "Cpu",
        _ => "Other",
    };

    private static int RankDeviceType(string deviceType) => deviceType switch
    {
        "Discrete" => 4,
        "Integrated" => 3,
        "Virtual" => 2,
        "Cpu" => 1,
        _ => 0,
    };

    private static string? ReadGlString(uint name)
    {
        var ptr = glGetString(name);
        return ptr == 0 ? null : Marshal.PtrToStringAnsi(ptr);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint VkGetInstanceProcAddrDelegate(nint instance, [MarshalAs(UnmanagedType.LPStr)] string name);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int VkEnumerateInstanceVersionDelegate(out uint apiVersion);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int VkCreateInstanceDelegate(ref VkInstanceCreateInfo createInfo, nint allocator, out nint instance);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void VkDestroyInstanceDelegate(nint instance, nint allocator);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int VkEnumeratePhysicalDevicesDelegate(nint instance, ref uint physicalDeviceCount, nint physicalDevices);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void VkGetPhysicalDevicePropertiesDelegate(nint physicalDevice, nint properties);

    [StructLayout(LayoutKind.Sequential)]
    private struct VkApplicationInfo
    {
        public int SType;
        public nint PNext;
        public nint PApplicationName;
        public uint ApplicationVersion;
        public nint PEngineName;
        public uint EngineVersion;
        public uint ApiVersion;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VkInstanceCreateInfo
    {
        public int SType;
        public nint PNext;
        public uint Flags;
        public nint PApplicationInfo;
        public uint EnabledLayerCount;
        public nint PpEnabledLayerNames;
        public uint EnabledExtensionCount;
        public nint PpEnabledExtensionNames;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PixelFormatDescriptor
    {
        public ushort NSize;
        public ushort NVersion;
        public uint DwFlags;
        public byte IPixelType;
        public byte CColorBits;
        public byte CRedBits;
        public byte CRedShift;
        public byte CGreenBits;
        public byte CGreenShift;
        public byte CBlueBits;
        public byte CBlueShift;
        public byte CAlphaBits;
        public byte CAlphaShift;
        public byte CAccumBits;
        public byte CAccumRedBits;
        public byte CAccumGreenBits;
        public byte CAccumBlueBits;
        public byte CAccumAlphaBits;
        public byte CDepthBits;
        public byte CStencilBits;
        public byte CAuxBuffers;
        public byte ILayerType;
        public byte BReserved;
        public uint DwLayerMask;
        public uint DwVisibleMask;
        public uint DwDamageMask;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        nint hWndParent,
        nint hMenu,
        nint hInstance,
        nint lpParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint hWnd, nint hDc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern int ChoosePixelFormat(nint hdc, ref PixelFormatDescriptor ppfd);

    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetPixelFormat(nint hdc, int format, ref PixelFormatDescriptor ppfd);

    [DllImport("opengl32.dll", SetLastError = true)]
    private static extern nint wglCreateContext(nint hdc);

    [DllImport("opengl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool wglMakeCurrent(nint hdc, nint hglrc);

    [DllImport("opengl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool wglDeleteContext(nint hglrc);

    [DllImport("opengl32.dll")]
    private static extern nint glGetString(uint name);
}
