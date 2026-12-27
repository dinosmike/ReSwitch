using System.Runtime.InteropServices;

namespace ReSwitch.Services;

/// <summary>
/// Точная частота через SetDisplayConfig.
/// ChangeDisplaySettingsEx знает только целые герцы: на «60» он может включить 59.951.
/// Если точного режима для разрешения нет, но родной режим экрана идёт ровно на нужной частоте,
/// отправляем на экран родной сигнал, а рабочий стол растягивает Windows (так же делают «Параметры»).
/// </summary>
public static class ExactRefreshService
{
    private const uint QDC_ONLY_ACTIVE_PATHS = 0x2;
    private const uint QDC_VIRTUAL_MODE_AWARE = 0x10;

    private const uint SDC_USE_SUPPLIED_DISPLAY_CONFIG = 0x20;
    private const uint SDC_VALIDATE = 0x40;
    private const uint SDC_APPLY = 0x80;
    private const uint SDC_SAVE_TO_DATABASE = 0x200;
    private const uint SDC_ALLOW_CHANGES = 0x400;
    private const uint SDC_VIRTUAL_MODE_AWARE = 0x8000;

    private const uint MODE_SOURCE = 1;
    private const uint MODE_TARGET = 2;
    private const uint MODE_DESKTOP_IMAGE = 3;

    private const uint GET_TARGET_PREFERRED_MODE = 3;
    private const uint PATH_SUPPORT_VIRTUAL_MODE = 0x8;
    private const uint IDX_INVALID = 0xffff;
    private const int ERROR_INSUFFICIENT_BUFFER = 122;

    private const double HzTolerance = 0.01;

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint Low;
        public int High;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rational
    {
        public uint Num;
        public uint Den;
        public double Value => Den == 0 ? 0 : Num / (double)Den;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PathInfo
    {
        public Luid SourceAdapter;
        public uint SourceId;
        /// <summary>Младшие 16 бит: группа клонов, старшие: индекс режима источника.</summary>
        public uint SourceModeIdx;
        public uint SourceStatus;
        public Luid TargetAdapter;
        public uint TargetId;
        /// <summary>Младшие 16 бит: индекс картинки стола, старшие: индекс режима экрана.</summary>
        public uint TargetModeIdx;
        public uint OutputTechnology;
        public uint Rotation;
        public uint Scaling;
        public Rational RefreshRate;
        public uint ScanLineOrdering;
        public int TargetAvailable;
        public uint TargetStatus;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VideoSignal
    {
        public ulong PixelRate;
        public Rational HSync;
        public Rational VSync;
        public uint ActiveWidth;
        public uint ActiveHeight;
        public uint TotalWidth;
        public uint TotalHeight;
        public uint VideoStandard;
        public uint ScanLineOrdering;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SourceMode
    {
        public uint Width;
        public uint Height;
        public uint PixelFormat;
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DesktopImage
    {
        public int SurfaceWidth;
        public int SurfaceHeight;
        public int RegionLeft;
        public int RegionTop;
        public int RegionRight;
        public int RegionBottom;
        public int ClipLeft;
        public int ClipTop;
        public int ClipRight;
        public int ClipBottom;
    }

    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct ModeInfo
    {
        [FieldOffset(0)] public uint InfoType;
        [FieldOffset(4)] public uint Id;
        [FieldOffset(8)] public Luid Adapter;
        [FieldOffset(16)] public VideoSignal Target;
        [FieldOffset(16)] public SourceMode Source;
        [FieldOffset(16)] public DesktopImage Image;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PreferredMode
    {
        public uint Type;
        public uint Size;
        public Luid Adapter;
        public uint Id;
        public uint Width;
        public uint Height;
        public VideoSignal Signal;
    }

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(uint flags, ref uint pathCount, [Out] PathInfo[] paths,
        ref uint modeCount, [Out] ModeInfo[] modes, IntPtr topology);

    [DllImport("user32.dll")]
    private static extern int SetDisplayConfig(uint pathCount, PathInfo[] paths, uint modeCount, ModeInfo[] modes, uint flags);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref PreferredMode packet);

    /// <summary>Снимок всех экранов вместе с точными частотами, чтобы вернуть всё как было.</summary>
    public sealed class Snapshot
    {
        internal Snapshot(Array paths, Array modes)
        {
            Paths = paths;
            Modes = modes;
        }

        internal Array Paths { get; }
        internal Array Modes { get; }
    }

    public static Snapshot? Capture() =>
        TryQuery(out var paths, out var modes) ? new Snapshot(paths, modes) : null;

    public static bool TryRestore(Snapshot? snapshot)
    {
        if (snapshot is null)
            return false;
        return Set((PathInfo[])snapshot.Paths, (ModeInfo[])snapshot.Modes, SDC_APPLY | SDC_SAVE_TO_DATABASE) == 0;
    }

    /// <summary>
    /// Включает разрешение с ровной частотой через родной сигнал экрана.
    /// false — такой способ не нужен или не подошёл, работает обычное переключение.
    /// </summary>
    public static bool TryApply(int width, int height, double hz)
    {
        if (hz <= 0 || HasExactMode(width, height, hz) || !TryQuery(out var paths, out var modes))
            return false;

        var before = new Snapshot((PathInfo[])paths.Clone(), (ModeInfo[])modes.Clone());
        if (!TryBuild(paths, ref modes, width, height, hz, out var changed))
            return false;

        if (Set(paths, modes, SDC_VALIDATE | SDC_ALLOW_CHANGES) != 0)
            return false;

        if (Set(paths, modes, SDC_APPLY | SDC_ALLOW_CHANGES | SDC_SAVE_TO_DATABASE) == 0 &&
            IsActive(changed, width, height, hz))
            return true;

        TryRestore(before);
        return false;
    }

    /// <summary>Точная частота основного экрана. При дублировании — того экрана, о котором говорит Windows.</summary>
    public static double GetCurrentHz(uint windowsHz)
    {
        if (!TryQuery(out var paths, out var modes))
            return windowsHz;

        foreach (var path in paths)
        {
            var source = path.SourceModeIdx >> 16;
            var target = path.TargetModeIdx >> 16;
            if (source >= modes.Length || target >= modes.Length ||
                modes[source].Source.X != 0 || modes[source].Source.Y != 0)
                continue;

            var hz = modes[target].Target.VSync.Value;
            if (Math.Abs(hz - windowsHz) < 1)
                return Math.Round(hz, 2);
        }

        return windowsHz;
    }

    /// <summary>Заменяет целое «59» на настоящую частоту экрана (59.94, 59.95). Остальное возвращает как есть.</summary>
    public static double ResolveHz(int width, int height, double hz)
    {
        if (hz <= 0 || hz != Math.Floor(hz))
            return Math.Round(hz, 2);

        var rates = GetModes()?
            .Where(m => m.Width == width && m.Height == height)
            .Select(m => m.RefreshRate.Value)
            .ToList();
        if (rates is null || rates.Any(r => Math.Abs(r - hz) <= HzTolerance))
            return hz;

        var real = rates.Where(r => Math.Floor(r) == hz).ToList();
        return real.Count == 0 ? hz : Math.Round(real[0], 2);
    }

    private static bool TryBuild(PathInfo[] paths, ref ModeInfo[] modes, int width, int height, double hz, out List<PathInfo> changed)
    {
        changed = new List<PathInfo>();
        var list = new List<ModeInfo>(modes);

        var sourceIdx = list.FindIndex(m => m.InfoType == MODE_SOURCE && m.Source.X == 0 && m.Source.Y == 0);
        if (sourceIdx < 0)
            return false;

        var source = list[sourceIdx];
        var sameSize = source.Source.Width == width && source.Source.Height == height;
        source.Source.Width = (uint)width;
        source.Source.Height = (uint)height;
        list[sourceIdx] = source;

        for (var i = 0; i < paths.Length; i++)
        {
            ref var path = ref paths[i];
            if (path.SourceModeIdx >> 16 != sourceIdx)
                continue;

            var preferred = new PreferredMode
            {
                Type = GET_TARGET_PREFERRED_MODE,
                Size = (uint)Marshal.SizeOf<PreferredMode>(),
                Adapter = path.TargetAdapter,
                Id = path.TargetId
            };

            // Повёрнутый экран не трогаем: у него ширина и высота сигнала поменяны местами со столом.
            var fits = (path.Flags & PATH_SUPPORT_VIRTUAL_MODE) != 0
                       && path.Rotation <= 1
                       && DisplayConfigGetDeviceInfo(ref preferred) == 0
                       && Math.Abs(preferred.Signal.VSync.Value - hz) <= HzTolerance
                       && preferred.Signal.ActiveWidth >= width
                       && preferred.Signal.ActiveHeight >= height;

            if (!fits)
            {
                // Второй экран в режиме дублирования: при смене размера стола режим ему подберёт Windows.
                if (!sameSize)
                    path.TargetModeIdx = (IDX_INVALID << 16) | IDX_INVALID;
                continue;
            }

            list.Add(new ModeInfo
            {
                InfoType = MODE_TARGET,
                Id = path.TargetId,
                Adapter = path.TargetAdapter,
                Target = preferred.Signal
            });
            list.Add(new ModeInfo
            {
                InfoType = MODE_DESKTOP_IMAGE,
                Id = path.TargetId,
                Adapter = path.TargetAdapter,
                Image = Fit(width, height, (int)preferred.Signal.ActiveWidth, (int)preferred.Signal.ActiveHeight)
            });
            path.TargetModeIdx = ((uint)(list.Count - 2) << 16) | (uint)(list.Count - 1);
            path.RefreshRate = preferred.Signal.VSync;
            path.ScanLineOrdering = preferred.Signal.ScanLineOrdering;
            changed.Add(path);
        }

        modes = Compact(paths, list);
        return changed.Count > 0;
    }

    /// <summary>Убирает режимы, на которые больше никто не ссылается.</summary>
    private static ModeInfo[] Compact(PathInfo[] paths, List<ModeInfo> list)
    {
        var result = new List<ModeInfo>();
        var map = new Dictionary<uint, uint>();

        uint Move(uint idx)
        {
            if (idx == IDX_INVALID || idx >= list.Count)
                return IDX_INVALID;
            if (!map.TryGetValue(idx, out var moved))
            {
                moved = (uint)result.Count;
                result.Add(list[(int)idx]);
                map[idx] = moved;
            }

            return moved;
        }

        for (var i = 0; i < paths.Length; i++)
        {
            ref var p = ref paths[i];
            p.SourceModeIdx = (Move(p.SourceModeIdx >> 16) << 16) | (p.SourceModeIdx & 0xffff);
            p.TargetModeIdx = (Move(p.TargetModeIdx >> 16) << 16) | Move(p.TargetModeIdx & 0xffff);
        }

        return result.ToArray();
    }

    /// <summary>Картинка стола на весь экран с сохранением пропорций.</summary>
    private static DesktopImage Fit(int width, int height, int screenWidth, int screenHeight)
    {
        var scale = Math.Min(screenWidth / (double)width, screenHeight / (double)height);
        var w = Math.Min(screenWidth, (int)Math.Round(width * scale));
        var h = Math.Min(screenHeight, (int)Math.Round(height * scale));
        var left = (screenWidth - w) / 2;
        var top = (screenHeight - h) / 2;
        return new DesktopImage
        {
            SurfaceWidth = screenWidth,
            SurfaceHeight = screenHeight,
            RegionLeft = left,
            RegionTop = top,
            RegionRight = left + w,
            RegionBottom = top + h,
            ClipRight = width,
            ClipBottom = height
        };
    }

    private static bool IsActive(List<PathInfo> changed, int width, int height, double hz)
    {
        if (!DisplaySettingsService.TryGetCurrentMode(out var current, out _) ||
            current.Width != width || current.Height != height ||
            !TryQuery(out var paths, out var modes))
            return false;

        return changed.All(c => paths.Any(p =>
        {
            var idx = p.TargetModeIdx >> 16;
            return p.TargetId == c.TargetId
                   && p.TargetAdapter.Low == c.TargetAdapter.Low
                   && p.TargetAdapter.High == c.TargetAdapter.High
                   && idx < modes.Length
                   && Math.Abs(modes[idx].Target.VSync.Value - hz) <= HzTolerance;
        }));
    }

    private static bool TryQuery(out PathInfo[] paths, out ModeInfo[] modes)
    {
        const uint flags = QDC_ONLY_ACTIVE_PATHS | QDC_VIRTUAL_MODE_AWARE;
        paths = Array.Empty<PathInfo>();
        modes = Array.Empty<ModeInfo>();

        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (GetDisplayConfigBufferSizes(flags, out var pathCount, out var modeCount) != 0)
                return false;

            var p = new PathInfo[pathCount];
            var m = new ModeInfo[modeCount];
            var result = QueryDisplayConfig(flags, ref pathCount, p, ref modeCount, m, IntPtr.Zero);
            if (result == ERROR_INSUFFICIENT_BUFFER)
                continue;
            if (result != 0)
                return false;

            Array.Resize(ref p, (int)pathCount);
            Array.Resize(ref m, (int)modeCount);
            paths = p;
            modes = m;
            return pathCount > 0;
        }

        return false;
    }

    private static int Set(PathInfo[] paths, ModeInfo[] modes, uint flags) =>
        SetDisplayConfig((uint)paths.Length, paths, (uint)modes.Length, modes,
            flags | SDC_USE_SUPPLIED_DISPLAY_CONFIG | SDC_VIRTUAL_MODE_AWARE);

    #region Точный список режимов (DXGI)

    [StructLayout(LayoutKind.Sequential)]
    private struct DxgiMode
    {
        public uint Width;
        public uint Height;
        public Rational RefreshRate;
        public uint Format;
        public uint ScanLineOrdering;
        public uint Scaling;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DxgiOutputDesc
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;

        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
        public int AttachedToDesktop;
        public uint Rotation;
        public IntPtr Monitor;
    }

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid iid, out IntPtr factory);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumChild(IntPtr self, uint index, out IntPtr child);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetOutputDesc(IntPtr self, out DxgiOutputDesc desc);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetModeList(IntPtr self, uint format, uint flags, ref uint count, [Out] DxgiMode[]? modes);

    private static T Method<T>(IntPtr com, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(com), slot * IntPtr.Size));

    /// <summary>Есть ли у основного экрана готовый режим ровно с такой частотой. Если узнать нельзя — считаем, что есть.</summary>
    private static bool HasExactMode(int width, int height, double hz) =>
        GetModes()?.Any(m => m.Width == width && m.Height == height &&
                             Math.Abs(m.RefreshRate.Value - hz) <= HzTolerance) ?? true;

    /// <summary>Все режимы основного экрана с точными частотами, null — узнать не удалось.</summary>
    private static DxgiMode[]? GetModes()
    {
        const uint formatRgba8 = 28;
        var iid = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
        if (CreateDXGIFactory1(ref iid, out var factory) != 0)
            return null;

        try
        {
            for (uint a = 0; Method<EnumChild>(factory, 7)(factory, a, out var adapter) == 0; a++)
            {
                try
                {
                    for (uint o = 0; Method<EnumChild>(adapter, 7)(adapter, o, out var output) == 0; o++)
                    {
                        try
                        {
                            if (Method<GetOutputDesc>(output, 7)(output, out var desc) != 0 ||
                                desc.AttachedToDesktop == 0 || desc.Left != 0 || desc.Top != 0)
                                continue;

                            var getModes = Method<GetModeList>(output, 8);
                            uint count = 0;
                            if (getModes(output, formatRgba8, 0, ref count, null) != 0)
                                return null;
                            var list = new DxgiMode[count];
                            if (getModes(output, formatRgba8, 0, ref count, list) != 0)
                                return null;
                            return list;
                        }
                        finally
                        {
                            Marshal.Release(output);
                        }
                    }
                }
                finally
                {
                    Marshal.Release(adapter);
                }
            }
        }
        finally
        {
            Marshal.Release(factory);
        }

        return null;
    }

    #endregion
}
