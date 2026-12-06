using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace ZoomHost;

/// <summary>
/// Detects the current Windows cursor shape (Hand, I-Beam, Resize arrows, Cross, No, Arrow)
/// using a 3-tier strategy:
/// 1. Exact system HCURSOR handle table (0 ns fast path).
/// 2. Cached 16x16 normalized silhouette + hotspot matcher for custom/cloned/per-DPI cursors.
/// 3. Non-blocking background MTA UIA + WM_NCHITTEST fallback if GetCursorInfo returns null/hidden.
/// </summary>
public sealed class CursorShapeDetector : IDisposable
{
    private const int TemplateGridSize = 16;
    private const int MaxCustomCacheEntries = 128;

    private const uint WM_NCHITTEST = 0x0084;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private const uint SMTO_NORMAL = 0x0000;

    private const int HTLEFT = 10;
    private const int HTRIGHT = 11;
    private const int HTTOP = 12;
    private const int HTTOPLEFT = 13;
    private const int HTTOPRIGHT = 14;
    private const int HTBOTTOM = 15;
    private const int HTBOTTOMLEFT = 16;
    private const int HTBOTTOMRIGHT = 17;

    private static readonly (int OcrId, VectorCursorShape Shape)[] SystemCursorMappings =
    [
        (32512, VectorCursorShape.Arrow),    // OCR_NORMAL
        (32513, VectorCursorShape.IBeam),    // OCR_IBEAM
        (32514, VectorCursorShape.Arrow),    // OCR_WAIT
        (32515, VectorCursorShape.Cross),    // OCR_CROSS
        (32642, VectorCursorShape.SizeNWSE), // OCR_SIZENWSE
        (32643, VectorCursorShape.SizeNESW), // OCR_SIZENESW
        (32644, VectorCursorShape.SizeWE),   // OCR_SIZEWE
        (32645, VectorCursorShape.SizeNS),   // OCR_SIZENS
        (32646, VectorCursorShape.SizeAll),  // OCR_SIZEALL
        (32648, VectorCursorShape.No),       // OCR_NO
        (32649, VectorCursorShape.Hand),     // OCR_HAND
        (32650, VectorCursorShape.Arrow),    // OCR_APPSTARTING
        (32651, VectorCursorShape.Arrow)     // OCR_HELP
    ];

    private readonly record struct CursorTemplate(
        VectorCursorShape Shape,
        ulong[] Bits,
        float HotspotX,
        float HotspotY,
        float AspectRatio);

    private readonly Action? _onFallbackShapeChanged;
    private readonly Dictionary<nint, VectorCursorShape> _systemHandles = new(16);
    private readonly List<CursorTemplate> _startupTemplates = new(16);
    private readonly Dictionary<nint, VectorCursorShape> _customHandleCache = new(64);
    private readonly object _handleLock = new();

    private readonly AutoResetEvent _fallbackWake = new(false);
    private readonly Thread _fallbackThread;

    private long _lastHandleRefreshTicks;
    private int _fallbackActive;
    private int _fallbackPointX;
    private int _fallbackPointY;
    private nint _fallbackOverlayHwnd;
    private int _fallbackShape = (int)VectorCursorShape.Arrow;
    private volatile bool _disposed;

    private static readonly CacheRequest UiaCacheRequest = CreateUiaCacheRequest();

    public CursorShapeDetector(Action? onFallbackShapeChanged = null)
    {
        _onFallbackShapeChanged = onFallbackShapeChanged;

        RefreshSystemHandlesCore(captureTemplates: true);

        _fallbackThread = new Thread(FallbackWorkerLoop)
        {
            Name = "ZoomHost.CursorShapeFallback",
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal
        };
        _fallbackThread.SetApartmentState(ApartmentState.MTA);
        _fallbackThread.Start();
    }

    public void RefreshSystemHandles()
    {
        RefreshSystemHandlesCore(captureTemplates: false);
    }

    private void RefreshSystemHandlesCore(bool captureTemplates)
    {
        lock (_handleLock)
        {
            _systemHandles.Clear();
            if (captureTemplates)
            {
                _startupTemplates.Clear();
            }

            foreach ((int ocrId, VectorCursorShape shape) in SystemCursorMappings)
            {
                nint hCursor = LoadCursor(nint.Zero, ocrId);
                if (hCursor == nint.Zero)
                {
                    continue;
                }

                _systemHandles[hCursor] = shape;

                if (captureTemplates && TryExtractCursorSignature(hCursor, out ulong[] bits, out float hx, out float hy, out float aspect))
                {
                    _startupTemplates.Add(new CursorTemplate(shape, bits, hx, hy, aspect));
                }
            }

            _lastHandleRefreshTicks = Environment.TickCount64;
        }
    }

    public VectorCursorShape Detect(int screenX, int screenY, nint overlayHwnd, bool usedFallbackCursorHide)
    {
        if (_disposed)
        {
            return VectorCursorShape.Arrow;
        }

        if (!usedFallbackCursorHide)
        {
            long now = Environment.TickCount64;
            if (now - Volatile.Read(ref _lastHandleRefreshTicks) >= 3000)
            {
                RefreshSystemHandles();
            }

            CURSORINFO ci = default;
            ci.cbSize = (uint)Marshal.SizeOf<CURSORINFO>();
            if (GetCursorInfo(ref ci) && ci.hCursor != nint.Zero)
            {
                Volatile.Write(ref _fallbackActive, 0);

                lock (_handleLock)
                {
                    if (_systemHandles.TryGetValue(ci.hCursor, out VectorCursorShape sysShape))
                    {
                        return sysShape;
                    }

                    if (_customHandleCache.TryGetValue(ci.hCursor, out VectorCursorShape cachedShape))
                    {
                        return cachedShape;
                    }

                    VectorCursorShape classified = ClassifyCustomCursor(ci.hCursor);
                    if (_customHandleCache.Count >= MaxCustomCacheEntries)
                    {
                        _customHandleCache.Clear();
                    }
                    _customHandleCache[ci.hCursor] = classified;
                    return classified;
                }
            }
        }

        // Tier 3: Non-blocking fallback when GetCursorInfo returns null/hidden or SetSystemCursor replaced handles.
        Volatile.Write(ref _fallbackPointX, screenX);
        Volatile.Write(ref _fallbackPointY, screenY);
        Volatile.Write(ref _fallbackOverlayHwnd, overlayHwnd);
        if (Interlocked.Exchange(ref _fallbackActive, 1) == 0)
        {
            _fallbackWake.Set();
        }

        return (VectorCursorShape)Volatile.Read(ref _fallbackShape);
    }

    private VectorCursorShape ClassifyCustomCursor(nint hCursor)
    {
        if (!TryExtractCursorSignature(hCursor, out ulong[] bits, out float hx, out float hy, out float aspect))
        {
            return VectorCursorShape.Arrow;
        }

        VectorCursorShape bestShape = VectorCursorShape.Arrow;
        float bestScore = float.NegativeInfinity;
        float bestIou = 0.0f;
        float bestDist = float.MaxValue;

        foreach (CursorTemplate tmpl in _startupTemplates)
        {
            float iou = ComputeIoU(bits, tmpl.Bits);
            float dx = hx - tmpl.HotspotX;
            float dy = hy - tmpl.HotspotY;
            float dist = MathF.Sqrt(dx * dx + dy * dy);
            float score = iou - 0.6f * dist;

            if (score > bestScore)
            {
                bestScore = score;
                bestShape = tmpl.Shape;
                bestIou = iou;
                bestDist = dist;
            }
        }

        if (bestIou >= 0.45f && bestDist <= 0.30f)
        {
            return bestShape;
        }

        // Conservative geometric heuristics for custom web/app cursors (e.g. Chrome/Electron/Figma).
        if (hx >= 0.35f && hx <= 0.65f && hy >= 0.35f && hy <= 0.65f && aspect >= 1.45f)
        {
            return VectorCursorShape.IBeam;
        }

        if (hx >= 0.16f && hx <= 0.58f && hy <= 0.28f)
        {
            return VectorCursorShape.Hand;
        }

        return VectorCursorShape.Arrow;
    }

    private static float ComputeIoU(ulong[] a, ulong[] b)
    {
        int inter = 0;
        int union = 0;
        for (int i = 0; i < 4; i++)
        {
            inter += System.Numerics.BitOperations.PopCount(a[i] & b[i]);
            union += System.Numerics.BitOperations.PopCount(a[i] | b[i]);
        }

        return union > 0 ? (float)inter / union : 0.0f;
    }

    private static unsafe bool TryExtractCursorSignature(
        nint hCursor,
        out ulong[] bits,
        out float normHotspotX,
        out float normHotspotY,
        out float aspectRatio)
    {
        bits = new ulong[4];
        normHotspotX = 0.0f;
        normHotspotY = 0.0f;
        aspectRatio = 1.0f;

        if (!GetIconInfo(hCursor, out ICONINFO iconInfo))
        {
            return false;
        }

        try
        {
            bool hasColor = iconInfo.hbmColor != nint.Zero;
            nint hBmp = hasColor ? iconInfo.hbmColor : iconInfo.hbmMask;
            if (hBmp == nint.Zero || GetObject(hBmp, sizeof(BITMAP), out BITMAP bmp) == 0 ||
                bmp.bmWidth <= 0 || bmp.bmHeight <= 0)
            {
                return false;
            }

            int w = bmp.bmWidth;
            int h = hasColor ? bmp.bmHeight : bmp.bmHeight / 2;
            if (w <= 0 || h <= 0 || w > 512 || h > 512)
            {
                return false;
            }

            nint hdc = GetDC(nint.Zero);
            if (hdc == nint.Zero)
            {
                return false;
            }

            bool[] occupied = new bool[w * h];
            int minX = w;
            int minY = h;
            int maxX = -1;
            int maxY = -1;

            try
            {
                if (hasColor)
                {
                    byte[] pixels = new byte[w * h * 4];
                    BITMAPINFO bmi = default;
                    bmi.bmiHeader.biSize = (uint)sizeof(BITMAPINFOHEADER);
                    bmi.bmiHeader.biWidth = w;
                    bmi.bmiHeader.biHeight = -h;
                    bmi.bmiHeader.biPlanes = 1;
                    bmi.bmiHeader.biBitCount = 32;
                    bmi.bmiHeader.biCompression = 0;

                    fixed (byte* pPixels = pixels)
                    {
                        if (GetDIBits(hdc, iconInfo.hbmColor, 0, (uint)h, (nint)pPixels, ref bmi, 0) <= 0)
                        {
                            return false;
                        }
                    }

                    bool anyAlpha = false;
                    for (int i = 3; i < pixels.Length; i += 4)
                    {
                        if (pixels[i] != 0)
                        {
                            anyAlpha = true;
                            break;
                        }
                    }

                    byte[]? maskPixels = null;
                    if (!anyAlpha && iconInfo.hbmMask != nint.Zero)
                    {
                        maskPixels = new byte[w * h * 4];
                        fixed (byte* pMask = maskPixels)
                        {
                            if (GetDIBits(hdc, iconInfo.hbmMask, 0, (uint)h, (nint)pMask, ref bmi, 0) <= 0)
                            {
                                maskPixels = null;
                            }
                        }
                    }

                    for (int y = 0; y < h; y++)
                    {
                        for (int x = 0; x < w; x++)
                        {
                            int idx = (y * w + x) * 4;
                            bool occ = anyAlpha
                                ? pixels[idx + 3] >= 32
                                : (maskPixels is not null && maskPixels[idx] == 0) ||
                                  pixels[idx] != 0 || pixels[idx + 1] != 0 || pixels[idx + 2] != 0;

                            if (occ)
                            {
                                occupied[y * w + x] = true;
                                if (x < minX) minX = x;
                                if (x > maxX) maxX = x;
                                if (y < minY) minY = y;
                                if (y > maxY) maxY = y;
                            }
                        }
                    }
                }
                else
                {
                    int totalH = bmp.bmHeight;
                    byte[] maskPixels = new byte[w * totalH * 4];
                    BITMAPINFO bmi = default;
                    bmi.bmiHeader.biSize = (uint)sizeof(BITMAPINFOHEADER);
                    bmi.bmiHeader.biWidth = w;
                    bmi.bmiHeader.biHeight = -totalH;
                    bmi.bmiHeader.biPlanes = 1;
                    bmi.bmiHeader.biBitCount = 32;
                    bmi.bmiHeader.biCompression = 0;

                    fixed (byte* pMask = maskPixels)
                    {
                        if (GetDIBits(hdc, iconInfo.hbmMask, 0, (uint)totalH, (nint)pMask, ref bmi, 0) <= 0)
                        {
                            return false;
                        }
                    }

                    for (int y = 0; y < h; y++)
                    {
                        for (int x = 0; x < w; x++)
                        {
                            int andIdx = (y * w + x) * 4;
                            int xorIdx = ((y + h) * w + x) * 4;
                            bool andBit = maskPixels[andIdx] > 127;
                            bool xorBit = maskPixels[xorIdx] > 127;
                            // Monochrome cursor: AND=0 (opaque pixel) OR XOR=1 (inverted pixel)
                            if (!andBit || xorBit)
                            {
                                occupied[y * w + x] = true;
                                if (x < minX) minX = x;
                                if (x > maxX) maxX = x;
                                if (y < minY) minY = y;
                                if (y > maxY) maxY = y;
                            }
                        }
                    }
                }
            }
            finally
            {
                ReleaseDC(nint.Zero, hdc);
            }

            if (maxX < minX || maxY < minY)
            {
                return false;
            }

            int boxW = maxX - minX + 1;
            int boxH = maxY - minY + 1;
            aspectRatio = (float)boxH / Math.Max(1, boxW);
            normHotspotX = Math.Clamp((iconInfo.xHotspot - minX + 0.5f) / boxW, 0.0f, 1.0f);
            normHotspotY = Math.Clamp((iconInfo.yHotspot - minY + 0.5f) / boxH, 0.0f, 1.0f);

            for (int gy = 0; gy < TemplateGridSize; gy++)
            {
                int sy0 = minY + (gy * boxH) / TemplateGridSize;
                int sy1 = Math.Max(sy0 + 1, minY + ((gy + 1) * boxH) / TemplateGridSize);

                for (int gx = 0; gx < TemplateGridSize; gx++)
                {
                    int sx0 = minX + (gx * boxW) / TemplateGridSize;
                    int sx1 = Math.Max(sx0 + 1, minX + ((gx + 1) * boxW) / TemplateGridSize);

                    bool cellSet = false;
                    for (int y = sy0; y < sy1 && !cellSet; y++)
                    {
                        int rowOffset = y * w;
                        for (int x = sx0; x < sx1; x++)
                        {
                            if (occupied[rowOffset + x])
                            {
                                cellSet = true;
                                break;
                            }
                        }
                    }

                    if (cellSet)
                    {
                        int bitIndex = gy * TemplateGridSize + gx;
                        bits[bitIndex >> 6] |= 1UL << (bitIndex & 63);
                    }
                }
            }

            return true;
        }
        finally
        {
            if (iconInfo.hbmColor != nint.Zero) DeleteObject(iconInfo.hbmColor);
            if (iconInfo.hbmMask != nint.Zero) DeleteObject(iconInfo.hbmMask);
        }
    }

    private void FallbackWorkerLoop()
    {
        int lastProbedX = int.MinValue;
        int lastProbedY = int.MinValue;
        long lastProbeTicks = 0;

        while (!_disposed)
        {
            if (Volatile.Read(ref _fallbackActive) == 0)
            {
                _fallbackWake.WaitOne(500);
                continue;
            }

            _fallbackWake.WaitOne(50);
            if (_disposed || Volatile.Read(ref _fallbackActive) == 0)
            {
                continue;
            }

            int x = Volatile.Read(ref _fallbackPointX);
            int y = Volatile.Read(ref _fallbackPointY);
            long now = Environment.TickCount64;
            if (x == lastProbedX && y == lastProbedY && (now - lastProbeTicks) < 250)
            {
                continue;
            }

            lastProbedX = x;
            lastProbedY = y;
            lastProbeTicks = now;
            nint overlayHwnd = Volatile.Read(ref _fallbackOverlayHwnd);

            VectorCursorShape shape = ProbeFallbackShapeAtPoint(x, y, overlayHwnd);
            int prev = Interlocked.Exchange(ref _fallbackShape, (int)shape);
            if (prev != (int)shape)
            {
                _onFallbackShapeChanged?.Invoke();
            }
        }
    }

    private static VectorCursorShape ProbeFallbackShapeAtPoint(int screenX, int screenY, nint overlayHwnd)
    {
        nint hwnd = WindowFromPoint(new POINT { X = screenX, Y = screenY });
        if (hwnd != nint.Zero && hwnd != overlayHwnd)
        {
            nint lParam = unchecked((nint)(uint)(((screenY & 0xFFFF) << 16) | (screenX & 0xFFFF)));
            if (SendMessageTimeout(hwnd, WM_NCHITTEST, nint.Zero, lParam, SMTO_ABORTIFHUNG | SMTO_NORMAL, 20, out nint hit) != nint.Zero)
            {
                switch ((int)hit)
                {
                    case HTLEFT:
                    case HTRIGHT:
                        return VectorCursorShape.SizeWE;
                    case HTTOP:
                    case HTBOTTOM:
                        return VectorCursorShape.SizeNS;
                    case HTTOPLEFT:
                    case HTBOTTOMRIGHT:
                        return VectorCursorShape.SizeNWSE;
                    case HTTOPRIGHT:
                    case HTBOTTOMLEFT:
                        return VectorCursorShape.SizeNESW;
                }
            }
        }

        try
        {
            AutomationElement? element;
            using (UiaCacheRequest.Activate())
            {
                element = AutomationElement.FromPoint(new System.Windows.Point(screenX, screenY));
            }

            if (element is null)
            {
                return VectorCursorShape.Arrow;
            }

            ControlType leafType = element.Cached.ControlType;
            bool leafHasTextPattern = element.TryGetCachedPattern(TextPattern.Pattern, out _);

            if (leafType == ControlType.Hyperlink)
            {
                return VectorCursorShape.Hand;
            }

            if (IsHandControlType(leafType))
            {
                return VectorCursorShape.Hand;
            }

            if (leafType == ControlType.Edit || leafType == ControlType.Document)
            {
                return VectorCursorShape.IBeam;
            }

            bool hasTextContainerAncestor = false;
            AutomationElement? current = element;
            for (int depth = 0; depth < 3 && current is not null; depth++)
            {
                AutomationElement? parent;
                using (UiaCacheRequest.Activate())
                {
                    parent = TreeWalker.ControlViewWalker.GetParent(current);
                }

                if (parent is null)
                {
                    break;
                }

                ControlType parentType = parent.Cached.ControlType;
                if (parentType == ControlType.Hyperlink || IsHandControlType(parentType))
                {
                    return VectorCursorShape.Hand;
                }

                if (parentType == ControlType.Edit || parentType == ControlType.Document)
                {
                    hasTextContainerAncestor = true;
                }

                current = parent;
            }

            if (leafType == ControlType.Text && (leafHasTextPattern || hasTextContainerAncestor))
            {
                return VectorCursorShape.IBeam;
            }
        }
        catch
        {
            // Transient ElementNotAvailable / COM timeouts from external processes are expected.
        }

        return VectorCursorShape.Arrow;
    }

    private static bool IsHandControlType(ControlType ct) =>
        ct == ControlType.Button ||
        ct == ControlType.MenuItem ||
        ct == ControlType.TabItem ||
        ct == ControlType.SplitButton ||
        ct == ControlType.CheckBox ||
        ct == ControlType.RadioButton ||
        ct == ControlType.Slider ||
        ct == ControlType.Thumb;

    private static CacheRequest CreateUiaCacheRequest()
    {
        CacheRequest req = new()
        {
            TreeScope = TreeScope.Element,
            AutomationElementMode = AutomationElementMode.Full
        };
        req.Add(AutomationElement.ControlTypeProperty);
        req.Add(TextPattern.Pattern);
        return req;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _fallbackWake.Set();
        _fallbackThread.Join(300);
        _fallbackWake.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CURSORINFO
    {
        public uint cbSize;
        public uint flags;
        public nint hCursor;
        public POINT ptScreenPos;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public bool fIcon;
        public uint xHotspot;
        public uint yHotspot;
        public nint hbmMask;
        public nint hbmColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public nint bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [DllImport("user32.dll")]
    private static extern nint LoadCursor(nint hInstance, int lpCursorName);

    [DllImport("user32.dll")]
    private static extern bool GetCursorInfo(ref CURSORINFO pci);

    [DllImport("user32.dll")]
    private static extern bool GetIconInfo(nint hIcon, out ICONINFO piconinfo);

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint hWnd, nint hDC);

    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(POINT point);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SendMessageTimeout(
        nint hWnd,
        uint msg,
        nint wParam,
        nint lParam,
        uint fuFlags,
        uint uTimeout,
        out nint lpdwResult);

    [DllImport("gdi32.dll")]
    private static extern int GetObject(nint hObject, int nCount, out BITMAP lpObject);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(
        nint hdc,
        nint hbmp,
        uint uStartScan,
        uint cScanLines,
        nint lpvBits,
        ref BITMAPINFO lpbi,
        uint uUsage);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint hObject);
}
