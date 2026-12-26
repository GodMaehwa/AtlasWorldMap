namespace AtlasWorldMap
{
    using System.ComponentModel;
    using System.Numerics;
    using System.Runtime.InteropServices;
    using SkiaSharp;

    internal readonly record struct WindowBounds(int X, int Y, int Width, int Height);

    internal sealed class AtlasMapWindow : IDisposable
    {
        private const uint RefreshMessage = 0x8001;
        private const uint QuitMessage = 0x8002;
        private const float MinimumNameScale = 24f;
        private const float MinimumContentScale = 16f;
        private const float MaximumScale = 80f;
        private static readonly SKColor PositionColor = new(255, 40, 40);

        private readonly object gate = new();
        private readonly string title;
        private readonly string emptyText;
        private readonly WindowBounds gameBounds;
        private readonly WindowBounds? savedBounds;
        private readonly WindowProcedure procedure;
        private readonly Thread thread;

        private IntPtr handle;
        private bool disposed;
        private bool closed;
        private Exception? error;
        private WindowBounds? movedBounds;
        private AtlasScene? nextScene;
        private Vector2? nextPosition;

        private readonly Dictionary<string, SKImage?> icons = new(StringComparer.Ordinal);
        private AtlasScene? scene;
        private Vector2? position;
        private Viewport view = new(Vector2.Zero, 1f);
        private bool fitted = true;
        private bool following;
        private bool dragging;
        private Vector2 dragPoint;
        private SKBitmap? map;
        private SKBitmap? frame;
        private bool mapDirty = true;

        public AtlasMapWindow(string title, string emptyText, WindowBounds? savedBounds, WindowBounds gameBounds)
        {
            this.title = title;
            this.emptyText = emptyText;
            this.savedBounds = savedBounds;
            this.gameBounds = gameBounds;
            this.procedure = this.HandleMessage;
            this.thread = new Thread(this.Run) { IsBackground = true, Name = "AtlasWorldMap map window" };
            this.thread.Start();
        }

        private delegate IntPtr WindowProcedure(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

        private delegate bool MonitorProcedure(IntPtr monitor, IntPtr dc, IntPtr area, IntPtr data);

        public bool IsClosed
        {
            get
            {
                lock (this.gate) return this.closed;
            }
        }

        public Exception? Error
        {
            get
            {
                lock (this.gate) return this.error;
            }
        }

        public WindowBounds? TakeMovedBounds()
        {
            lock (this.gate)
            {
                var result = this.movedBounds;
                this.movedBounds = null;
                return result;
            }
        }

        public void SetScene(AtlasScene? value)
        {
            lock (this.gate)
            {
                this.nextScene = value;
                this.Post(RefreshMessage);
            }
        }

        public void SetPosition(Vector2 value)
        {
            lock (this.gate)
            {
                if (this.nextPosition is { } last && Vector2.DistanceSquared(last, value) < 0.0025f) return;
                this.nextPosition = value;
                this.Post(RefreshMessage);
            }
        }

        public void Dispose()
        {
            lock (this.gate)
            {
                this.disposed = true;
                this.Post(QuitMessage);
            }

            this.thread.Join(3000);
        }

        private void Post(uint message)
        {
            if (this.handle != IntPtr.Zero) PostMessage(this.handle, message, IntPtr.Zero, IntPtr.Zero);
        }

        private void Run()
        {
            var instance = GetModuleHandle(null);
            var className = "AtlasWorldMap_" + Guid.NewGuid().ToString("N");
            var registered = false;
            try
            {
                var windowClass = new WindowClass
                {
                    Size = (uint)Marshal.SizeOf<WindowClass>(),
                    Style = 0x0008,
                    Procedure = Marshal.GetFunctionPointerForDelegate(this.procedure),
                    Instance = instance,
                    Cursor = LoadCursor(IntPtr.Zero, new IntPtr(32512)),
                    ClassName = className,
                };
                if (RegisterClassEx(ref windowClass) == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
                registered = true;

                var bounds = this.StartBounds();
                var window = CreateWindowEx(
                    0, className, this.title, 0x00CF0000, bounds.X, bounds.Y, bounds.Width, bounds.Height,
                    IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
                if (window == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());

                bool stop;
                lock (this.gate)
                {
                    this.handle = window;
                    stop = this.disposed;
                    this.Post(RefreshMessage);
                }

                if (stop) DestroyWindow(window);
                else ShowWindow(window, 4);

                while (GetMessage(out var message, IntPtr.Zero, 0, 0) > 0)
                {
                    TranslateMessage(ref message);
                    DispatchMessage(ref message);
                }
            }
            catch (Exception ex)
            {
                this.Fail(ex);
            }
            finally
            {
                lock (this.gate)
                {
                    this.handle = IntPtr.Zero;
                    this.closed = true;
                }

                if (registered) UnregisterClass(className, instance);
                this.map?.Dispose();
                this.frame?.Dispose();
                foreach (var icon in this.icons.Values) icon?.Dispose();
                GC.KeepAlive(this.procedure);
            }
        }

        private void Fail(Exception ex)
        {
            lock (this.gate) this.error ??= ex;
        }

        private IntPtr HandleMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (this.TryHandle(window, message, wParam, lParam, out var result)) return result;
            }
            catch (Exception ex)
            {
                this.Fail(ex);
                if (message != 0x0002) DestroyWindow(window);
                return IntPtr.Zero;
            }

            return DefWindowProc(window, message, wParam, lParam);
        }

        private bool TryHandle(IntPtr window, uint message, IntPtr wParam, IntPtr lParam, out IntPtr result)
        {
            result = IntPtr.Zero;
            switch (message)
            {
                case RefreshMessage:
                    this.Refresh(window);
                    return true;
                case QuitMessage:
                    DestroyWindow(window);
                    return true;
                case 0x0002:
                    PostQuitMessage(0);
                    return true;
                case 0x0005:
                    this.Redraw(window);
                    return true;
                case 0x000F:
                    this.Paint(window);
                    return true;
                case 0x0014:
                    result = new IntPtr(1);
                    return true;
                case 0x0021 when (lParam.ToInt64() & 0xFFFF) == 1:
                    result = new IntPtr(3);
                    return true;
                case 0x0201:
                    this.dragging = true;
                    this.dragPoint = PointOf(lParam);
                    SetCapture(window);
                    return true;
                case 0x0200 when this.dragging:
                    var point = PointOf(lParam);
                    if (point == this.dragPoint) return true;
                    this.view = this.view with { Origin = this.view.Origin - ((point - this.dragPoint) / this.view.Scale) };
                    this.dragPoint = point;
                    this.fitted = false;
                    this.following = false;
                    this.Redraw(window);
                    return true;
                case 0x0202:
                    ReleaseCapture();
                    return true;
                case 0x0215:
                    this.dragging = false;
                    return true;
                case 0x0203:
                    this.following = true;
                    if (this.fitted) this.view = this.view with { Scale = Math.Max(this.view.Scale, MinimumNameScale) };
                    this.fitted = false;
                    this.Redraw(window);
                    return true;
                case 0x0205:
                    this.fitted = true;
                    this.following = false;
                    this.Redraw(window);
                    return true;
                case 0x020A:
                    this.Zoom(window, (short)((wParam.ToInt64() >> 16) & 0xFFFF) / 120f, PointOf(lParam));
                    return true;
                case 0x0232:
                    if (!IsZoomed(window) && !IsIconic(window) && GetWindowRect(window, out var area))
                    {
                        lock (this.gate)
                            this.movedBounds = new WindowBounds(area.Left, area.Top, area.Right - area.Left, area.Bottom - area.Top);
                    }

                    return true;
                default:
                    return false;
            }
        }

        private static Vector2 PointOf(IntPtr lParam)
        {
            var value = lParam.ToInt64();
            return new Vector2((short)(value & 0xFFFF), (short)((value >> 16) & 0xFFFF));
        }

        private void Refresh(IntPtr window)
        {
            lock (this.gate)
            {
                this.mapDirty |= !ReferenceEquals(this.scene, this.nextScene);
                this.scene = this.nextScene;
                this.position = this.nextPosition;
            }

            this.mapDirty |= this.following;
            InvalidateRect(window, IntPtr.Zero, false);
        }

        private void Redraw(IntPtr window)
        {
            this.mapDirty = true;
            InvalidateRect(window, IntPtr.Zero, false);
        }

        private void Zoom(IntPtr window, float steps, Vector2 screenPoint)
        {
            if (this.scene == null || !GetClientRect(window, out var client)) return;
            var size = new Vector2(client.Right, client.Bottom);
            var corner = default(NativePoint);
            ClientToScreen(window, ref corner);
            var anchor = this.following ? size * 0.5f : screenPoint - new Vector2(corner.X, corner.Y);
            var smallest = Math.Min(Fit(this.scene, size).Scale, MaximumScale);
            var scale = Math.Clamp(this.view.Scale * MathF.Pow(1.25f, steps), smallest, MaximumScale);
            this.view = new Viewport(this.view.ToMap(anchor) - (anchor / scale), scale);
            this.fitted = false;
            this.Redraw(window);
        }

        private static Viewport Fit(AtlasScene scene, Vector2 size)
        {
            var span = scene.Max - scene.Min + new Vector2(6f);
            var scale = Math.Max(0.01f, Math.Min(size.X / span.X, size.Y / span.Y));
            return new Viewport(((scene.Min + scene.Max) * 0.5f) - (size * 0.5f / scale), scale);
        }

        private void Paint(IntPtr window)
        {
            var dc = BeginPaint(window, out var paint);
            try
            {
                if (dc == IntPtr.Zero || !GetClientRect(window, out var client) || client.Right <= 0 || client.Bottom <= 0) return;
                this.DrawFrame(client.Right, client.Bottom, Math.Max(1f, GetDpiForWindow(window) / 96f));
                var header = new BitmapHeader
                {
                    Size = (uint)Marshal.SizeOf<BitmapHeader>(), Width = client.Right, Height = -client.Bottom, Planes = 1, BitCount = 32,
                };
                SetDIBitsToDevice(
                    dc, 0, 0, (uint)client.Right, (uint)client.Bottom, 0, 0, 0, (uint)client.Bottom, this.frame!.GetPixels(), ref header, 0);
            }
            finally
            {
                EndPaint(window, ref paint);
            }
        }

        private void DrawFrame(int width, int height, float dpi)
        {
            if (this.frame == null || this.map == null || this.frame.Width != width || this.frame.Height != height)
            {
                this.map?.Dispose();
                this.frame?.Dispose();
                var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
                this.map = new SKBitmap(info);
                this.frame = new SKBitmap(info);
                this.mapDirty = true;
            }

            var size = new Vector2(width, height);
            var target = this.scene != null && this.position is { } grid ? this.scene.Atlas.Orientation.Apply(grid) : (Vector2?)null;
            if (this.mapDirty)
            {
                this.mapDirty = false;
                if (this.scene != null && this.fitted) this.view = Fit(this.scene, size);
                else if (this.following && target is { } middle)
                    this.view = this.view with { Origin = middle - (size * 0.5f / this.view.Scale) };
                this.DrawMap(width, height, dpi);
            }

            using var canvas = new SKCanvas(this.frame);
            canvas.DrawBitmap(this.map, 0f, 0f);
            if (target is { } point) DrawPosition(canvas, this.view.ToImage(point), dpi);
            canvas.Flush();
        }

        private void DrawMap(int width, int height, float dpi)
        {
            using var canvas = new SKCanvas(this.map);
            canvas.Clear(AtlasImageRenderer.Background);
            if (this.scene is not { } current)
            {
                var typeface = AtlasImageRenderer.PickTypeface(this.emptyText);
                using var font = new SKFont(typeface, 18f * dpi);
                using var paint = new SKPaint { IsAntialias = true, Color = SKColors.White };
                canvas.DrawText(this.emptyText, width * 0.5f, height * 0.5f, SKTextAlign.Center, font, paint);
                return;
            }

            var scale = this.view.Scale;
            var nameSize = dpi * (current.Filtering ? Math.Clamp(scale * 0.8f, 13f, 20f) : Math.Clamp(scale * 0.4f, 11f, 16f));
            AtlasImageRenderer.DrawMap(
                canvas, current, this.view, new SKRect(0f, 0f, width, height),
                current.Options.ShowNames && (current.Filtering || scale >= MinimumNameScale),
                current.Options.ShowContents && scale >= MinimumContentScale,
                nameSize, this.icons);
            canvas.Flush();
        }

        private static void DrawPosition(SKCanvas canvas, Vector2 center, float dpi)
        {
            using var paint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke };
            paint.Color = SKColors.Black.WithAlpha(200);
            paint.StrokeWidth = 7f * dpi;
            canvas.DrawCircle(center.X, center.Y, 19f * dpi, paint);
            paint.Color = SKColors.White;
            paint.StrokeWidth = 3f * dpi;
            canvas.DrawCircle(center.X, center.Y, 19f * dpi, paint);
            paint.Style = SKPaintStyle.Fill;
            canvas.DrawCircle(center.X, center.Y, 9f * dpi, paint);
            paint.Color = PositionColor;
            canvas.DrawCircle(center.X, center.Y, 6.5f * dpi, paint);
        }

        private static NativeRect RectOf(WindowBounds bounds) => new()
        {
            Left = bounds.X, Top = bounds.Y, Right = bounds.X + bounds.Width, Bottom = bounds.Y + bounds.Height,
        };

        private WindowBounds StartBounds()
        {
            if (this.savedBounds is { Width: > 0, Height: > 0 } saved)
            {
                var area = RectOf(saved);
                if (MonitorFromRect(ref area, 0) != IntPtr.Zero) return saved;
            }

            var game = RectOf(this.gameBounds);
            var gameMonitor = MonitorFromRect(ref game, 1);
            var monitor = gameMonitor;
            MonitorProcedure visit = (candidate, _, _, _) =>
            {
                if (candidate == gameMonitor) return true;
                monitor = candidate;
                return false;
            };
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, visit, IntPtr.Zero);
            GC.KeepAlive(visit);

            var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfo(monitor, ref info)) return new WindowBounds(100, 100, 1000, 800);
            var width = info.Work.Right - info.Work.Left;
            var height = info.Work.Bottom - info.Work.Top;
            return new WindowBounds(info.Work.Left + (width / 10), info.Work.Top + (height / 10), width * 8 / 10, height * 8 / 10);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WindowClass
        {
            public uint Size;
            public uint Style;
            public IntPtr Procedure;
            public int ClassExtra;
            public int WindowExtra;
            public IntPtr Instance;
            public IntPtr Icon;
            public IntPtr Cursor;
            public IntPtr Background;
            public string? MenuName;
            public string ClassName;
            public IntPtr SmallIcon;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeMessage
        {
            public IntPtr Window;
            public uint Message;
            public IntPtr WParam;
            public IntPtr LParam;
            public uint Time;
            public NativePoint Point;
            public uint Private;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PaintInfo
        {
            public IntPtr Dc;
            public int Erase;
            public NativeRect Area;
            public int Restore;
            public int Update;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
            public byte[] Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BitmapHeader
        {
            public uint Size;
            public int Width;
            public int Height;
            public ushort Planes;
            public ushort BitCount;
            public uint Compression;
            public uint ImageSize;
            public int XPixelsPerMeter;
            public int YPixelsPerMeter;
            public uint ColorsUsed;
            public uint ColorsImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MonitorInfo
        {
            public uint Size;
            public NativeRect Monitor;
            public NativeRect Work;
            public uint Flags;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandle(string? name);

        [DllImport("user32.dll", EntryPoint = "RegisterClassExW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern ushort RegisterClassEx(ref WindowClass windowClass);

        [DllImport("user32.dll", EntryPoint = "UnregisterClassW", CharSet = CharSet.Unicode)]
        private static extern bool UnregisterClass(string className, IntPtr instance);

        [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWindowEx(
            uint extendedStyle, string className, string title, uint style, int x, int y, int width, int height,
            IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);

        [DllImport("user32.dll")]
        private static extern bool DestroyWindow(IntPtr window);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr window, int command);

        [DllImport("user32.dll", EntryPoint = "GetMessageW")]
        private static extern int GetMessage(out NativeMessage message, IntPtr window, uint first, uint last);

        [DllImport("user32.dll")]
        private static extern bool TranslateMessage(ref NativeMessage message);

        [DllImport("user32.dll", EntryPoint = "DispatchMessageW")]
        private static extern IntPtr DispatchMessage(ref NativeMessage message);

        [DllImport("user32.dll", EntryPoint = "PostMessageW")]
        private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern void PostQuitMessage(int exitCode);

        [DllImport("user32.dll", EntryPoint = "DefWindowProcW")]
        private static extern IntPtr DefWindowProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", EntryPoint = "LoadCursorW")]
        private static extern IntPtr LoadCursor(IntPtr instance, IntPtr name);

        [DllImport("user32.dll")]
        private static extern bool InvalidateRect(IntPtr window, IntPtr area, bool erase);

        [DllImport("user32.dll")]
        private static extern IntPtr BeginPaint(IntPtr window, out PaintInfo paint);

        [DllImport("user32.dll")]
        private static extern bool EndPaint(IntPtr window, ref PaintInfo paint);

        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr window, out NativeRect area);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr window, out NativeRect area);

        [DllImport("user32.dll")]
        private static extern bool ClientToScreen(IntPtr window, ref NativePoint point);

        [DllImport("user32.dll")]
        private static extern bool IsZoomed(IntPtr window);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr window);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr window);

        [DllImport("user32.dll")]
        private static extern IntPtr SetCapture(IntPtr window);

        [DllImport("user32.dll")]
        private static extern bool ReleaseCapture();

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromRect(ref NativeRect area, uint flags);

        [DllImport("user32.dll")]
        private static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorProcedure visit, IntPtr data);

        [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
        private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

        [DllImport("gdi32.dll")]
        private static extern int SetDIBitsToDevice(
            IntPtr dc, int x, int y, uint width, uint height, int sourceX, int sourceY, uint firstLine, uint lineCount,
            IntPtr pixels, ref BitmapHeader header, uint usage);
    }
}
