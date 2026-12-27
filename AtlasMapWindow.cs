namespace AtlasWorldMap
{
    using System.ComponentModel;
    using System.Numerics;
    using System.Runtime.InteropServices;
    using SkiaSharp;

    internal readonly record struct WindowBounds(int X, int Y, int Width, int Height);

    internal sealed record HudStrings(string Title, string RoutesToggle, string EmptyText, string RoutesDisabledText);

    internal sealed record HudGroupItem(string Key, string Label, SKColor Color, bool Enabled);

    internal sealed record HudGroup(string Name, bool Locked, bool Enabled, bool Collapsed, HudGroupItem[] Items);

    internal sealed record MyGroupsHudState(bool Expanded, bool ShowRoutes, HudStrings Strings, HudGroup[] Groups);

    internal enum HudActionKind
    {
        SetHudExpanded,
        SetShowRoutes,
        SetGroupEnabled,
        SetItemEnabled,
        SetGroupCollapsed,
    }

    internal readonly record struct HudAction(HudActionKind Kind, string GroupName, string ItemKey, bool Value);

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
        private Vector2? pendingFocusGrid;
        private Vector2? activeFocusGrid;
        private MyGroupsHudState? nextHudState;
        private bool hasNewHudState;
        private readonly List<HudAction> pendingHudActions = new();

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

        private MyGroupsHudState? hudState;
        private SKTypeface? hudTypeface;
        private string hudTypefaceKey = string.Empty;
        private SKRect hudBounds;
        private SKRect hudBodyRect;
        private SKRect hudScrollTrack;
        private SKRect hudScrollThumb;
        private float hudScrollOffset;
        private float hudMaxScroll;
        private bool hudScrollingDrag;
        private float hudDragStartY;
        private float hudDragStartScroll;
        private string? hudHoverId;
        private float lastDpi = 1f;
        private readonly List<HudHitTarget> hudHitTargets = new();

        private enum HudTargetKind
        {
            HeaderCollapse,
            MasterRoutes,
            GroupCollapse,
            GroupToggle,
            ItemToggle,
        }

        private readonly record struct HudHitTarget(
            string Id,
            SKRect Rect,
            HudTargetKind Kind,
            int GroupIndex,
            int ItemIndex);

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

        public void FocusOnGrid(Vector2 grid)
        {
            lock (this.gate)
            {
                this.pendingFocusGrid = grid;
                this.Post(RefreshMessage);
            }
        }

        public void SetHudState(MyGroupsHudState value)
        {
            lock (this.gate)
            {
                this.nextHudState = value;
                this.hasNewHudState = true;
                this.Post(RefreshMessage);
            }
        }

        public HudAction[] TakePendingHudActions()
        {
            lock (this.gate)
            {
                if (this.pendingHudActions.Count == 0)
                    return Array.Empty<HudAction>();
                var result = this.pendingHudActions.ToArray();
                this.pendingHudActions.Clear();
                return result;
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
                if (this.hudTypeface != null && !ReferenceEquals(this.hudTypeface, SKTypeface.Default))
                    this.hudTypeface.Dispose();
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
                {
                    var click = PointOf(lParam);
                    if (this.TryHandleHudMouseDown(window, click))
                        return true;
                    this.dragging = true;
                    this.dragPoint = click;
                    SetCapture(window);
                    return true;
                }
                case 0x0200:
                {
                    var point = PointOf(lParam);
                    if (this.hudScrollingDrag)
                    {
                        this.UpdateHudScrollbarDrag(window, point.Y);
                        return true;
                    }
                    if (this.dragging)
                    {
                        if (point == this.dragPoint) return true;
                        this.view = this.view with { Origin = this.view.Origin - ((point - this.dragPoint) / this.view.Scale) };
                        this.dragPoint = point;
                        this.fitted = false;
                        this.following = false;
                        this.Redraw(window);
                        return true;
                    }
                    this.UpdateHudHover(window, point);
                    return false;
                }
                case 0x0202:
                    this.dragging = false;
                    this.hudScrollingDrag = false;
                    ReleaseCapture();
                    return true;
                case 0x0215:
                    this.dragging = false;
                    this.hudScrollingDrag = false;
                    return true;
                case 0x0203:
                {
                    var dblClick = PointOf(lParam);
                    if (this.TryHandleHudMouseDown(window, dblClick) || this.hudBounds.Contains(dblClick.X, dblClick.Y))
                        return true;
                    this.following = true;
                    if (this.fitted) this.view = this.view with { Scale = Math.Max(this.view.Scale, MinimumNameScale) };
                    this.fitted = false;
                    this.Redraw(window);
                    return true;
                }
                case 0x0204:
                {
                    var rDown = PointOf(lParam);
                    return !this.dragging && this.hudBounds.Contains(rDown.X, rDown.Y);
                }
                case 0x0205:
                {
                    var rUp = PointOf(lParam);
                    if (!this.dragging && this.hudBounds.Contains(rUp.X, rUp.Y))
                        return true;
                    this.fitted = true;
                    this.following = false;
                    this.Redraw(window);
                    return true;
                }
                case 0x020A:
                {
                    float steps = (short)((wParam.ToInt64() >> 16) & 0xFFFF) / 120f;
                    var screenPt = PointOf(lParam);
                    if (this.TryHandleHudWheel(window, steps, screenPt))
                        return true;
                    this.Zoom(window, steps, screenPt);
                    return true;
                }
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
                if (this.hasNewHudState && this.pendingHudActions.Count == 0)
                {
                    this.hudState = this.nextHudState;
                    this.hasNewHudState = false;
                }
                if (this.pendingFocusGrid is { } focus)
                {
                    this.activeFocusGrid = focus;
                    this.pendingFocusGrid = null;
                    this.following = false;
                    this.fitted = false;
                    this.mapDirty = true;
                }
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
                if (this.activeFocusGrid is { } focusGrid && this.scene != null)
                {
                    var focusPoint = this.scene.Atlas.Orientation.Apply(focusGrid);
                    var focusScale = Math.Clamp(Math.Max(this.view.Scale, MinimumNameScale * 1.15f), MinimumNameScale, MaximumScale);
                    this.view = new Viewport(focusPoint - (size * 0.5f / focusScale), focusScale);
                    this.activeFocusGrid = null;
                    this.fitted = false;
                    this.following = false;
                }
                else if (this.scene != null && this.fitted) this.view = Fit(this.scene, size);
                else if (this.following && target is { } middle)
                    this.view = this.view with { Origin = middle - (size * 0.5f / this.view.Scale) };
                this.DrawMap(width, height, dpi);
            }

            using var canvas = new SKCanvas(this.frame);
            canvas.DrawBitmap(this.map, 0f, 0f);
            if (target is { } point) DrawPosition(canvas, this.view.ToImage(point), dpi);
            this.DrawHud(canvas, width, height, dpi);
            canvas.Flush();
        }

        private SKTypeface GetHudTypeface(MyGroupsHudState state)
        {
            var sampleText = state.Strings.Title + state.Strings.RoutesToggle + state.Strings.EmptyText + state.Strings.RoutesDisabledText
                + string.Concat(state.Groups.Select(g => g.Name + string.Concat(g.Items.Select(i => i.Label))));
            if (this.hudTypeface != null && sampleText == this.hudTypefaceKey)
                return this.hudTypeface;

            var next = AtlasImageRenderer.PickTypeface(sampleText);
            if (this.hudTypeface != null && !ReferenceEquals(this.hudTypeface, SKTypeface.Default) && !ReferenceEquals(this.hudTypeface, next))
                this.hudTypeface.Dispose();
            this.hudTypeface = next;
            this.hudTypefaceKey = sampleText;
            return next;
        }

        private void DrawHud(SKCanvas canvas, int width, int height, float dpi)
        {
            this.lastDpi = dpi;
            this.hudHitTargets.Clear();
            this.hudBounds = SKRect.Empty;
            this.hudBodyRect = SKRect.Empty;
            this.hudScrollTrack = SKRect.Empty;
            this.hudScrollThumb = SKRect.Empty;

            if (this.hudState is not { } state || width < 120 * dpi || height < 80 * dpi)
                return;

            var typeface = this.GetHudTypeface(state);
            float margin = 10f * dpi;
            float padX = 8f * dpi;
            float headerH = 28f * dpi;
            float groupH = 24f * dpi;
            float itemH = 21f * dpi;
            float fontSize = 12.5f * dpi;
            float smallFontSize = 11.5f * dpi;
            float checkSize = 13f * dpi;
            float chevronSize = 10f * dpi;

            using var headerFont = new SKFont(typeface, fontSize);
            using var itemFont = new SKFont(typeface, smallFontSize);
            using var fill = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
            using var stroke = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke };

            float routesTextW = headerFont.MeasureText(state.Strings.RoutesToggle);
            float titleTextW = headerFont.MeasureText(state.Strings.Title);
            float collapsedW = padX + chevronSize + 6f * dpi + titleTextW + 14f * dpi + checkSize + 5f * dpi + routesTextW + padX;
            float panelW = state.Expanded
                ? Math.Clamp(Math.Max(collapsedW, width * 0.27f), 220f * dpi, Math.Min(340f * dpi, width - (2f * margin)))
                : Math.Min(collapsedW, width - (2f * margin));

            float contentH = 0f;
            if (state.Expanded)
            {
                if (state.Groups.Length == 0)
                {
                    contentH = 34f * dpi;
                }
                else
                {
                    if (!state.ShowRoutes)
                        contentH += 20f * dpi;
                    contentH += 4f * dpi;
                    foreach (var g in state.Groups)
                    {
                        contentH += groupH;
                        if (!g.Collapsed)
                            contentH += g.Items.Length * itemH;
                    }
                    contentH += 4f * dpi;
                }
            }

            float maxPanelH = Math.Max(headerH + 40f * dpi, Math.Min(height - (2f * margin), height * 0.65f));
            float bodyH = state.Expanded ? Math.Min(contentH, maxPanelH - headerH) : 0f;
            float panelH = headerH + bodyH;
            this.hudMaxScroll = Math.Max(0f, contentH - bodyH);
            this.hudScrollOffset = Math.Clamp(this.hudScrollOffset, 0f, this.hudMaxScroll);

            var panelRect = new SKRect(margin, margin, margin + panelW, margin + panelH);
            this.hudBounds = panelRect;
            float radius = 6f * dpi;

            // Background card
            fill.Color = new SKColor(18, 20, 28, 224);
            canvas.DrawRoundRect(panelRect, radius, radius, fill);

            // Header bar (clipped to top corners)
            var headerRect = new SKRect(panelRect.Left, panelRect.Top, panelRect.Right, panelRect.Top + headerH);
            canvas.Save();
            using (var panelClip = new SKPath())
            {
                panelClip.AddRoundRect(panelRect, radius, radius);
                canvas.ClipPath(panelClip, SKClipOperation.Intersect, true);

                fill.Color = new SKColor(28, 32, 46, 240);
                canvas.DrawRect(headerRect, fill);

                float masterBlockW = checkSize + 5f * dpi + routesTextW + padX;
                var masterRect = new SKRect(headerRect.Right - masterBlockW - 2f * dpi, headerRect.Top, headerRect.Right, headerRect.Bottom);
                var collapseRect = new SKRect(headerRect.Left, headerRect.Top, masterRect.Left, headerRect.Bottom);

                if (this.hudHoverId == "hdr:collapse")
                {
                    fill.Color = new SKColor(255, 255, 255, 20);
                    canvas.DrawRect(collapseRect, fill);
                }
                if (this.hudHoverId == "hdr:routes")
                {
                    fill.Color = new SKColor(255, 255, 255, 20);
                    canvas.DrawRect(masterRect, fill);
                }

                this.hudHitTargets.Add(new HudHitTarget("hdr:collapse", collapseRect, HudTargetKind.HeaderCollapse, -1, -1));
                this.hudHitTargets.Add(new HudHitTarget("hdr:routes", masterRect, HudTargetKind.MasterRoutes, -1, -1));

                float headerMidY = headerRect.MidY;
                DrawChevron(canvas, headerRect.Left + padX + chevronSize * 0.4f, headerMidY, chevronSize, state.Expanded, new SKColor(210, 218, 235), fill);
                fill.Color = SKColors.White;
                canvas.DrawText(state.Strings.Title, headerRect.Left + padX + chevronSize + 6f * dpi, headerMidY + fontSize * 0.36f, SKTextAlign.Left, headerFont, fill);

                float masterCheckX = masterRect.Left + 4f * dpi;
                DrawCheckbox(canvas, masterCheckX, headerMidY - checkSize * 0.5f, checkSize, state.ShowRoutes, true, new SKColor(76, 154, 240), dpi, fill, stroke);
                fill.Color = state.ShowRoutes ? new SKColor(225, 235, 250) : new SKColor(150, 155, 170);
                canvas.DrawText(state.Strings.RoutesToggle, masterCheckX + checkSize + 5f * dpi, headerMidY + fontSize * 0.36f, SKTextAlign.Left, headerFont, fill);

                if (state.Expanded)
                {
                    stroke.Color = new SKColor(70, 76, 94, 200);
                    stroke.StrokeWidth = Math.Max(1f, dpi);
                    canvas.DrawLine(panelRect.Left, headerRect.Bottom, panelRect.Right, headerRect.Bottom, stroke);

                    var bodyRect = new SKRect(panelRect.Left, headerRect.Bottom, panelRect.Right, panelRect.Bottom);
                    this.hudBodyRect = bodyRect;
                    bool hasScroll = this.hudMaxScroll > 0.5f;
                    float scrollBarW = hasScroll ? 8f * dpi : 0f;
                    float contentRight = bodyRect.Right - scrollBarW - 2f * dpi;

                    canvas.Save();
                    canvas.ClipRect(bodyRect);

                    float y = bodyRect.Top - this.hudScrollOffset;
                    if (state.Groups.Length == 0)
                    {
                        fill.Color = new SKColor(160, 166, 182);
                        string emptyMsg = TruncateToWidth(state.Strings.EmptyText, itemFont, contentRight - bodyRect.Left - 2f * padX);
                        canvas.DrawText(emptyMsg, bodyRect.Left + padX, y + 21f * dpi, SKTextAlign.Left, itemFont, fill);
                    }
                    else
                    {
                        if (!state.ShowRoutes)
                        {
                            fill.Color = new SKColor(235, 175, 90);
                            canvas.DrawText(state.Strings.RoutesDisabledText, bodyRect.Left + padX, y + 15f * dpi, SKTextAlign.Left, itemFont, fill);
                            y += 20f * dpi;
                        }

                        y += 4f * dpi;
                        for (int gi = 0; gi < state.Groups.Length; gi++)
                        {
                            var grp = state.Groups[gi];
                            if (y + groupH >= bodyRect.Top && y <= bodyRect.Bottom)
                            {
                                var rowRect = new SKRect(bodyRect.Left, y, contentRight, y + groupH);
                                float rowMidY = rowRect.MidY;
                                float chevX = bodyRect.Left + padX + chevronSize * 0.4f;
                                float checkX = bodyRect.Left + padX + chevronSize + 6f * dpi;
                                float textX = checkX + checkSize + 6f * dpi;

                                var collapseBtnRect = new SKRect(bodyRect.Left, y, checkX - 2f * dpi, y + groupH);
                                var toggleBtnRect = new SKRect(checkX - 2f * dpi, y, contentRight, y + groupH);

                                string hoverKey = $"grp:{gi}";
                                string toggleKey = $"grptog:{gi}";
                                if (this.hudHoverId == hoverKey || this.hudHoverId == toggleKey)
                                {
                                    fill.Color = new SKColor(255, 255, 255, 18);
                                    canvas.DrawRect(rowRect, fill);
                                }

                                this.hudHitTargets.Add(new HudHitTarget(hoverKey, SKRect.Intersect(collapseBtnRect, bodyRect), HudTargetKind.GroupCollapse, gi, -1));
                                this.hudHitTargets.Add(new HudHitTarget(toggleKey, SKRect.Intersect(toggleBtnRect, bodyRect), HudTargetKind.GroupToggle, gi, -1));

                                DrawChevron(canvas, chevX, rowMidY, chevronSize * 0.9f, !grp.Collapsed, new SKColor(190, 198, 218), fill);
                                DrawCheckbox(canvas, checkX, rowMidY - checkSize * 0.5f, checkSize, grp.Enabled, state.ShowRoutes, new SKColor(76, 154, 240), dpi, fill, stroke);

                                bool active = state.ShowRoutes && grp.Enabled;
                                fill.Color = active ? SKColors.White : new SKColor(145, 152, 168);
                                string groupLabel = grp.Locked ? $"[{grp.Name}]" : grp.Name;
                                string clippedGroup = TruncateToWidth(groupLabel, headerFont, Math.Max(20f, contentRight - textX - padX));
                                canvas.DrawText(clippedGroup, textX, rowMidY + fontSize * 0.35f, SKTextAlign.Left, headerFont, fill);
                            }
                            y += groupH;

                            if (grp.Collapsed)
                                continue;

                            for (int ii = 0; ii < grp.Items.Length; ii++)
                            {
                                var item = grp.Items[ii];
                                if (y + itemH >= bodyRect.Top && y <= bodyRect.Bottom)
                                {
                                    var itemRowRect = new SKRect(bodyRect.Left, y, contentRight, y + itemH);
                                    float itemMidY = itemRowRect.MidY;
                                    string itemHoverKey = $"item:{gi}:{ii}";
                                    if (this.hudHoverId == itemHoverKey)
                                    {
                                        fill.Color = new SKColor(255, 255, 255, 16);
                                        canvas.DrawRect(itemRowRect, fill);
                                    }

                                    this.hudHitTargets.Add(new HudHitTarget(itemHoverKey, SKRect.Intersect(itemRowRect, bodyRect), HudTargetKind.ItemToggle, gi, ii));

                                    float itemCheckSize = 11.5f * dpi;
                                    float itemCheckX = bodyRect.Left + padX + chevronSize + 18f * dpi;
                                    DrawCheckbox(canvas, itemCheckX, itemMidY - itemCheckSize * 0.5f, itemCheckSize, item.Enabled, state.ShowRoutes && grp.Enabled, item.Color, dpi, fill, stroke);

                                    float dotR = 3.8f * dpi;
                                    float dotX = itemCheckX + itemCheckSize + 7f * dpi;
                                    fill.Color = (state.ShowRoutes && grp.Enabled && item.Enabled) ? item.Color : item.Color.WithAlpha(110);
                                    canvas.DrawCircle(dotX, itemMidY, dotR, fill);

                                    float labelX = dotX + dotR + 6f * dpi;
                                    fill.Color = (state.ShowRoutes && grp.Enabled && item.Enabled)
                                        ? new SKColor(228, 232, 242)
                                        : new SKColor(132, 138, 152);
                                    string clippedItem = TruncateToWidth(item.Label, itemFont, Math.Max(20f, contentRight - labelX - padX));
                                    canvas.DrawText(clippedItem, labelX, itemMidY + smallFontSize * 0.35f, SKTextAlign.Left, itemFont, fill);
                                }
                                y += itemH;
                            }
                        }
                    }

                    canvas.Restore();

                    if (hasScroll)
                    {
                        var track = new SKRect(bodyRect.Right - scrollBarW + 1f * dpi, bodyRect.Top + 3f * dpi, bodyRect.Right - 2f * dpi, bodyRect.Bottom - 3f * dpi);
                        this.hudScrollTrack = track;
                        fill.Color = new SKColor(255, 255, 255, 22);
                        canvas.DrawRoundRect(track, 2.5f * dpi, 2.5f * dpi, fill);

                        float thumbH = Math.Max(18f * dpi, track.Height * (bodyH / contentH));
                        float scrollRatio = this.hudMaxScroll > 0f ? this.hudScrollOffset / this.hudMaxScroll : 0f;
                        float thumbTop = track.Top + ((track.Height - thumbH) * scrollRatio);
                        var thumb = new SKRect(track.Left, thumbTop, track.Right, thumbTop + thumbH);
                        this.hudScrollThumb = thumb;
                        fill.Color = this.hudScrollingDrag ? new SKColor(160, 175, 210, 220) : new SKColor(125, 138, 170, 180);
                        canvas.DrawRoundRect(thumb, 2.5f * dpi, 2.5f * dpi, fill);
                    }
                }
            }
            canvas.Restore();

            stroke.Color = new SKColor(82, 90, 114, 220);
            stroke.StrokeWidth = Math.Max(1f, dpi);
            canvas.DrawRoundRect(panelRect, radius, radius, stroke);
        }

        private static void DrawChevron(SKCanvas canvas, float cx, float cy, float size, bool expanded, SKColor color, SKPaint fill)
        {
            float half = size * 0.45f;
            using var path = new SKPath();
            if (expanded)
            {
                path.MoveTo(cx - half, cy - half * 0.55f);
                path.LineTo(cx + half, cy - half * 0.55f);
                path.LineTo(cx, cy + half * 0.65f);
            }
            else
            {
                path.MoveTo(cx - half * 0.55f, cy - half);
                path.LineTo(cx + half * 0.65f, cy);
                path.LineTo(cx - half * 0.55f, cy + half);
            }
            path.Close();
            fill.Color = color;
            canvas.DrawPath(path, fill);
        }

        private static void DrawCheckbox(
            SKCanvas canvas, float x, float y, float size, bool isChecked, bool active, SKColor accent, float dpi, SKPaint fill, SKPaint stroke)
        {
            var rect = new SKRect(x, y, x + size, y + size);
            float r = 2.5f * dpi;
            if (isChecked)
            {
                fill.Color = active ? accent.WithAlpha(220) : accent.WithAlpha(95);
                canvas.DrawRoundRect(rect, r, r, fill);
            }
            else
            {
                fill.Color = new SKColor(14, 16, 22, 200);
                canvas.DrawRoundRect(rect, r, r, fill);
            }

            stroke.Color = active ? new SKColor(150, 160, 185, 220) : new SKColor(95, 100, 118, 160);
            stroke.StrokeWidth = Math.Max(1f, dpi);
            canvas.DrawRoundRect(rect, r, r, stroke);

            if (!isChecked)
                return;

            stroke.Color = active ? SKColors.White : new SKColor(210, 214, 224, 180);
            stroke.StrokeWidth = Math.Max(1.4f, 1.7f * dpi);
            stroke.StrokeCap = SKStrokeCap.Round;
            stroke.StrokeJoin = SKStrokeJoin.Round;
            using var tick = new SKPath();
            tick.MoveTo(x + size * 0.22f, y + size * 0.52f);
            tick.LineTo(x + size * 0.43f, y + size * 0.75f);
            tick.LineTo(x + size * 0.80f, y + size * 0.27f);
            canvas.DrawPath(tick, stroke);
        }

        private static string TruncateToWidth(string text, SKFont font, float maxWidth)
        {
            if (string.IsNullOrEmpty(text) || maxWidth <= 0f || font.MeasureText(text) <= maxWidth)
                return text;

            const string ellipsis = "…";
            float ellW = font.MeasureText(ellipsis);
            if (ellW >= maxWidth)
                return ellipsis;

            int lo = 0;
            int hi = text.Length;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) / 2;
                if (font.MeasureText(text.AsSpan(0, mid)) + ellW <= maxWidth)
                    lo = mid;
                else
                    hi = mid - 1;
            }
            return lo <= 0 ? ellipsis : string.Concat(text.AsSpan(0, lo), ellipsis);
        }

        private bool TryHandleHudMouseDown(IntPtr window, Vector2 pt)
        {
            if (!this.hudBounds.Contains(pt.X, pt.Y) || this.hudState is not { } state)
                return false;

            if (!this.hudScrollTrack.IsEmpty && this.hudScrollTrack.Contains(pt.X, pt.Y))
            {
                this.hudScrollingDrag = true;
                this.hudDragStartY = pt.Y;
                if (this.hudScrollThumb.Contains(pt.X, pt.Y))
                {
                    this.hudDragStartScroll = this.hudScrollOffset;
                }
                else
                {
                    float trackRange = Math.Max(1f, this.hudScrollTrack.Height - this.hudScrollThumb.Height);
                    float ratio = Math.Clamp((pt.Y - this.hudScrollTrack.Top - this.hudScrollThumb.Height * 0.5f) / trackRange, 0f, 1f);
                    this.hudScrollOffset = ratio * this.hudMaxScroll;
                    this.hudDragStartScroll = this.hudScrollOffset;
                }
                SetCapture(window);
                InvalidateRect(window, IntPtr.Zero, false);
                return true;
            }

            foreach (var target in this.hudHitTargets)
            {
                if (!target.Rect.Contains(pt.X, pt.Y))
                    continue;

                HudAction? action = null;
                switch (target.Kind)
                {
                    case HudTargetKind.HeaderCollapse:
                    {
                        bool next = !state.Expanded;
                        this.hudState = state with { Expanded = next };
                        action = new HudAction(HudActionKind.SetHudExpanded, string.Empty, string.Empty, next);
                        break;
                    }
                    case HudTargetKind.MasterRoutes:
                    {
                        bool next = !state.ShowRoutes;
                        this.hudState = state with { ShowRoutes = next };
                        action = new HudAction(HudActionKind.SetShowRoutes, string.Empty, string.Empty, next);
                        break;
                    }
                    case HudTargetKind.GroupCollapse when target.GroupIndex >= 0 && target.GroupIndex < state.Groups.Length:
                    {
                        var grp = state.Groups[target.GroupIndex];
                        bool next = !grp.Collapsed;
                        var groupsCopy = (HudGroup[])state.Groups.Clone();
                        groupsCopy[target.GroupIndex] = grp with { Collapsed = next };
                        this.hudState = state with { Groups = groupsCopy };
                        action = new HudAction(HudActionKind.SetGroupCollapsed, grp.Name, string.Empty, next);
                        break;
                    }
                    case HudTargetKind.GroupToggle when target.GroupIndex >= 0 && target.GroupIndex < state.Groups.Length:
                    {
                        var grp = state.Groups[target.GroupIndex];
                        bool next = !grp.Enabled;
                        var groupsCopy = (HudGroup[])state.Groups.Clone();
                        groupsCopy[target.GroupIndex] = grp with { Enabled = next };
                        this.hudState = state with { Groups = groupsCopy };
                        action = new HudAction(HudActionKind.SetGroupEnabled, grp.Name, string.Empty, next);
                        break;
                    }
                    case HudTargetKind.ItemToggle when target.GroupIndex >= 0 && target.GroupIndex < state.Groups.Length:
                    {
                        var grp = state.Groups[target.GroupIndex];
                        if (target.ItemIndex < 0 || target.ItemIndex >= grp.Items.Length)
                            break;
                        var item = grp.Items[target.ItemIndex];
                        bool next = !item.Enabled;
                        var itemsCopy = (HudGroupItem[])grp.Items.Clone();
                        itemsCopy[target.ItemIndex] = item with { Enabled = next };
                        var groupsCopy = (HudGroup[])state.Groups.Clone();
                        groupsCopy[target.GroupIndex] = grp with { Items = itemsCopy };
                        this.hudState = state with { Groups = groupsCopy };
                        action = new HudAction(HudActionKind.SetItemEnabled, grp.Name, item.Key, next);
                        break;
                    }
                }

                if (action is { } pending)
                {
                    lock (this.gate)
                        this.pendingHudActions.Add(pending);
                    InvalidateRect(window, IntPtr.Zero, false);
                }
                return true;
            }

            return true;
        }

        private void UpdateHudScrollbarDrag(IntPtr window, float pointerY)
        {
            if (this.hudMaxScroll <= 0f || this.hudScrollTrack.IsEmpty)
                return;
            float trackRange = Math.Max(1f, this.hudScrollTrack.Height - this.hudScrollThumb.Height);
            float deltaScroll = ((pointerY - this.hudDragStartY) / trackRange) * this.hudMaxScroll;
            float next = Math.Clamp(this.hudDragStartScroll + deltaScroll, 0f, this.hudMaxScroll);
            if (MathF.Abs(next - this.hudScrollOffset) < 0.25f)
                return;
            this.hudScrollOffset = next;
            InvalidateRect(window, IntPtr.Zero, false);
        }

        private void UpdateHudHover(IntPtr window, Vector2 pt)
        {
            string? nextHover = null;
            if (this.hudBounds.Contains(pt.X, pt.Y))
            {
                foreach (var target in this.hudHitTargets)
                {
                    if (target.Rect.Contains(pt.X, pt.Y))
                    {
                        nextHover = target.Id;
                        break;
                    }
                }
            }
            if (string.Equals(nextHover, this.hudHoverId, StringComparison.Ordinal))
                return;
            this.hudHoverId = nextHover;
            InvalidateRect(window, IntPtr.Zero, false);
        }

        private bool TryHandleHudWheel(IntPtr window, float steps, Vector2 screenPt)
        {
            if (this.hudState is not { Expanded: true })
                return false;
            var corner = default(NativePoint);
            ClientToScreen(window, ref corner);
            var clientPt = screenPt - new Vector2(corner.X, corner.Y);
            if (!this.hudBounds.Contains(clientPt.X, clientPt.Y))
                return false;

            if (this.hudMaxScroll > 0f)
            {
                float next = Math.Clamp(this.hudScrollOffset - (steps * 36f * this.lastDpi), 0f, this.hudMaxScroll);
                if (MathF.Abs(next - this.hudScrollOffset) >= 0.25f)
                {
                    this.hudScrollOffset = next;
                    InvalidateRect(window, IntPtr.Zero, false);
                }
            }
            return true;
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
